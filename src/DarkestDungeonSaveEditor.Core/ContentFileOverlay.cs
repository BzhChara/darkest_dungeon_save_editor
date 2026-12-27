namespace DarkestDungeonSaveEditor.Core;

internal sealed record ContentFileCandidate(
    ActiveContentSource Source,
    string Path);

internal sealed record ContentFileProvider(
    string SourceId,
    string Path);

// One file query can share the catalog's log without inheriting its warnings.
// Only a failure to establish the effective providers invalidates the order.
internal sealed class ContentFileResolution(List<string> issues, List<string>? readFailures = null)
{
    internal List<string> Issues { get; } = issues;
    internal bool OrderKnown { get; private set; } = true;

    internal void Fail(string message)
    {
        OrderKnown = false;
        Issues.Add(message);
        readFailures?.Add(message);
    }
}

internal sealed record EffectiveContentFile(
    ActiveContentSource Source,
    string Path,
    string RelativePath,
    IReadOnlyList<string> ProviderSources,
    IReadOnlyList<string> ProviderPaths,
    IReadOnlyList<ContentFileProvider> Providers)
{
    // Look up only keys parsed from this effective file. It declares every queried key,
    // so only the overridden files need to be opened for provenance.
    internal Func<string, IReadOnlyList<string>> BuildDefinitionSourceLookup(
        Func<ContentFileProvider, IEnumerable<string>> readKeys)
    {
        if (Providers.Count == 1) return _ => ProviderSources;

        var providers = new List<(string Source, HashSet<string>? Keys)>();
        foreach (var provider in Providers)
        {
            if (provider.Path.Equals(Path, StringComparison.OrdinalIgnoreCase))
            {
                providers.Add((provider.SourceId, null));
                continue;
            }
            try
            {
                providers.Add((provider.SourceId, readKeys(provider).ToHashSet(StringComparer.Ordinal)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or System.Text.DecoderFallbackException or System.Text.Json.JsonException or InvalidOperationException)
            {
                // JSON strings may fail during enumeration. An unreadable lower provider
                // cannot establish origin and must not invalidate the effective file.
            }
        }

        return key => providers.Where(provider => provider.Keys is null || provider.Keys.Contains(key))
            .Select(provider => provider.Source).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}

internal static class ContentFileOverlay
{
    public static IReadOnlyList<string> GetEnabledDlcPrefixes(IEnumerable<ActiveContentSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return sources
            .Where(source => GetLayer(source.Kind) == 1 && !string.IsNullOrWhiteSpace(source.VirtualPathPrefix))
            .Select(source => NormalizeVirtualPath(source.VirtualPathPrefix))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(prefix => prefix, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static bool IsRootOrEnabledDlcPath(
        string relativePath,
        string contentDirectory,
        IReadOnlyList<string> enabledDlcPrefixes)
    {
        var normalizedPath = NormalizeVirtualPath(relativePath);
        var normalizedDirectory = NormalizeVirtualPath(contentDirectory).TrimEnd('/');
        if (normalizedPath.StartsWith($"{normalizedDirectory}/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return enabledDlcPrefixes.Any(prefix =>
            normalizedPath.StartsWith(
                $"{prefix.TrimEnd('/')}/{normalizedDirectory}/",
                StringComparison.OrdinalIgnoreCase));
    }



    public static int ComparePriority(ActiveContentSource left, ActiveContentSource right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return GetPriority(left).CompareTo(GetPriority(right));
    }

    public static IReadOnlyList<EffectiveContentFile> Resolve(
        IEnumerable<ContentFileCandidate> candidates,
        string contentLabel,
        List<string> issues) => Resolve(candidates, contentLabel, new ContentFileResolution(issues), preservePathCase: false);

    internal static IReadOnlyList<EffectiveContentFile> Resolve(
        IEnumerable<ContentFileCandidate> candidates,
        string contentLabel,
        ContentFileResolution resolution,
        bool preservePathCase)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(resolution);

        // Native query slots retain case-distinct virtual requests, including
        // aliases inside one Mod. Other consumers keep their existing policy.
        var pathComparer = preservePathCase ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var byRelativePath = new Dictionary<string, List<ResolvedCandidate>>(pathComparer);
        foreach (var candidate in candidates)
        {
            var fullPath = Path.GetFullPath(candidate.Path);
            var relativePath = NormalizeRelativePath(candidate.Source, fullPath);
            if (relativePath is null)
            {
                resolution.Fail($"Ignored {contentLabel} path outside its active content source: {fullPath}");
                continue;
            }

            if (!byRelativePath.TryGetValue(relativePath, out var matches))
            {
                matches = [];
                byRelativePath[relativePath] = matches;
            }

            matches.Add(new ResolvedCandidate(candidate.Source, fullPath, relativePath));
        }

        var effectiveFiles = new List<EffectiveContentFile>();
        foreach (var pair in byRelativePath.OrderBy(pair => pair.Key, pathComparer))
        {
            var highestPriority = pair.Value
                .Select(candidate => GetPriority(candidate.Source))
                .Max();
            var winners = pair.Value
                .Where(candidate => GetPriority(candidate.Source) == highestPriority)
                .OrderBy(candidate => candidate.Source.Id, StringComparer.OrdinalIgnoreCase)
                .ThenBy(candidate => candidate.Path, pathComparer)
                .ToArray();
            if (winners
                    .Select(candidate => candidate.Source.Id)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Skip(1)
                    .Any())
            {
                resolution.Fail(
                    $"{contentLabel} '{pair.Key}' has multiple providers at the same unverified priority and was ignored: " +
                    string.Join(" | ", winners.Select(candidate => $"{candidate.Source.Id}:{candidate.Path}")));
                continue;
            }

            var winner = winners[0];
            var providers = pair.Value
                .OrderBy(candidate => GetApplicationOrder(candidate.Source))
                .ThenBy(candidate => candidate.Source.Id, StringComparer.OrdinalIgnoreCase)
                .ThenBy(candidate => candidate.Path, pathComparer)
                .Select(candidate => new ContentFileProvider(candidate.Source.Id, candidate.Path))
                .DistinctBy(
                    provider => $"{provider.SourceId}\n{provider.Path}",
                    pathComparer)
                .ToArray();
            var providerSources = providers
                .Select(provider => provider.SourceId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var providerPaths = providers
                .Select(provider => provider.Path)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            effectiveFiles.Add(new EffectiveContentFile(
                winner.Source,
                winner.Path,
                winner.RelativePath,
                providerSources,
                providerPaths,
                providers));
        }

        return effectiveFiles;
    }

    internal static string? NormalizeRelativePath(ActiveContentSource source, string path)
    {
        var relativePath = Path.GetRelativePath(Path.GetFullPath(source.Directory), path);
        if (Path.IsPathRooted(relativePath) ||
            relativePath.Equals("..", StringComparison.Ordinal) ||
            relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
            relativePath.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal))
        {
            return null;
        }

        var normalizedRelativePath = relativePath
            .Replace(Path.DirectorySeparatorChar, '/')
            .Replace(Path.AltDirectorySeparatorChar, '/');
        var prefix = source.VirtualPathPrefix
            .Trim()
            .Trim('/', '\\')
            .Replace('\\', '/');
        return string.IsNullOrWhiteSpace(prefix)
            ? normalizedRelativePath
            : $"{prefix}/{normalizedRelativePath}";
    }

    private static string NormalizeVirtualPath(string path)
    {
        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized.TrimEnd('/');
    }

    private static ContentPriority GetPriority(ActiveContentSource source)
    {
        var layer = GetLayer(source.Kind);
        var withinLayer = layer == 2 ? -source.LoadOrder : source.LoadOrder;
        return new ContentPriority(layer, withinLayer);
    }

    private static ContentApplicationOrder GetApplicationOrder(ActiveContentSource source)
    {
        var layer = GetLayer(source.Kind);
        var withinLayer = layer == 2 ? -source.LoadOrder : source.LoadOrder;
        return new ContentApplicationOrder(layer, withinLayer);
    }

    private static int GetLayer(string kind)
    {
        return kind switch
        {
            "base" or "mode" => 0,
            "dlc" or "dlc-package" or "dlc-feature" => 1,
            "workshop" or "local" => 2,
            _ => -1
        };
    }

    private readonly record struct ContentPriority(int Layer, int WithinLayer) : IComparable<ContentPriority>
    {
        public int CompareTo(ContentPriority other)
        {
            var layerComparison = Layer.CompareTo(other.Layer);
            return layerComparison != 0 ? layerComparison : WithinLayer.CompareTo(other.WithinLayer);
        }
    }

    private readonly record struct ContentApplicationOrder(int Layer, int WithinLayer) : IComparable<ContentApplicationOrder>
    {
        public int CompareTo(ContentApplicationOrder other)
        {
            var layerComparison = Layer.CompareTo(other.Layer);
            return layerComparison != 0 ? layerComparison : WithinLayer.CompareTo(other.WithinLayer);
        }
    }

    private sealed record ResolvedCandidate(
        ActiveContentSource Source,
        string Path,
        string RelativePath);
}
