using System.Globalization;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public static class QuantityItemSaveEditor
{
    public const int MaximumWalletAmount = 2_000_000_000;

    internal static void ValidateTargetAmount(QuantityItemDefinition definition, int targetAmount)
    {
        if (targetAmount < 0)
            throw new ArgumentOutOfRangeException(nameof(targetAmount), "Target amount cannot be negative.");
        if (definition.StorageKind == QuantityItemStorageKind.Wallet && targetAmount > MaximumWalletAmount)
            throw new ArgumentOutOfRangeException(nameof(targetAmount),
                EditorText.Format("QuantityItemSaveEditor_WalletAmountLimit", MaximumWalletAmount));
    }

    public static (JsonObject UpdatedRoot, QuantityItemMutationPreview Preview) SetAmount(
        JsonObject estateRoot,
        QuantityItemDefinition definition,
        int targetAmount,
        int? estateCapacity = null)
    {
        ArgumentNullException.ThrowIfNull(estateRoot);
        var updated = estateRoot.DeepClone().AsObject();
        return (updated, SetAmountInPlace(updated, definition, targetAmount, allowUnchanged: false, estateCapacity));
    }

    internal static QuantityItemMutationPreview SetAmountInPlace(JsonObject updated, QuantityItemDefinition definition,
        int targetAmount, bool allowUnchanged, int? estateCapacity = null,
        bool createMissingZero = true)
    {
        ArgumentNullException.ThrowIfNull(definition);
        NativeInventoryIdentity.RequireWritable(definition.SaveIdentityIssue);
        ValidateTargetAmount(definition, targetAmount);

        var items = GetStorageItems(updated, definition.StorageKind);
        InventorySlots? slots = null;
        if (definition.StorageKind == QuantityItemStorageKind.EstateItems)
        {
            if (estateCapacity is null or <= 0)
                throw new InvalidOperationException(EditorText.Get("Inventory_EstateUnavailable"));
            slots = new InventorySlots(items, estateCapacity.Value);
        }
        var matches = FindMatches(items, definition).ToArray();
        var existingAmount = SumAmounts(matches.Select(ReadRequiredAmount),
            definition.StorageKind, definition.DisplayId);
        if (existingAmount == targetAmount)
        {
            if (!allowUnchanged)
                throw new InvalidOperationException(
                    $"'{definition.DisplayId}' already has the requested amount {targetAmount.ToString(CultureInfo.InvariantCulture)}.");
            if (matches.Length > 0 || !createMissingZero)
                return new(definition.DisplayId, definition.StorageKind, existingAmount, targetAmount, matches.Length, false);
        }

        var createdEntry = false;
        if (matches.Length == 0)
        {
            var nextKey = slots is null
                ? JsonSupport.NextNumericKey(items, NumberStyles.Integer)
                : slots.TryNextFree() ?? throw new InvalidOperationException(EditorText.Format("Inventory_EstateFull", estateCapacity));
            items[nextKey] = CreateItem(definition, targetAmount);
            createdEntry = true;
        }
        else if (targetAmount > existingAmount)
        {
            var firstAmount = ReadRequiredAmount(matches[0]);
            matches[0]["amount"] = checked(firstAmount + (targetAmount - existingAmount));
        }
        else
        {
            var remaining = targetAmount;
            foreach (var match in matches)
            {
                var current = ReadRequiredAmount(match);
                var next = Math.Min(current, remaining);
                match["amount"] = next;
                remaining -= next;
            }

            if (remaining != 0)
            {
                throw new InvalidDataException(
                    $"Failed to distribute the requested amount for '{definition.DisplayId}'.");
            }
        }

        var resultingAmount = CountAmount(updated, definition, estateCapacity);
        if (resultingAmount != targetAmount)
        {
            throw new InvalidDataException(
                $"Quantity mutation failed for '{definition.DisplayId}': expected {targetAmount}, actual {resultingAmount}.");
        }

        return new QuantityItemMutationPreview(definition.DisplayId, definition.StorageKind,
            existingAmount, targetAmount, matches.Length, createdEntry);
    }

    public static int CountAmount(JsonObject estateRoot, QuantityItemDefinition definition, int? estateCapacity = null)
    {
        ArgumentNullException.ThrowIfNull(estateRoot);
        ArgumentNullException.ThrowIfNull(definition);
        var items = GetStorageItems(estateRoot, definition.StorageKind);
        if (definition.StorageKind == QuantityItemStorageKind.EstateItems && estateCapacity is int capacity)
            InventorySlots.Validate(items, capacity);
        return SumAmounts(FindMatches(items, definition).Select(ReadRequiredAmount),
            definition.StorageKind, definition.DisplayId);
    }

    private static JsonObject GetStorageItems(JsonObject estateRoot, QuantityItemStorageKind storageKind)
    {
        var baseRoot = JsonSupport.RequireObject(estateRoot, "base_root");
        return storageKind switch
        {
            QuantityItemStorageKind.Wallet => JsonSupport.RequireObject(baseRoot, "wallet"),
            QuantityItemStorageKind.EstateItems => JsonSupport.RequireObject(baseRoot, "estate_items", "items"),
            _ => throw new ArgumentException("The selected item does not target town storage.", nameof(storageKind))
        };
    }

    private static IEnumerable<JsonObject> FindMatches(
        JsonObject items,
        QuantityItemDefinition definition)
    {
        var identity = NativeQuantityItemIdentity.FromDefinition(definition);
        return JsonSupport.SavedObjects(items).Where(identity.Matches);
    }

    internal static int SumAmounts(IEnumerable<int> amounts, QuantityItemStorageKind storageKind, string itemId)
    {
        try
        {
            return amounts.Aggregate(
                0,
                (sum, amount) => storageKind == QuantityItemStorageKind.Wallet
                    ? (int)Math.Min(MaximumWalletAmount, (long)sum + amount)
                    : checked(sum + amount));
        }
        catch (OverflowException ex)
        {
            throw new InvalidDataException($"Quantity total exceeds Int32 for '{itemId}'.", ex);
        }
    }

    internal static int ReadRequiredAmount(JsonObject item) =>
        JsonSupport.ReadInt(item, "amount") is int amount and >= 0
            ? amount : throw new InvalidDataException(JsonSupport.InvalidField(item, "amount"));

    private static JsonObject CreateItem(QuantityItemDefinition definition, int amount)
    {
        if (definition.StorageKind == QuantityItemStorageKind.Wallet)
        {
            return new JsonObject
            {
                ["amount"] = amount,
                ["type"] = definition.PersistedType
            };
        }

        return new JsonObject
        {
            ["id"] = definition.PersistedId,
            ["type"] = definition.PersistedType,
            ["amount"] = amount,
            ["added_buffs"] = 0,
            ["hero_name"] = string.Empty,
            ["previous_trinket_id"] = string.Empty,
            ["did_transform"] = false,
            ["trinkets_gained_count"] = 0
        };
    }
}
