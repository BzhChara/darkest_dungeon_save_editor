using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public static class TrinketSaveEditor
{
    private static readonly uint TrinketTypeHash = NativeResourceIdentity.HashCString("trinket");

    internal static bool IsHeldTrinket(JsonObject item) => JsonSupport.ReadInt(item, "amount") > 0 &&
        NativeInventoryIdentity.HashSavedField(JsonSupport.ReadRawString(item, "type")) == TrinketTypeHash;

    public static SaveProfileSummary Summarize(JsonObject estateRoot, int? storageCapacity = null)
    {
        var baseRoot = JsonSupport.RequireObject(estateRoot, "base_root");
        var items = JsonSupport.RequireObject(baseRoot, "trinkets", "items");
        var ids = new HashSet<uint>();
        var copies = 0;
        foreach (var item in InventorySlots.Read(items, storageCapacity).Where(IsHeldTrinket))
        {
            var id = JsonSupport.ReadRawString(item, "id");
            if (!string.IsNullOrWhiteSpace(id))
            {
                ids.Add(NativeInventoryIdentity.HashSavedField(id));
                copies++;
            }
        }

        return new SaveProfileSummary(JsonSupport.ReadInt(baseRoot, "version") ?? 0, copies, ids.Count);
    }

    public static (JsonObject UpdatedRoot, TrinketMutationPreview Preview) AddCopies(
        JsonObject estateRoot,
        TrinketDefinition definition,
        int copies,
        int storageCapacity)
    {
        ArgumentNullException.ThrowIfNull(estateRoot);
        var updated = estateRoot.DeepClone().AsObject();
        return (updated, AddCopiesInPlace(updated, [definition], copies, storageCapacity).Single().Preview);
    }

    internal static IReadOnlyList<TrinketChange> AddCopiesInPlace(JsonObject updated,
        IReadOnlyList<TrinketDefinition> definitions, int copies, int storageCapacity)
    {
        if (copies is < 1 or > 999)
            throw new ArgumentOutOfRangeException(nameof(copies), "Copies must be between 1 and 999.");
        if (storageCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(storageCapacity), "Trinket storage capacity must be positive.");

        var items = JsonSupport.RequireObject(updated, "base_root", "trinkets", "items");
        var slots = new InventorySlots(items, storageCapacity);
        var requested = (long)copies * definitions.Count;
        if (items.Count + requested > storageCapacity)
            throw new InvalidOperationException(
                $"Adding {requested} trinket(s) would exceed the active storage capacity: " +
                $"{items.Count} + {requested} > {storageCapacity}.");

        var counts = CountHeldCopies(updated, storageCapacity);
        var changes = new List<TrinketChange>(definitions.Count);
        foreach (var definition in definitions)
        {
            ArgumentNullException.ThrowIfNull(definition);
            NativeInventoryIdentity.RequireWritable(definition.SaveIdentityIssue);
            var before = items.Count;
            var existing = counts.GetValueOrDefault(NativeResourceIdentity.HashCString(definition.Id));
            for (var index = 0; index < copies; index++)
                items[slots.NextFree()] = CreatePristineInstance(definition);

            changes.Add(new(definition, new TrinketMutationPreview(definition.Id, copies, existing, existing + copies,
                before, items.Count, definition.Limit, storageCapacity)));
        }
        return changes;
    }

    internal static Dictionary<uint, int> CountHeldCopies(JsonObject estateRoot, int storageCapacity)
    {
        var items = JsonSupport.RequireObject(estateRoot, "base_root", "trinkets", "items");
        var counts = new Dictionary<uint, int>();
        foreach (var item in InventorySlots.Read(items, storageCapacity).Where(IsHeldTrinket))
        {
            var key = NativeInventoryIdentity.HashSavedField(JsonSupport.ReadRawString(item, "id"));
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }
        return counts;
    }

    public static int CountCopies(JsonObject estateRoot, string trinketId, int? storageCapacity = null)
    {
        var baseRoot = JsonSupport.RequireObject(estateRoot, "base_root");
        var items = JsonSupport.RequireObject(baseRoot, "trinkets", "items");
        return CountCopiesInItems(items, trinketId, storageCapacity);
    }

    private static int CountCopiesInItems(JsonObject items, string trinketId, int? storageCapacity)
    {
        var hash = NativeResourceIdentity.HashCString(trinketId);
        return InventorySlots.Read(items, storageCapacity).Count(item => IsHeldTrinket(item) &&
            NativeInventoryIdentity.HashSavedField(JsonSupport.ReadRawString(item, "id")) == hash);
    }

    internal static JsonObject CreatePristineInstance(TrinketDefinition definition)
    {
        var instance = new JsonObject
        {
            ["id"] = definition.Id,
            ["type"] = "trinket",
            ["amount"] = 1,
            ["added_buffs"] = 0,
            ["hero_name"] = string.Empty,
            ["previous_trinket_id"] = string.Empty,
            ["did_transform"] = false,
            ["trinkets_gained_count"] = 0
        };

        // Native save (0x1405D0820) emits only nonnegative counters. Omitted
        // counters load from the definition; do not turn negative defaults into 0.
        if (definition.QuestUses is >= 0 and int questUses)
        {
            instance["quest_uses_remaining"] = questUses;
            instance["used_during_quest"] = false;
        }

        if (definition.TriggerLimit is >= 0 and int triggerLimit)
        {
            instance["triggers_remaining"] = triggerLimit;
        }

        return instance;
    }
}
