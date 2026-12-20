using GameSDK.Config;
using Google.Protobuf;

if (args.Length != 2 || args[1] is not ("client" or "server"))
    throw new ArgumentException("Expected a data directory and target.");

T Load<T>(string name) where T : IMessage<T>, new()
{
    var message = JsonParser.Default.Parse<T>(File.ReadAllText(Path.Combine(args[0], name + ".json")));
    var copy = JsonParser.Default.Parse<T>(JsonFormatter.Default.Format(message));
    if (!message.Equals(copy)) throw new InvalidDataException($"Round trip failed for {name}");
    return message;
}

var quest = Load<QuestTable>("Quest").Rows.Single();
var npc = Load<NpcTable>("Npc").Rows.Single();
var item = Load<ItemTable>("Item").Rows.Single();
var reward = quest.Rewards.Single();
if (quest.Id != 42 || reward.ItemId != item.Id || reward.Count != 5 || quest.NpcId != npc.Id ||
    LocalizationBundle.Descriptor.FullName != "game.config.LocalizationBundle" ||
    LocalizationBundle.Descriptor.FindFieldByNumber(1).Name != "locale" ||
    LocalizationBundle.Descriptor.FindFieldByNumber(2).Name != "rows" ||
    LocalizedText.Descriptor.Fields.InFieldNumberOrder().Count != 2 ||
    LocalizedText.Descriptor.FindFieldByNumber(1).Name != "key" ||
    LocalizedText.Descriptor.FindFieldByNumber(2).Name != "text")
    throw new InvalidDataException("Unexpected quest, reward or bundle protocol.");

Dictionary<string, string> Language(string file, string locale, string[] keys)
{
    var bundle = Load<LocalizationBundle>(file);
    if (!bundle.HasLocale || bundle.Locale != locale || !bundle.Rows.Select(r => r.Key).SequenceEqual(keys) ||
        bundle.Rows.Any(r => !r.HasKey || !r.HasText))
        throw new InvalidDataException($"Unexpected keys or missing fields in {file}");
    return bundle.Rows.ToDictionary(r => r.Key, r => r.Text);
}

#if CLIENT
if (!quest.HasTitleKey || item.HasDescriptionKey || ItemRow.Descriptor.FindFieldByNumber(4).Name != "name_key" ||
    NpcRow.Descriptor.FindFieldByName("debug_key") != null)
    throw new InvalidDataException("Unexpected client projection.");
string[] expected = ["npc.guard", "item.fang", "quest.hunt", "line.first", "line.last", "ui.pickup"];
var source = Language("LocalizationEn", "en", expected);
var translated = Language("LocalizationZhHans", "zh-Hans", expected);
string Render(Dictionary<string, string> language)
{
    var pickup = language["ui.pickup"].Replace("{item}", language[item.NameKey]).Replace("{count}", reward.Count.ToString());
    return string.Join(" / ", language[quest.TitleKey], language[npc.NameKey],
        string.Join(" ", quest.Dialogue.Select(k => language[k])), pickup);
}
if (Render(source) != "Wolf Hunt / Guard / Hello. Goodbye. / Picked up Wolf Fang ×5" ||
    Render(translated) != "猎狼行动 / 守卫 / 你好。 再见。 / 获得狼牙 ×5")
    throw new InvalidDataException("Incorrect localized quest, NPC, dialogue or notification.");
#else
var source = Language("LocalizationEn", "en", ["npc.guard", "debug.guard"]);
if (source[npc.NameKey] != "Guard" || source[npc.DebugKey] != "Checkpoint" ||
    QuestRow.Descriptor.FindFieldByName("title_key") != null || ItemRow.Descriptor.FindFieldByNumber(4) != null ||
    File.Exists(Path.Combine(args[0], "LocalizationZhHans.json")))
    throw new InvalidDataException("Unexpected server diagnostic text or client data.");
#endif
Console.WriteLine($"Verified {args[1]} localization, target-specific keys and ProtoJSON round trips.");
