using Game.Config;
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

if (items.Count != 3 || levels.Count != 3 || monsters.Count != 1 || skills.Count != 1 || stages.Count != 1)
    throw new InvalidDataException("Unexpected configuration counts.");

var monster = monsters[101];
var reward = items[monster.Reward.ItemId];
var level = levels[monster.Level];
var skill = skills[monster.SkillId];
if (monster.TotalExp != 9_007_199_254_740_993UL || level.BonusRate != 1.25f || skill.Name != "Echo" ||
    reward.SellPrice != 10 || items[1003].MaxStack != 1 || !items[1003].HasTradable || items[1003].Tradable ||
    !items[1003].HasDescription || items[1003].Description != "")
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
    !stage.Drops.SequenceEqual(stage.Rewards) || !stage.Tags.SequenceEqual(["first", "last"]))
    throw new InvalidDataException("The consumer read unexpected structured values or enum presence.");

var icon = StageRow.Descriptor.FindFieldByNumber(9);
var weight = ItemStack.Descriptor.FindFieldByNumber(5);
var quantity = ItemStack.Descriptor.FindFieldByNumber(2);
if (quantity.Name != "quantity" || quantity.FieldType != Google.Protobuf.Reflection.FieldType.Int64 ||
    ItemStack.Descriptor.FindFieldByNumber(6).Name != "bonus")
    throw new InvalidDataException("Expected the migrated shared fields and stable protocol numbers.");
if (StageRow.Descriptor.FullName != "game.config.StageRow" ||
    (args[1] == "client"
        ? weight != null || !Equals(icon?.Accessor.GetValue(stage), "stage_icon")
        : icon != null || !Equals(weight?.Accessor.GetValue(stage.Drops[0]), 20)))
    throw new InvalidDataException($"Unexpected protocol or data for {args[1]}.");

Console.WriteLine($"Verified {args[1]} fields, five tables, nine rows, shared types, optional values and ProtoJSON round trips.");
