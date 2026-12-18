using System.IO.Enumeration;

namespace DarkestDungeonSaveEditor.Core;

internal sealed record ContentFileRule(string Directory, string Pattern, bool Recursive = true)
{
    public bool Matches(string relativePath)
    {
        var prefix = Directory.Trim('/') + "/";
        var path = relativePath.Replace('\\', '/');
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var name = path[prefix.Length..];
        return (Recursive || !name.Contains('/')) &&
            FileSystemName.MatchesSimpleExpression(Pattern, Path.GetFileName(name), ignoreCase: true);
    }
}

// Discovery and ordering are separate operations. A present manifest is
// authoritative even when empty. Missing Mod manifests must be prepared before loading.
internal static class ContentFileDiscovery
{
    // A manifest lists virtual requests. Consumers decide which mounted names are
    // eligible and which requests share a slot. Never discard a missing winner.
    internal static IEnumerable<(string Path, string Relative)> ManifestPaths(
        string root, string label, List<string> issues, string[] suffixes, ParsedModManifest? manifest = null)
    {
        root = Path.GetFullPath(root);
        var manifestPath = Path.Combine(root, "modfiles.txt");
        if (manifest is null) ModManifestFile.Require(manifestPath);
        foreach (var entry in manifest?.Matching(suffixes) ?? ModManifestFile.ReadEntries(manifestPath, suffixes))
        {
            var path = Path.GetFullPath(Path.Combine(root, entry.RelativePath));
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("../", StringComparison.Ordinal))
            {
                issues.Add($"Ignored {label} manifest path outside its Mod directory: {entry.RawLine.Trim()}");
                continue;
            }
            yield return (path, relative);
        }
    }

    internal static IEnumerable<string> ManifestFiles(
        string root, string label, List<string> issues, string[] suffixes,
        Func<string, bool> eligible, ParsedModManifest? manifest = null)
    {
        foreach (var (path, relative) in ManifestPaths(root, label, issues, suffixes, manifest))
        {
            if (!eligible(relative)) continue;
            ReportMissing(path, label, issues);
            yield return path;
        }
    }

    internal static void ReportMissing(string path, string label, List<string> issues)
    {
        if (!File.Exists(path)) issues.Add(CatalogIssueCode.MissingContent + $"{label} listed by Mod is missing: {path}");
    }

    internal static IReadOnlyList<string> EnumerateDefinitions(ActiveContentSource source,
        IReadOnlyList<string> prefixes, List<string> issues, string directory, string suffix, string label,
        Func<string, IReadOnlyList<string>, bool, bool> eligible, StringComparer order)
    {
        if (!Directory.Exists(source.Directory)) return [];
        if (source.Kind is "local" or "workshop")
            return ManifestFiles(source.Directory, label, issues, [suffix], path => eligible(path, prefixes, true))
                .Distinct(StringComparer.Ordinal).OrderBy(path => path, order).ToArray();

        var root = Path.Combine(source.Directory, directory);
        return Directory.Exists(root)
            ? NativeDirectoryDiscovery.EnumerateFiles(root, "*" + suffix, SearchOption.AllDirectories)
                .Where(path => eligible(Path.GetRelativePath(source.Directory, path), [], false))
                .OrderBy(path => path, order).ToArray()
            : [];
    }

    public static IReadOnlyList<string> Enumerate(ActiveContentSource source,
        IReadOnlyList<string> enabledDlcPrefixes, List<string> issues, string label,
        params ContentFileRule[] rules)
        => EnumerateQuery(source, enabledDlcPrefixes, issues, label, null, rules);

    internal static IReadOnlyList<string> EnumerateQuery(ActiveContentSource source,
        IReadOnlyList<string> enabledDlcPrefixes, List<string> issues, string label,
        Func<string, bool>? eligible, params ContentFileRule[] rules)
        => EnumerateQuery(source, enabledDlcPrefixes, issues, label, eligible, null, rules);

    internal static IReadOnlyList<string> EnumerateQuery(ActiveContentSource source,
        IReadOnlyList<string> enabledDlcPrefixes, List<string> issues, string label,
        Func<string, bool>? eligible, ParsedModManifest? manifest, params ContentFileRule[] rules)
    {
        if (!Directory.Exists(source.Directory))
        {
            issues.Add(CatalogIssueCode.MissingContent + $"{label} content source is missing: {source.Directory}");
            return [];
        }
        var isMod = source.Kind is "workshop" or "local";
        var prefixes = isMod ? enabledDlcPrefixes : [];
        // Manifest keys are requests, even when Windows opens the same file.
        var result = new HashSet<string>(isMod ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        if (isMod)
        {
            var suffixes = rules.Select(rule => rule.Pattern.TrimStart('*')).Distinct().ToArray();
            result.UnionWith(ManifestFiles(source.Directory, label + " file", issues, suffixes,
                path => Matches(path, prefixes, rules) && (eligible is null || eligible(path)), manifest));
        }
        else
        {
            foreach (var rule in rules)
            {
                var directory = Path.Combine(source.Directory, rule.Directory.Replace('/', Path.DirectorySeparatorChar));
                if (!Directory.Exists(directory)) continue;
                foreach (var path in NativeDirectoryDiscovery.EnumerateFiles(directory, rule.Pattern,
                             rule.Recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly))
                    if (eligible is null || eligible(Path.GetRelativePath(source.Directory, path)))
                        result.Add(Path.GetFullPath(path));
            }
        }
        return result.Order(StringComparer.Ordinal).ToArray();
    }

    private static bool Matches(string path, IReadOnlyList<string> prefixes, ContentFileRule[] rules) =>
        rules.Any(rule => rule.Matches(path)) || prefixes.Any(prefix =>
            path.StartsWith(prefix.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase) &&
            rules.Any(rule => rule.Matches(path[(prefix.TrimEnd('/').Length + 1)..])));
}
