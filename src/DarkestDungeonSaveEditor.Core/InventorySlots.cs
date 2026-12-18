using System.Globalization;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

// Each addition keeps its own cursor so filling several holes scans the inventory once.
internal sealed class InventorySlots
{
    private readonly JsonObject _items;
    private readonly int _capacity;
    private int _next;

    internal InventorySlots(JsonObject items, int capacity)
    {
        Validate(items, capacity);
        _items = items;
        _capacity = capacity;
    }

    // A sparse inventory can contain an out-of-range key even when its count fits.
    // "01" and "1" would also address the same native slot.
    internal static void Validate(JsonObject items, int capacity)
    {
        foreach (var (key, _) in items)
            if (!NativeJsonReader.IsSlotKey(key, capacity))
                throw new InvalidDataException(InvalidSlot(items, key, capacity));
    }

    internal static string InvalidSlot(JsonObject items, string key, int? capacity) =>
        capacity is int limit
            ? EditorText.Format("Inventory_InvalidSlot", items.GetPath(), key, limit - 1)
            : EditorText.Format("Inventory_InvalidSlotFormat", items.GetPath(), key);

    internal string NextFree() => TryNextFree() ??
        throw new InvalidOperationException("The inventory has no addressable empty slot.");

    internal string? TryNextFree(bool reuseZeroAmounts = false)
    {
        while (_next < _capacity)
        {
            var key = (_next++).ToString(CultureInfo.InvariantCulture);
            if (!_items.TryGetPropertyValue(key, out var entry) ||
                (reuseZeroAmounts && entry is JsonObject item && JsonSupport.ReadInt(item, "amount") == 0)) return key;
        }
        return null;
    }
}
