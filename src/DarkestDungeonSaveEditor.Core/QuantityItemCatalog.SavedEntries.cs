using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public static partial class QuantityItemCatalog
{
    private static IReadOnlyList<SavedQuantityEntry> ReadSavedEntries(JsonObject root, QuantityItemSaveContext scene,
        int? capacity, List<string> issues, out int raidOccupiedSlots)
    {
        var result = new List<SavedQuantityEntry>();
        var baseRoot = JsonSupport.RequireObject(root, "base_root");
        var raid = scene == QuantityItemSaveContext.Raid;
        if (!raid)
        {
            var wallet = JsonSupport.RequireObject(baseRoot, "wallet");
            foreach (var entry in wallet)
                ReadSavedEntry(wallet, entry, QuantityItemStorageKind.Wallet, result, issues);
        }

        var kind = raid ? QuantityItemStorageKind.RaidInventory : QuantityItemStorageKind.EstateItems;
        var items = raid
            ? JsonSupport.RequireObject(baseRoot, "party", "inventory", "items")
            : JsonSupport.RequireObject(baseRoot, "estate_items", "items");
        raidOccupiedSlots = 0;
        foreach (var entry in items)
        {
            if (!NativeJsonReader.IsSlotKey(entry.Key, capacity))
            {
                issues.Add(InventorySlots.InvalidSlot(items, entry.Key, capacity));
                continue;
            }
            if (raid) raidOccupiedSlots++;
            ReadSavedEntry(items, entry, kind, result, issues);
        }
        return result;
    }

    private static void ReadSavedEntry(JsonObject items, KeyValuePair<string, JsonNode?> entry,
        QuantityItemStorageKind kind, List<SavedQuantityEntry> result, List<string> issues)
    {
        if (entry.Value is not JsonObject item)
        {
            issues.Add(JsonSupport.InvalidObjectEntry(items, entry.Key));
            return;
        }

        var (type, id) = NativeQuantityItemIdentity.ReadFields(item, kind);
        var amount = JsonSupport.ReadInt(item, "amount");
        if (type is null)
            issues.Add(JsonSupport.InvalidField(item, "type"));
        else if (id is null)
            issues.Add(JsonSupport.InvalidField(item, "id"));
        else if (amount is null or < 0)
            issues.Add(JsonSupport.InvalidField(item, "amount"));
        // Raid trinkets are instances, never ordinary quantity rows.
        else if (kind != QuantityItemStorageKind.RaidInventory || !NativeQuantityItemIdentity.IsSavedTrinketType(type))
            result.Add(new SavedQuantityEntry(kind, type, id, amount.Value));
    }

    private static int SumAmounts(IEnumerable<int> amounts, NativeQuantityItemIdentity identity) =>
        QuantityItemSaveEditor.SumAmounts(amounts, identity.StorageKind, identity.ToString());

}
