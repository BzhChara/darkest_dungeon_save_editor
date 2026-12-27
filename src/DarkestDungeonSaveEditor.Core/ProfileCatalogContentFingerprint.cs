using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;

namespace DarkestDungeonSaveEditor.Core;

/// <summary>Refresh signal for all catalog pages; never grants permission to write a save.</summary>
public static class ProfileCatalogContentFingerprint
{
    // Include references as well as definitions: e.g. a hero's starting provision
    // can change item classification without changing any inventory definition.
    private static readonly ContentFileRule[] Rules =
        (from directory in new[] { "inventory", "trinkets", "campaign", "curios", "dungeons", "heroes",
             "loot", "monsters", "props", "raid", "rules", "scripts", "shared", "torch", "upgrades", "effects" }
         // Native queries also admit unescaped dots before json/darkest/csv.
         // Broad discovery here observes every catalog's accepted suffix.
         // This shared fingerprint is intentionally broader than the item-root
         // consumer whitelist: other catalogs also depend on campaign data.
         from suffix in new[] { "json", "darkest", "csv" }
         select new ContentFileRule(directory, "*" + suffix))
        .Concat(new[] { new ContentFileRule("localization", "*.string_table.xml"),
            new ContentFileRule("localization", "*.loc", false), new ContentFileRule("localization", "*.loc2", false) })
        .ToArray();

    public static string Capture(IReadOnlyList<ActiveContentSource> sources,
        CancellationToken cancellationToken = default) =>
        Capture(sources, cancellationToken, new ModManifestBatch());

    internal static string Capture(IReadOnlyList<ActiveContentSource> sources,
        CancellationToken cancellationToken, ModManifestBatch manifests)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var prefixes = ContentFileOverlay.GetEnabledDlcPrefixes(sources);
        var parts = new (List<string> Lines, List<string> Issues)[sources.Count];
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken };
        try
        {
            Parallel.For(0, sources.Count, options, (index, state) =>
            {
                var source = sources[index];
                var lines = new List<string>();
                var issues = new List<string>();
                var manifestPath = Path.Combine(source.Directory, "modfiles.txt");
                var manifest = (source.Kind is "local" or "workshop") && Directory.Exists(source.Directory)
                    ? manifests.Read(manifestPath) : null;
                lines.Add($"{source.Id}|{source.Kind}|{source.LoadOrder}|{Path.GetFullPath(source.Directory)}|{source.VirtualPathPrefix}");
                var definitions = ContentFileDiscovery.EnumerateQuery(source, prefixes, issues, "Catalog refresh", null, manifest, Rules);
                var paths = NativeContentFileResolver.IncludeModeOverrides(source, sources, definitions, issues, manifests)
                    .Concat(NativeContentFileResolver.EnumerateActorOpenFiles(source, prefixes, "monsters", issues, manifest))
                    .Concat(NativeContentFileResolver.EnumerateActorOpenFiles(source, prefixes, "heroes", issues, manifest))
                    .Concat(BattleRoomAttachmentCatalog.EnumerateCanonicalPropFiles(
                        source, prefixes, issues, manifest, forFingerprint: true).Where(File.Exists))
                    .Concat(new[] { manifestPath, Path.Combine(source.Directory, "project.xml"),
                        Path.Combine(source.Directory, ManagedBattleEncounterBridgeService.ManifestFileName) }.Where(File.Exists));
                foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal))
                {
                    if (state.IsExceptional) return;
                    cancellationToken.ThrowIfCancellationRequested();
                    var digest = manifest is not null && path == manifestPath ? manifest.Sha256 : HashFile(path) ?? "missing";
                    lines.Add($"{Path.GetFullPath(path)}|{digest}");
                }
                if (state.IsExceptional) return;
                cancellationToken.ThrowIfCancellationRequested();
                // Empty physical directories and virtual directories are also skin slots.
                foreach (var path in HeroSkinDirectoryDiscovery.Enumerate(source, prefixes, issues, manifest, forFingerprint: true))
                    lines.Add($"Hero skin directory: {Path.GetFullPath(path)}");
                parts[index] = (lines, issues);
            });
        }
        catch (AggregateException error)
        {
            // Preserve the same error type and diagnostic as a serial read. No partial result is published.
            cancellationToken.ThrowIfCancellationRequested();
            ExceptionDispatchInfo.Capture(error.Flatten().InnerExceptions[0]).Throw();
        }

        // Keep the original byte stream, including source order and globally sorted diagnostics.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value) => hash.AppendData(Encoding.UTF8.GetBytes(value + "\n"));
        foreach (var part in parts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var line in part.Lines) Add(line);
        }
        foreach (var issue in parts.SelectMany(part => part.Issues)
                     .Select(CatalogIssueCode.DiscoveryKey).Distinct().Order(StringComparer.Ordinal)) Add(issue);
        cancellationToken.ThrowIfCancellationRequested();
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    // Both resource and save checks know the path here. IOException alone does
    // not expose it separately from the operating system's translated message.
    internal static string? HashFile(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (IOException error) when (error.HResult == EditorText.SharingViolation)
        {
            throw new IOException(EditorText.Format("Resource_FileInUsePath", path), error);
        }
    }
}
