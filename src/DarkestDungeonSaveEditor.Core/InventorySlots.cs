using System.Globalization;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

// Each addition keeps its own cursor so filling several holes scans the inventory once.
internal sealed class InventorySlots(JsonObject items, int capacity)
{
    private int _next;

    internal string NextFree()
    {
        // The game parses keys as numbers. "01" and "1" would address the same slot.
        if (_next == 0)
        {
            foreach (var (key, _) in items)
                if (!NativeJsonReader.IsSlotKey(key))
                    throw new InvalidDataException($"Invalid save entry index: {key}.");
        }
        while (_next < capacity)
        {
            var key = (_next++).ToString(CultureInfo.InvariantCulture);
            if (!items.ContainsKey(key)) return key;
        }
        throw new InvalidOperationException("The inventory has no addressable empty slot.");
    }
}
