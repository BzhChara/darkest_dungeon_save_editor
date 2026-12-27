using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

internal static class JsonSupport
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    // Keep a decimal marker for DSON floats, including whole numbers and exponent notation.
    internal static JsonNode Float(float value)
    {
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        if (!text.Contains('.'))
        {
            var exponent = text.IndexOf('E');
            text = exponent < 0 ? text + ".0" : text.Insert(exponent, ".0");
        }
        return JsonNode.Parse(text)!;
    }

    internal static JsonObject ReadObject(string path)
    {
        var node = JsonNode.Parse(
            File.ReadAllText(path, Encoding.UTF8),
            documentOptions: new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

        return node as JsonObject
            ?? throw new InvalidDataException(EditorText.Format("Save_ExpectedObject", path));
    }

    internal static void WriteObject(string path, JsonObject value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException($"Output path has no directory: {path}"));
        File.WriteAllText(path, value.ToJsonString(SerializerOptions), Utf8NoBom);
    }

    internal static JsonObject RequireObject(JsonObject root, params string[] segments)
    {
        JsonObject current = root;
        foreach (var segment in segments)
        {
            current = current[segment] as JsonObject
                ?? throw new InvalidDataException(EditorText.Format("Save_MissingObject", string.Join('.', segments)));
        }

        return current;
    }

    // Check every member before a lookup can stop at its first match or a
    // writer can append to the collection.
    internal static JsonObject RequireObjectCollection(JsonNode node)
    {
        if (node is not JsonObject map)
            throw new InvalidDataException(EditorText.Format("Save_InvalidObjectCollection", node.GetPath()));
        foreach (var (key, value) in map)
            if (value is not JsonObject)
                throw new InvalidDataException(InvalidObjectEntry(map, key));
        return map;
    }

    internal static string InvalidObjectEntry(JsonObject map, string key) =>
        EditorText.Format("Save_InvalidObjectCollection", map.GetPath() + "." + key);

    internal static string InvalidField(JsonObject parent, string field) =>
        EditorText.Format("Save_InvalidField", parent.GetPath() + "." + field);

    internal static IEnumerable<JsonObject> SavedObjects(JsonNode? node) =>
        node is null ? [] : RequireObjectCollection(node).Select(pair => pair.Value!.AsObject());

    internal static string ReadString(JsonObject value, string name)
    {
        return ReadRawString(value, name).Trim();
    }

    // Resource IDs are hashed as authored; whitespace is not display padding.
    internal static string ReadRawString(JsonObject value, string name) =>
        value[name]?.GetValue<string>() ?? string.Empty;

    internal static int? ReadInt(JsonObject? value, string name) => ReadInt(value?[name]);

    internal static int? ReadInt(JsonNode? value)
    {
        if (value is not JsonValue node)
        {
            return null;
        }

        if (node.TryGetValue<int>(out var integer))
        {
            return integer;
        }

        return node.TryGetValue<long>(out var longValue) && longValue is >= int.MinValue and <= int.MaxValue
            ? (int)longValue
            : null;
    }

    internal static int HighestNumericKey(JsonObject entries, NumberStyles styles = NumberStyles.None,
        bool requireNumeric = false)
    {
        var highest = -1;
        foreach (var (key, _) in entries)
        {
            if (int.TryParse(key, styles, CultureInfo.InvariantCulture, out var index))
                highest = Math.Max(highest, index);
            else if (requireNumeric)
                throw new InvalidDataException(EditorText.Format("SaveLog_EntryIndex", key));
        }
        return highest;
    }

    internal static string NextNumericKey(JsonObject entries, NumberStyles styles = NumberStyles.None,
        bool requireNumeric = false) =>
        checked(HighestNumericKey(entries, styles, requireNumeric) + 1).ToString(CultureInfo.InvariantCulture);
}
