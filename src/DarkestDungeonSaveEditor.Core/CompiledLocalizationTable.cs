namespace DarkestDungeonSaveEditor.Core;

internal readonly record struct CompiledValueGroup(int First, int Count);

// A file's validated values and diagnostics are independent of the keys a catalog asks for.
internal sealed record CompiledLocalizationTable(
    IReadOnlyDictionary<uint, CompiledValueGroup> Groups,
    string[] Values,
    LocalizationEntryDiagnostics Diagnostics)
{
    internal static CompiledLocalizationTable Empty(string path) =>
        new(new Dictionary<uint, CompiledValueGroup>(), [], new LocalizationEntryDiagnostics(path));

    internal static IGrouping<uint, string>[] GroupKeys(IEnumerable<string> keys) =>
        keys.Where(key => !string.IsNullOrWhiteSpace(key))
            .Distinct(StringComparer.Ordinal)
            .GroupBy(Loc2LocalizationReader.HashName)
            .ToArray();

    internal static IReadOnlyDictionary<string, string> Read(string path, IGrouping<uint, string>[] keys,
        ICollection<string> issues, Func<string, CompiledLocalizationTable> parse)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (keys.Length == 0) return result;
        var table = CatalogBuild.Current?.CompiledText.Read(path, parse) ?? parse(path);
        foreach (var names in keys)
        {
            if (!table.Groups.TryGetValue(names.Key, out var group)) continue;
            for (var offset = 0; offset < group.Count; offset++)
            {
                var value = table.Values[group.First + offset];
                if (string.IsNullOrWhiteSpace(value)) continue;
                foreach (var name in names) result[name] = value;
                break;
            }
        }
        table.Diagnostics.AppendTo(issues);
        return result;
    }
}
