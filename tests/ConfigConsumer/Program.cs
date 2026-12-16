using Game.Config;
using Google.Protobuf;

if (args.Length != 1) throw new ArgumentException("Expected a ProtoJSON directory.");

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

if (items.Count != 3 || levels.Count != 3 || monsters.Count != 1 || skills.Count != 1)
    throw new InvalidDataException("Unexpected configuration counts.");

var monster = monsters[101];
var reward = items[monster.RewardItemId];
var level = levels[monster.Level];
var skill = skills[monster.SkillId];
if (monster.TotalExp != 9_007_199_254_740_993UL || level.BonusRate != 1.25f || skill.Name != "Echo" ||
    reward.SellPrice != 10 || items[1003].MaxStack != 1 || !items[1003].HasTradable || items[1003].Tradable ||
    !items[1003].HasDescription || items[1003].Description != "")
    throw new InvalidDataException("The consumer read unexpected lookup values or default presence.");

Console.WriteLine("Verified four generated schemas, eight rows, ProtoJSON round trips and primary key lookups.");
