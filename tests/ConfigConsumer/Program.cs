using GameSDK.Config;
using Google.Protobuf;

if (args.Length != 2 || args[1] is not ("client" or "server"))
    throw new ArgumentException("Expected a ProtoJSON directory and target.");

T Load<T>(string table) where T : IMessage<T>, new()
{
    var file = Path.Combine(args[0], table + ".json");
    var message = JsonParser.Default.Parse<T>(File.ReadAllText(file));
    var roundTrip = JsonParser.Default.Parse<T>(JsonFormatter.Default.Format(message));
    if (!message.Equals(roundTrip)) throw new InvalidDataException($"ProtoJSON round trip failed for {table}.");
    return message;
}

var items = Load<ItemTable>("Item").Rows.ToDictionary(row => row.Id);
var levels = Load<LevelTable>("Level").Rows.ToDictionary(row => row.Level);
var monsters = Load<MonsterTable>("Monster").Rows.ToDictionary(row => row.Id);
var skills = Load<SkillTable>("Skill").Rows.ToDictionary(row => row.Id);
var stages = Load<StageTable>("Stage").Rows.ToDictionary(row => row.Id);

if (items.Count != 3 || levels.Count != 3 || monsters.Count != 4 || skills.Count != 3 || stages.Count != 3)
    throw new InvalidDataException("Unexpected configuration counts.");

var monster = monsters[104];
var reward = items[monster.Reward.ItemId];
var level = levels[monster.Level];
var skill = skills[monster.SkillId];
if (monster.TotalExp != 9_007_199_254_740_993UL || level.BonusRate != 1.25f || skill.Name != "Frost" ||
    reward.SellPrice != 10 || items[1003].MaxStack != 1 || !items[1003].HasTradable || items[1003].Tradable)
    throw new InvalidDataException("The consumer read unexpected lookup values or default presence.");

var stage = stages[42];
if (stage.HasNextId || !stage.HasRepeatable || stage.Repeatable)
    throw new InvalidDataException("Expected a missing next ID and an explicit false flag.");
ItemStack cost = stage.Cost;
if (!cost.Equals(monster.Reward) || !cost.HasQuantity || cost.Quantity != 1L || !cost.HasRarity ||
    !cost.HasBonus || cost.Bonus != 9 || stage.Drops.Any(s => s.Bonus != 9) || (int)Rarity.Epic != 4 ||
    cost.Rarity != Rarity.Unspecified || !stage.EnemyIds.SequenceEqual([101, 102]) || stage.Rewards.Count != 2 ||
    stage.Rewards[0].Quantity != 7L || stage.Rewards[0].Rarity != Rarity.Rare || !stage.Rewards[1].Equals(cost) ||
    !stage.Info.HasKind || stage.Info.Kind != StageRow.Types.StageKind.Normal ||
    stage.Info.BonusIds.Single() != ulong.MaxValue || !stage.Tiers.SequenceEqual([Rarity.Common, Rarity.Rare]) ||
    !stage.Drops.SequenceEqual(stage.Rewards) || !stage.Tags.SequenceEqual(["forest", "tutorial"]))
    throw new InvalidDataException("The consumer read unexpected structured values or enum presence.");

var boss = stages[43];
var ridge = stages[boss.NextId];
if (boss.Info.Kind != StageRow.Types.StageKind.Boss || boss.Drops.Count != 2 ||
    boss.Rewards.Single().ItemId != ridge.Cost.ItemId || ridge.Info.Chapter != 2 || ridge.Info.Number != 1 ||
    ridge.HasNextId || ridge.HasRepeatable || ridge.Drops.Count != 0)
    throw new InvalidDataException("Unexpected chapter progression, rewards or optional values.");

var icon = StageRow.Descriptor.FindFieldByNumber(9);
var weight = ItemStack.Descriptor.FindFieldByNumber(5);
var quantity = ItemStack.Descriptor.FindFieldByNumber(2);
if (quantity.Name != "quantity" || quantity.FieldType != Google.Protobuf.Reflection.FieldType.Int64 ||
    ItemStack.Descriptor.FindFieldByNumber(6).Name != "bonus")
    throw new InvalidDataException("Expected the migrated shared fields and stable protocol numbers.");
if (StageRow.Descriptor.FullName != "game.config.StageRow" ||
    (args[1] == "client"
        ? weight != null || !Equals(icon?.Accessor.GetValue(stage), "stage_icon")
        : icon != null || !Equals(weight?.Accessor.GetValue(stage.Drops[0]), 20) ||
          !Equals(weight?.Accessor.GetValue(boss.Drops[0]), 75)))
    throw new InvalidDataException($"Unexpected protocol or data for {args[1]}.");

var source = Load<LocalizationBundle>("LocalizationEn");
var english = source.Rows.ToDictionary(row => row.Key, row => row.Text);
if (source.Locale != "en" || StageRow.Descriptor.FindFieldByNumber(12).Name != "name_key" ||
    english[stage.NameKey] != "Forest Trail" || english[boss.NameKey] != "Cinder Den" || english[ridge.NameKey] != "Ash Ridge")
    throw new InvalidDataException("Unexpected stage names or field number.");

var name = ItemRow.Descriptor.FindFieldByNumber(2);
var description = ItemRow.Descriptor.FindFieldByNumber(3);
if (args[1] == "client")
{
    var translated = Load<LocalizationBundle>("LocalizationZhHans");
    if (translated.Locale != "zh-Hans" || english.Count != 9 ||
        !source.Rows.Select(row => row.Key).SequenceEqual(translated.Rows.Select(row => row.Key)) ||
        name?.Name != "name_key" || description?.Name != "description_key" || description.Accessor.HasValue(items[1003]))
        throw new InvalidDataException("Unexpected client language keys or item description presence.");

    var chinese = translated.Rows.ToDictionary(row => row.Key, row => row.Text);
    var prize = stage.Rewards[0];
    var item = items[prize.ItemId];
    var itemKey = (string)name.Accessor.GetValue(item);
    var notice = chinese["ui.reward.received"].Replace("{item}", chinese[itemKey]).Replace("{count}", prize.Quantity.ToString());
    if (english[itemKey] != "Medium Health Potion" || chinese[stage.NameKey] != "林间小径" ||
        chinese[(string)description.Accessor.GetValue(item)] != "恢复 500 点生命值" || notice != "已获得 7 个中型生命药水")
        throw new InvalidDataException("Unexpected stage, item tooltip or translated reward notification.");
}
else if (name != null || description != null || english.Count != 3 || File.Exists(Path.Combine(args[0], "LocalizationZhHans.json")))
    throw new InvalidDataException("Expected only English stage names in the server bundle.");

Console.WriteLine($"Verified {args[1]} fields, five tables, sixteen rows, language bundles and ProtoJSON round trips.");
