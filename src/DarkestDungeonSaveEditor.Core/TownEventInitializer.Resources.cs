using System.Text.Json;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

internal sealed partial class TownEventInitializer
{
    private readonly Dictionary<string, JsonObject> _opened = new(StringComparer.Ordinal);

    private JsonObject OpenResource(string relative)
    {
        if (_opened.TryGetValue(relative, out var cached)) return cached;
        return _opened[relative] = ReadOpenedResource(relative);
    }

    private JsonObject ReadOpenedResource(string relative)
    {
        var issues = new List<string>();
        var files = NativeContentFileResolver.ResolveOpenedFiles(content.Sources, [relative], "Town event dependency", issues);
        if (issues.Count > 0 || files.Count != 1)
            throw new InvalidDataException($"Town event dependency is unresolved: {relative}. {string.Join("; ", issues)}");
        return ReadResource(files[0].Path);
    }

    private IEnumerable<JsonObject> ReadResources(string directory, NativeReferenceJsonKind kind)
        => ResourceFiles(directory, kind).Select(file => ReadResource(file.Path));

    private IReadOnlyList<EffectiveContentFile> ResourceFiles(string directory, NativeReferenceJsonKind kind)
        => ResourceFiles(directory, (path, isMod, prefixes) =>
            NativeResourceFileRules.ReferenceJsonKind(path, isMod ? prefixes : [], isMod) == kind);

    private IEnumerable<JsonObject> ReadMatchingResources(string directory, string nativeNamePattern)
        => ResourceFiles(directory, (path, isMod, prefixes) =>
            NativeResourceFileRules.IsInDirectory(path, directory, isMod ? prefixes : [], isMod) &&
            System.Text.RegularExpressions.Regex.IsMatch(path.Replace('\\', '/'), nativeNamePattern + "\\z",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant)).Select(file => ReadResource(file.Path));

    private IReadOnlyList<EffectiveContentFile> ResourceFiles(string directory,
        Func<string, bool, IReadOnlyList<string>, bool> matches)
    {
        var issues = new List<string>();
        var files = ContentFileDiscovery.ResolveFiles(content.Sources, new(directory, "*json"), matches,
            "Town event dependency", issues);
        if (issues.Count > 0) throw new InvalidDataException(string.Join("; ", issues.Select(CatalogIssueCode.DiscoveryMessage)));
        return files;
    }

    private static JsonObject ReadResource(string path)
    {
        using var document = NativeJsonReader.OpenDefinition(path);
        return FirstMembers(document.RootElement) as JsonObject ?? throw new InvalidDataException($"Invalid resource: {path}.");
    }

    private static JsonNode? FirstMembers(JsonElement element, string? field = null)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var result = new JsonObject();
            foreach (var member in element.EnumerateObject())
            {
                var key = member.Name;
                // Only the board reads plot provisions. They are never copied into a generated quest.
                if (field == "plot_quests" && key is "disabled_provisions" or "additional_provisions") continue;
                if (!result.ContainsKey(key)) result[key] = FirstMembers(member.Value, key);
            }
            return result;
        }
        if (element.ValueKind == JsonValueKind.Array)
            return new JsonArray(element.EnumerateArray().Select(item => FirstMembers(item, field)).ToArray());
        // Keep scalars independent of the document and decode strings only when their field is read.
        return JsonValue.Create(element.Clone());
    }

    // A missing optional list is empty. A malformed list cannot be used to roll an edit.
    private static IEnumerable<JsonObject> DefinitionRows(JsonNode? parent, string field,
        string errorKey = "TownEvent_InvalidDefinitionList") => parent?[field] switch
    {
        null => [],
        JsonArray rows when rows.All(row => row is JsonObject) => rows.Cast<JsonObject>(),
        _ => throw new InvalidDataException(EditorText.Format(errorKey, field))
    };

    private static IEnumerable<JsonObject> SavedObjects(JsonNode? node) => node switch
    {
        JsonArray array => array.OfType<JsonObject>(),
        JsonObject map => map.Select(pair => pair.Value).OfType<JsonObject>(),
        _ => []
    };

    private static IEnumerable<JsonObject> RosterHeroes(IReadOnlyDictionary<string, JsonObject> saves) =>
        JsonSupport.RequireObject(TownEventSaveEditor.Root(saves, "roster"), "heroes").Select(pair =>
            pair.Value?["hero_file_data"]?["raw_data"]?["base_root"] as JsonObject
            ?? throw new InvalidDataException("Missing roster hero data."));

    private static bool Purchased(IReadOnlyDictionary<string, JsonObject> saves, JsonObject upgrade)
    {
        var tree = JsonSupport.ReadRawString(upgrade, "upgrade_tree_id");
        if (tree.Length == 0) return true;
        var code = JsonSupport.ReadRawString(upgrade, "upgrade_requirement_code");
        return SavedObjects(TownEventSaveEditor.Root(saves, "upgrades")["purchases"]).Any(purchase =>
            JsonSupport.ReadInt(purchase, "instance_number") == 0 &&
            JsonSupport.ReadInt(purchase, "tree_id") == unchecked((int)Hash(tree)) &&
            JsonSupport.ReadRawString(purchase, "requirement_code") == code &&
            purchase["is_purchased"]?.GetValue<bool>() == true);
    }

    private void UnlockDistricts(IReadOnlyDictionary<string, JsonObject> saves, List<string> changes)
    {
        var town = TownEventSaveEditor.Root(saves, "town");
        if (town["districts"] is JsonObject) return;
        // Districts::Load sets the persistent unlock flag from the presence of
        // this block. Missing per-building entries load as unbuilt defaults.
        town["districts"] = new JsonObject { ["buildings"] = new JsonObject() };
        changes.Add(EditorText.Get("TownEvent_DistrictsUnlocked"));
    }
}
