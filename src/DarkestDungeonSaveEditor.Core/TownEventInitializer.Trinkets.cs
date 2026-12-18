using System.Globalization;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

internal sealed partial class TownEventInitializer
{
    private void RetainTrinkets(IReadOnlyDictionary<string, JsonObject> saves, TownEventEffect effect,
        List<string> changes, List<string> warnings)
    {
        var quest = Root(saves, "quest");
        var protectedIds = JsonSupport.SavedObjects(quest["quests"])
            .SelectMany(item => SavedQuestTrinkets(item, "items_definition", changes, warnings))
            .Select(item => NativeInventoryIdentity.HashSavedField(Text(item, "id"))).ToHashSet();
        var storage = JsonSupport.RequireObject(Root(saves, "estate"), "trinkets", "items");
        var candidates = ReadTrinkets(storage, () => StorageCapacity, changes, warnings)
            .Select(item => NativeInventoryIdentity.HashSavedField(Text(item, "id")))
            .Where(id => !protectedIds.Contains(id)).ToList();
        var retained = JsonSupport.RequireObjectCollection(RetainedTrinketItems(saves));
        var count = Math.Min(Integer(effect.NumberData), candidates.Count);
        if (count < 0) throw new InvalidDataException("Negative trinket retention count.");
        if (count > 0)
            TransferStolenTrinkets(storage, retained, candidates, count);
        changes.Add(EditorText.Format("TownEvent_StolenTrinkets", count));
    }

    private void TransferStolenTrinkets(JsonObject storage, JsonObject retained, List<uint> candidates, int count)
    {
        var inventory = RetentionInventory;
        InventorySlots.Validate(storage, StorageCapacity);
        var slots = new InventorySlots(retained, inventory.MaxSlots);

        // Native theft removes first (0x140598BC4) and ignores the overflow result
        // at 0x140598C3D. Plan the whole transfer before debiting the warehouse.
        var proposed = retained.DeepClone().AsObject();
        var draws = new List<uint>(count);
        for (var index = 0; index < count; index++)
        {
            var choice = _random.Next(candidates.Count);
            var id = candidates[choice];
            candidates.RemoveAt(choice);
            draws.Add(id);
            var definition = RequireEventTrinket(id);
            if (!inventory.UseStackLimits && MatchingStacks(proposed, id)
                .FirstOrDefault(stack => TownEventSaveEditor.RequiredInt(stack, "amount") < int.MaxValue) is { } existing)
            {
                existing["amount"] = TownEventSaveEditor.RequiredInt(existing, "amount") + 1;
                continue;
            }
            var key = slots.TryNextFree(reuseZeroAmounts: true)
                ?? throw new InvalidOperationException(EditorText.Format("TownEvent_RetentionFull", inventory.MaxSlots, count));
            proposed[key] = TrinketSaveEditor.CreatePristineInstance(definition);
        }

        foreach (var id in draws)
        {
            // Native selection is weighted per positive storage entry, then
            // removes one unit by hash; repeated copies are independent draws.
            var value = MatchingStacks(storage, id).First();
            var amount = TownEventSaveEditor.RequiredInt(value, "amount");
            if (amount == 1) storage.Remove(value.GetPropertyName()); else value["amount"] = amount - 1;
        }
        retained.ReplaceWith(proposed);
    }

    // Removal and merging both visit occupied slots in numeric order, regardless of JSON order.
    private static IEnumerable<JsonObject> MatchingStacks(JsonObject items, uint id) =>
        items.Where(pair => pair.Value is JsonObject item && JsonSupport.ReadInt(item, "amount") > 0 &&
                NativeInventoryIdentity.HashSavedField(Text(item, "type")) == Hash("trinket") &&
                NativeInventoryIdentity.HashSavedField(Text(item, "id")) == id)
            .OrderBy(pair => int.Parse(pair.Key, CultureInfo.InvariantCulture))
            .Select(pair => pair.Value!.AsObject());
}
