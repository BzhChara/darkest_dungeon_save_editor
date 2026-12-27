using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DarkestDungeonSaveEditor.Core;

// Resource JSON member lookup, x64 build 27890: 0x14028E980 returns the
// first member, including a wrong-typed first member. Save JSON is separate.
internal static class NativeJsonReader
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private static readonly JsonDocumentOptions DefinitionOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    // Each caller owns its document and disposes it after extracting its definitions.
    internal static JsonDocument OpenDefinition(string path) =>
        JsonDocument.Parse(WithoutUtf8Bom(File.ReadAllBytes(path)), DefinitionOptions);

    internal static JsonDocument? OpenDefinition(string path, bool allowEmpty) =>
        allowEmpty ? OpenDefinitionLibrary(path) : OpenDefinition(path);

    // A successfully read blank library contributes no declarations. Resolve
    // overlays first, so even an empty winner still masks its previous provider.
    internal static JsonDocument? OpenDefinitionLibrary(string path)
    {
        var bytes = ReadDefinitionLibraryBytes(path);
        return bytes.IsEmpty ? null : ParseDefinition(bytes);
    }

    internal static ReadOnlyMemory<byte> ReadDefinitionLibraryBytes(string path)
    {
        var bytes = WithoutUtf8Bom(File.ReadAllBytes(path));
        return IsBlank(bytes) ? default : bytes;
    }

    internal static string? ReadDefinitionLibraryText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (IsBlank(WithoutUtf8Bom(bytes))) return null;
        // Keep the existing encoding detection for text-based item references.
        using var reader = new StreamReader(new MemoryStream(bytes, writable: false), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static ReadOnlyMemory<byte> WithoutUtf8Bom(ReadOnlyMemory<byte> bytes) =>
        bytes.Span.StartsWith(Encoding.UTF8.Preamble) ? bytes[Encoding.UTF8.Preamble.Length..] : bytes;

    private static bool IsBlank(ReadOnlyMemory<byte> bytes) => bytes.Span.IndexOfAnyExcept(" \t\r\n"u8) < 0;

    internal static JsonDocument ParseDefinition(string text) => JsonDocument.Parse(text, DefinitionOptions);
    internal static JsonDocument ParseDefinition(ReadOnlyMemory<byte> bytes) => JsonDocument.Parse(bytes, DefinitionOptions);

    internal static bool TryGetProperty(JsonElement node, string name, out JsonElement value)
    {
        if (node.ValueKind == JsonValueKind.Object)
            foreach (var member in node.EnumerateObject())
                if (member.NameEquals(name))
                {
                    value = member.Value;
                    return true;
                }
        value = default;
        return false;
    }

    internal static string ReadString(JsonElement node, string name) =>
        TryGetProperty(node, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty : string.Empty;

    internal static string CString(string value)
    {
        var end = value.IndexOf('\0');
        return end < 0 ? value : value[..end];
    }

    internal static string ReadCString(JsonElement node, string name) => CString(ReadString(node, name));

    internal static string ReadBoundedString(JsonElement node, string name, int payloadBytes)
        => BoundedCString(ReadCString(node, name), payloadBytes);

    internal static string BoundedCString(string value, int payloadBytes)
    {
        var bytes = Utf8.GetBytes(CString(value));
        return Utf8.GetString(bytes, 0, Math.Min(bytes.Length, payloadBytes));
    }

    internal static double? ReadFloat(JsonElement node, string name) =>
        TryGetProperty(node, name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
            ? (double)(float)number : null;

    internal readonly record struct EventEffect(string Type, string StringData, double? NumberData);

    // Keep a malformed winner visible and preserve first-match ordering. Never apply a partial effect list.
    internal static (EventEffect[] Effects, string? InvalidField) ReadEventEffects(JsonElement entry)
    {
        if (!TryGetProperty(entry, "data", out var data)) return ([], null);
        if (data.ValueKind != JsonValueKind.Array) return ([], "data");
        var effects = new EventEffect[data.GetArrayLength()];
        var index = 0;
        foreach (var row in data.EnumerateArray())
        {
            var field = $"data[{index}].type";
            try
            {
                var type = ReadBoundedString(row, "type", 63);
                if (type.Length == 0) return ([], field);
                field = $"data[{index}].string_data";
                if (TryGetProperty(row, "string_data", out var text) &&
                    text.ValueKind != JsonValueKind.String) return ([], field);
                var id = ReadCString(row, "string_data");
                field = $"data[{index}].number_data";
                var number = ReadFloat(row, "number_data");
                if (number is null && TryGetProperty(row, "number_data", out _) ||
                    number is { } value && !double.IsFinite(value)) return ([], field);
                effects[index++] = new(type, id, number);
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException) { return ([], field); }
        }
        return (effects, null);
    }

    // Plot quest rewards embed inventories with the same numeric slots as saves.
    internal static bool IsSlotKey(string key, int? capacity = null) =>
        int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var slot) &&
        slot >= 0 && (capacity is null || slot < capacity.Value) && key == slot.ToString(CultureInfo.InvariantCulture);

    // Serialized inventory entries are numeric slots, not arbitrary child objects.
    // Use lookup for each distinct slot so a repeated JSON member is first-match.
    internal static IEnumerable<JsonElement> Slots(JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object) yield break;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in node.EnumerateObject())
        {
            string key;
            try { key = member.Name; }
            catch (InvalidOperationException) { continue; } // An undecodable key cannot be a numeric slot.
            if (IsSlotKey(key) && keys.Add(key)) yield return member.Value;
        }
    }

    internal static IEnumerable<JsonElement> Array(JsonElement node, string name) =>
        TryGetProperty(node, name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray() : [];
}
