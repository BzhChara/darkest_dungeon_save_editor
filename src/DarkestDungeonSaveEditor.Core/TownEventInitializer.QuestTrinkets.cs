using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

internal sealed partial class TownEventInitializer
{
    private sealed record EventTrinket(TrinketDefinition Definition, string Dungeon, IReadOnlyList<uint> Transforms);
    private TrinketCatalogResult? _trinketCatalog;
    private TrinketCatalogResult ActiveTrinkets => _trinketCatalog ??= TrinketCatalog.Load(content);
    private Dictionary<uint, EventTrinket>? _eventTrinkets;
    private Dictionary<uint, EventTrinket> EventTrinkets => _eventTrinkets ??= LoadEventTrinkets();
    private Dictionary<uint, int>? _rarityRanks;

    private IEnumerable<JsonObject> ReadTrinketRarities() =>
        ReadMatchingResources("trinkets", "\\.rarities.trinkets.json")
            .SelectMany(root => DefinitionRows(root, "rarities"));

    private int RarityRank(string id)
    {
        _rarityRanks ??= ReadTrinketRarities()
            .Select((row, index) => (Id: Hash(Text(row, "id")), Rank: index))
            .GroupBy(row => row.Id).ToDictionary(group => group.Key, group => group.First().Rank);
        return _rarityRanks.TryGetValue(Hash(id), out var rank) ? rank :
            throw new InvalidDataException($"Unresolved event quest rarity: {id}.");
    }

    // Quest::Load (0x14057C926) passes the loot type to the inventory reader
    // at 0x14057C940. The recovery quest's separate reward uses quest_rewards.
    private static JsonObject RetainedTrinketItems(IReadOnlyDictionary<string, JsonObject> saves) =>
        JsonSupport.RequireObject(Root(saves, "quest"), "trinket_retention_ids", "items");

    private EffectiveInventoryCapacity? _retentionInventory;
    private EffectiveInventoryCapacity RetentionInventory => _retentionInventory ??=
        ReadQuestInventory("loot", "TownEvent_RetentionUnavailable");

    private static bool IsHeldTrinket(JsonObject item) => JsonSupport.ReadInt(item, "amount") > 0 &&
        NativeInventoryIdentity.HashSavedField(Text(item, "type")) == Hash("trinket");

    private List<JsonObject> ReadRetainedTrinkets(IReadOnlyDictionary<string, JsonObject> saves,
        List<string> changes, List<string> warnings)
    {
        var items = RetainedTrinketItems(saves);
        if (items.Count == 0) return [];
        var capacity = RetentionInventory.MaxSlots;
        var retained = new List<JsonObject>();
        foreach (var (key, entry) in items)
        {
            // The game skips out-of-range slots on load. Leave the original pool untouched.
            if (!NativeJsonReader.IsSlotKey(key, capacity))
            {
                var message = InventorySlots.InvalidSlot(items, key, capacity);
                if (!warnings.Contains(message))
                {
                    warnings.Add(message);
                    changes.Add(message);
                }
                continue;
            }
            if (entry is not JsonObject item) throw new InvalidDataException(JsonSupport.InvalidObjectEntry(items, key));
            if (IsHeldTrinket(item)) retained.Add(item);
        }
        return retained;
    }

    private IEnumerable<JsonObject> OrderedRetainedTrinkets(IEnumerable<JsonObject> retained) =>
        retained.OrderBy(RetainedTrinketRarity)
            // Native 0x140580E30 visits occupied slots in numeric order, regardless of JSON member order.
            .ThenBy(item => int.Parse(item.GetPropertyName(), System.Globalization.CultureInfo.InvariantCulture));

    private int RetainedTrinketRarity(JsonObject item) =>
        RarityRank(RequireEventTrinket(NativeInventoryIdentity.HashSavedField(Text(item, "id"))).Rarity);

    private Dictionary<uint, EventTrinket> LoadEventTrinkets() =>
        ActiveTrinkets.Trinkets.ToDictionary(definition => Hash(definition.Id),
            definition => new EventTrinket(definition, definition.OriginDungeon,
                definition.TransformTargetIds.Select(Hash).Where(hash => hash != 0).ToArray()));

    private TrinketDefinition RequireEventTrinket(uint id)
    {
        if (!EventTrinkets.TryGetValue(id, out var item) || item.Definition.HasProviderConflict)
            throw new InvalidDataException($"Unresolved event trinket identity: {unchecked((int)id)}.");
        NativeInventoryIdentity.RequireWritable(item.Definition.SaveIdentityIssue);
        return item.Definition;
    }

    private bool TrinketLimitReached(TrinketDefinition definition, IReadOnlyDictionary<uint, int> owned)
    {
        if (definition.Limit is not > 0) return false;
        // Native 0x1404F7E80 builds an undirected transform graph; limits
        // count the whole connected family, including reverse transforms.
        var visited = new HashSet<uint>();
        var pending = new Stack<uint>();
        pending.Push(Hash(definition.Id));
        long count = 0;
        while (pending.TryPop(out var id))
        {
            if (!visited.Add(id)) continue;
            count += owned.GetValueOrDefault(id);
            if (!EventTrinkets.TryGetValue(id, out var item)) continue;
            foreach (var next in item.Transforms.Where(EventTrinkets.ContainsKey)) pending.Push(next);
            foreach (var previous in EventTrinkets.Where(pair => pair.Value.Transforms.Contains(id))) pending.Push(previous.Key);
        }
        return count >= definition.Limit;
    }

    private Dictionary<uint, int> CountOwnedTrinkets(IReadOnlyDictionary<string, JsonObject> saves,
        IEnumerable<JsonObject> retained)
    {
        var counts = new Dictionary<uint, int>();
        void CountTrinkets(IEnumerable<JsonObject> trinkets)
        {
            foreach (var item in trinkets)
            {
                var id = NativeInventoryIdentity.HashSavedField(Text(item, "id"));
                counts[id] = checked(counts.GetValueOrDefault(id) + 1);
            }
        }
        void Inventory(JsonNode? items) => CountTrinkets(JsonSupport.SavedObjects(items).Where(IsHeldTrinket));
        Inventory(Root(saves, "estate")["trinkets"]?["items"]);
        foreach (var hero in RosterHeroes(saves).Where(hero => JsonSupport.ReadInt(hero, "roster.status") != 3))
            Inventory(hero["trinkets"]?["items"]);
        CountTrinkets(retained);
        foreach (var quest in JsonSupport.SavedObjects(Root(saves, "quest")["quests"]))
            Inventory(quest["completion_reward"]?["items_definition"]?["items"]);
        // Native includes the ordinary Nomad Wagon stock, not shard stock.
        if (Root(saves, "town")["buildings"]?["nomad_wagon"]?["store"] is { } storeNode)
        {
            var stores = JsonSupport.RequireObjectCollection(storeNode);
            var definition = DefinitionRows(OpenResource("campaign/town/buildings/nomad_wagon/nomad_wagon.building.json")["data"], "stores")
                .FirstOrDefault() ?? throw new InvalidDataException("Missing ordinary Nomad Wagon store definition.");
            var id = Hash(Text(definition, "id"));
            foreach (var store in stores.Where(pair => Hash(pair.Key) == id))
                Inventory(store.Value?["inventory"]?["items"]);
        }
        return counts;
    }
}
