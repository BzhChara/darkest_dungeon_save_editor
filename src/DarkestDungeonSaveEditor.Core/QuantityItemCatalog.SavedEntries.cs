using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public static partial class QuantityItemCatalog
{
    private static IReadOnlyList<SavedQuantityEntry> ReadSavedEntries(JsonObject estateRoot, List<string> issues)
    {
        var result = new List<SavedQuantityEntry>();
        var baseRoot = JsonSupport.RequireObject(estateRoot, "base_root");
        var wallet = JsonSupport.RequireObject(baseRoot, "wallet");
        foreach (var entry in wallet)
            ReadSavedEntry(wallet, entry, QuantityItemStorageKind.Wallet, result, issues);

        var estateItems = JsonSupport.RequireObject(baseRoot, "estate_items", "items");
        foreach (var entry in estateItems)
            ReadSavedEntry(estateItems, entry, QuantityItemStorageKind.EstateItems, result, issues);
        return result;
    }

    private static IReadOnlyList<SavedQuantityEntry> ReadSavedRaidEntries(
        JsonObject raidRoot, int? capacity,
        List<string> issues, out int occupiedSlots)
    {
        var result = new List<SavedQuantityEntry>();
        var items = JsonSupport.RequireObject(raidRoot, "base_root", "party", "inventory", "items");
        occupiedSlots = 0;
        foreach (var entry in items)
        {
            if (!NativeJsonReader.IsSlotKey(entry.Key, capacity))
            {
                issues.Add(InventorySlots.InvalidSlot(items, entry.Key, capacity));
                continue;
            }
            occupiedSlots++;
            ReadSavedEntry(items, entry, QuantityItemStorageKind.RaidInventory, result, issues);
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
