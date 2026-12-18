using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

internal sealed partial class TownEventInitializer
{
    private void RetainTrinkets(IReadOnlyDictionary<string, JsonObject> saves, TownEventEffect effect, List<string> changes)
    {
        var quest = Root(saves, "quest");
        var protectedIds = JsonSupport.SavedObjects(quest["quests"])
            .SelectMany(item => JsonSupport.SavedObjects(item["completion_reward"]?["items_definition"]?["items"]))
            .Where(item => NativeInventoryIdentity.HashSavedField(Text(item, "type")) == Hash("trinket"))
            .Select(item => NativeInventoryIdentity.HashSavedField(Text(item, "id"))).ToHashSet();
        var storage = JsonSupport.RequireObject(Root(saves, "estate"), "trinkets", "items");
        var candidates = JsonSupport.SavedObjects(storage).Where(item => JsonSupport.ReadInt(item, "amount") > 0 &&
                NativeInventoryIdentity.HashSavedField(Text(item, "type")) == Hash("trinket") &&
                !protectedIds.Contains(NativeInventoryIdentity.HashSavedField(Text(item, "id"))))
            .Select(item => NativeInventoryIdentity.HashSavedField(Text(item, "id"))).ToList();
        var retained = JsonSupport.RequireObjectCollection(RetainedTrinketItems(saves));
        var count = Math.Min(Integer(effect.NumberData), candidates.Count);
        if (count < 0) throw new InvalidDataException("Negative trinket retention count.");
        for (var index = 0; index < count; index++)
        {
            var choice = _random.Next(candidates.Count);
            var id = candidates[choice];
            candidates.RemoveAt(choice);
            // Native selection is weighted per positive storage entry, then
            // removes one unit by hash; repeated copies are independent draws.
            var entry = storage.First(pair => pair.Value is JsonObject item &&
                JsonSupport.ReadInt(item, "amount") > 0 && NativeInventoryIdentity.HashSavedField(Text(item, "id")) == id &&
                NativeInventoryIdentity.HashSavedField(Text(item, "type")) == Hash("trinket"));
            var value = (JsonObject)entry.Value!;
            var amount = TownEventSaveEditor.RequiredInt(value, "amount");
            if (amount == 1) storage.Remove(entry.Key); else value["amount"] = amount - 1;
            // Native 0x14058EE49 creates a fresh amount-one trinket instance
            // before adding it to the retention inventory at 0x14058EE5D.
            retained[NextKey(retained)] = TrinketSaveEditor.CreatePristineInstance(RequireEventTrinket(id));
        }
        changes.Add(EditorText.Format("TownEvent_StolenTrinkets", count));
    }
}
