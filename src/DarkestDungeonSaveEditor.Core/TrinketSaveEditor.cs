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
        ArgumentNullException.ThrowIfNull(definition);
        if (copies is < 1 or > 999)
        {
            throw new ArgumentOutOfRangeException(nameof(copies), "Copies must be between 1 and 999.");
        }

        NativeInventoryIdentity.RequireWritable(definition.SaveIdentityIssue);

        var updated = estateRoot.DeepClone() as JsonObject
            ?? throw new InvalidDataException("Failed to clone decoded estate save.");
        var baseRoot = JsonSupport.RequireObject(updated, "base_root");
        var items = JsonSupport.RequireObject(baseRoot, "trinkets", "items");
        var existingEntries = items.Count;
        if (storageCapacity <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(storageCapacity),
                "Trinket storage capacity must be positive.");
        }

        var slots = new InventorySlots(items, storageCapacity);
        var existingCopies = CountCopiesInItems(items, definition.Id, storageCapacity);
        if (existingEntries + copies > storageCapacity)
        {
            throw new InvalidOperationException(
                $"Adding {copies} trinket(s) would exceed the active storage capacity: " +
                $"{existingEntries} + {copies} > {storageCapacity}.");
        }

        for (var index = 0; index < copies; index++)
        {
            items[slots.NextFree()] = CreatePristineInstance(definition);
        }

        return (
            updated,
            new TrinketMutationPreview(
                definition.Id,
                copies,
                existingCopies,
                existingCopies + copies,
                existingEntries,
                items.Count,
                definition.Limit,
                storageCapacity));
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
