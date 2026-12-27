using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DarkestDungeonSaveEditor.Core;

internal static partial class QuantityItemReferenceAnalyzer
{
    private static IReadOnlyList<ScannedContentFile> FindEffectiveFiles(
        ActiveContentSnapshot activeContent,
        QuantityItemSaveContext saveContext,
        List<string> issues,
        ref bool scanComplete,
        ref bool upgradeFilesComplete,
        out bool lootOrderKnown,
        out bool questOrderKnown)
    {
        var enabledDlcPrefixes = ContentFileOverlay.GetEnabledDlcPrefixes(activeContent.Sources);
        var actorRequests = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in activeContent.Sources)
        {
            try
            {
                foreach (var directory in new[] { "heroes", "monsters" })
                foreach (var path in NativeContentFileResolver.EnumerateActorInfoFiles(source, enabledDlcPrefixes, directory, issues))
                {
                    var id = NativeContentFileResolver.ReadDiscoveredActorId(Path.GetRelativePath(source.Directory, path));
                    foreach (var request in NativeContentFileResolver.ActorOpenPaths(directory, id)) actorRequests.Add(request);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                scanComplete = false;
                issues.Add(EditorText.Format("ItemUsage_Actors", source.Directory, EditorText.ReadError(ex)));
            }
        }
        // Candidate discovery admits Windows aliases; provider lookup retains
        // the exact actor request and separately checks the manifest key.
        var actorPaths = actorRequests.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<ContentFileCandidate>();
        var questResolution = new ContentFileResolution(issues);
        foreach (var source in activeContent.Sources)
        {
            try
            {
                foreach (var path in EnumerateCandidateFiles(source, enabledDlcPrefixes, actorPaths, saveContext, issues))
                {
                    candidates.Add(new ContentFileCandidate(source, path));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                scanComplete = false;
                upgradeFilesComplete = false;
                questResolution.Fail(EditorText.Format("ItemUsage_List", source.Directory, EditorText.ReadError(ex)));
            }
        }

        var result = new List<ScannedContentFile>();
        string QueryKey(ContentFileCandidate candidate)
        {
            var path = ContentFileOverlay.NormalizeRelativePath(candidate.Source, candidate.Path)!;
            var mounted = NativeResourceFileRules.MountedPath(path, enabledDlcPrefixes);
            var manifest = candidate.Source.Kind is "local" or "workshop";
            if (actorPaths.Contains(mounted)) return "actor";
            if (NativeResourceFileRules.IsCurioTypeFile(path, enabledDlcPrefixes, manifest)) return "curio";
            if (NativeResourceFileRules.IsLootFile(path, enabledDlcPrefixes, manifest)) return "loot";
            var kind = NativeResourceFileRules.ReferenceJsonKind(path, enabledDlcPrefixes, manifest);
            return kind switch
            {
                NativeReferenceJsonKind.Building => "building:" + NativeResourceFileRules.BuildingId(path, enabledDlcPrefixes, manifest),
                // Fixed paths and unmodeled reference consumers keep full-path
                // overlays; do not invent a shared enumeration for them.
                NativeReferenceJsonKind.None or NativeReferenceJsonKind.Unverified => "open",
                _ => "json:" + kind
            };
        }
        var fileGroups = candidates.GroupBy(QueryKey).Where(group => group.Key != "actor");
        var actorFiles = NativeContentFileResolver.ResolveOpenedFiles(activeContent.Sources, actorRequests, "Quantity-item reference", issues);
        var lootResolution = new ContentFileResolution(issues);
        foreach (var file in actorFiles.Concat(fileGroups.SelectMany(group => group.Key switch
                 {
                     // Unknown consumers retain their conservative full-path
                     // overlay analysis; they are not proven canonical opens.
                     "open" => ResolveUnverifiedReferenceFiles(group.ToArray(), activeContent.Sources, enabledDlcPrefixes, issues),
                     "loot" => NativeContentFileResolver.Resolve(group.ToArray(), activeContent.Sources, "Quantity-item reference", lootResolution),
                     // Process the resolved files and their goals backwards. Only the last
                     // definition of each goal contributes references, including starting items.
                     "json:QuestTypes" => NativeContentFileResolver.Resolve(group.ToArray(), activeContent.Sources, "Quantity-item reference", questResolution).Reverse(),
                     "curio" or "json:Districts" => NativeContentFileResolver.ResolveAdditiveFiles(group.ToArray(), activeContent.Sources, "Quantity-item reference", issues),
                     _ => NativeContentFileResolver.Resolve(group.ToArray(), activeContent.Sources, "Quantity-item reference", issues)
                 })))
        {
            var scanned = new ScannedContentFile(
                file,
                NativeResourceFileRules.MountedPath(file.RelativePath, enabledDlcPrefixes),
                string.Empty,
                NativeResourceFileRules.IsLootFile(file.RelativePath, enabledDlcPrefixes),
                NativeResourceFileRules.ReferenceJsonKind(file.RelativePath, enabledDlcPrefixes),
                NativeResourceFileRules.IsCurioTypeFile(file.RelativePath, enabledDlcPrefixes));
            result.Add(scanned);
        }
        lootOrderKnown = lootResolution.OrderKnown;
        questOrderKnown = questResolution.OrderKnown;
        return result;
    }

    // Resolve overlays first, then keep source text only for the file being analyzed.
    private static IEnumerable<ScannedContentFile> ReadFiles(IEnumerable<ScannedContentFile> files,
        QuantityItemSaveContext context, List<string> issues)
    {
        foreach (var file in files)
        {
            string? text;
            ReadOnlyMemory<byte> utf8Json = default;
            try
            {
                if (DsonSaveCodec.IsDson(file.File.Path)) continue;
                if (file.JsonKind == NativeReferenceJsonKind.TownEvents)
                {
                    // Like the event catalog, decode only consumed fields, never comments or unused values.
                    utf8Json = NativeJsonReader.ReadDefinitionLibraryBytes(file.File.Path);
                    if (utf8Json.IsEmpty) continue;
                    text = string.Empty;
                }
                else if (file.IsLootFile || file.JsonKind is NativeReferenceJsonKind.Upgrades
                         or NativeReferenceJsonKind.QuestTypes or NativeReferenceJsonKind.Estate)
                {
                    text = NativeJsonReader.ReadDefinitionLibraryText(file.File.Path);
                    if (text is null) continue;
                }
                else
                {
                    text = file.IsCurioTypeFile
                        ? new UTF8Encoding(false, true).GetString(File.ReadAllBytes(file.File.Path))
                        : File.ReadAllText(file.File.Path, Encoding.UTF8);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                if (!ReferencePathCanAffectContext(file.MountedPath, context)) continue;
                issues.Add(file.JsonKind == NativeReferenceJsonKind.TownEvents
                    ? EditorText.Format("TownEvent_ReadFile", file.File.Path, EditorText.ReadError(ex))
                    : CatalogIssueCode.FileReadIssue(file.File.Path,
                        EditorText.Format("ItemUsage_FileRead", file.File.Path, EditorText.ReadError(ex))));
                text = null;
            }
            // A failed read still occupies a slot for first-match Loot and event consumers.
            yield return text is null ? file with { ReadFailed = true } : file with { Text = text, Utf8Json = utf8Json };
        }
    }

    private static IReadOnlyList<EffectiveContentFile> ResolveUnverifiedReferenceFiles(
        IReadOnlyList<ContentFileCandidate> candidates, IReadOnlyList<ActiveContentSource> sources,
        IReadOnlyList<string> prefixes, List<string> issues)
    {
        // Preserve the existing conservative overlay for unknown consumers.
        // No canonical request or enumeration flags have been proven for them.
        ActiveContentSource Position(EffectiveContentFile file)
        {
            var prefix = prefixes.OrderByDescending(value => value.Length).FirstOrDefault(value =>
                file.RelativePath.StartsWith(value + "/", StringComparison.OrdinalIgnoreCase));
            return prefix is null ? file.Source : sources.First(source => source.VirtualPathPrefix.Equals(prefix, StringComparison.OrdinalIgnoreCase));
        }
        return ContentFileOverlay.Resolve(candidates, "Quantity-item reference", issues)
            .OrderBy(Position, Comparer<ActiveContentSource>.Create(ContentFileOverlay.ComparePriority))
            .ThenByDescending(file => file.RelativePath.Count(c => c == '/'))
            .ThenBy(file => file.RelativePath, StringComparer.Ordinal)
            .GroupBy(file => NativeResourceFileRules.MountedPath(file.RelativePath, prefixes), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Last()).ToArray();
    }

    private static IEnumerable<string> EnumerateCandidateFiles(
        ActiveContentSource source,
        IReadOnlyList<string> enabledDlcPrefixes,
        IReadOnlySet<string> actorPaths,
        QuantityItemSaveContext saveContext,
        List<string> issues)
    {
        if (!Directory.Exists(source.Directory))
        {
            yield break;
        }

        IEnumerable<string> paths;
        var manifestDirectory = source.Kind is "local" or "workshop";
        if (manifestDirectory)
        {
            paths = ContentFileDiscovery.ManifestPaths(source.Directory, "quantity-item reference", issues,
                ["json", ".darkest", "csv"]).Select(entry => entry.Path);
        }

        else
        {
            paths = ContentDirectories
                .Select(directory => Path.Combine(source.Directory, directory))
                .Where(Directory.Exists)
                .SelectMany(directory => NativeDirectoryDiscovery.EnumerateFiles(
                    directory,
                    "*",
                    new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true,
                        AttributesToSkip = FileAttributes.ReparsePoint
                    }));
        }

        // Canonical actor opens can use paths excluded from physical discovery.
        paths = paths.Concat(new[] { "heroes", "monsters" }.SelectMany(directory =>
            NativeContentFileResolver.EnumerateActorOpenFiles(source, enabledDlcPrefixes, directory, [])));
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var acceptedPaths = new HashSet<string>(manifestDirectory ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            var relativePath = ContentFileOverlay.NormalizeRelativePath(source, path);
            if (relativePath is null ||
                (!TextExtensions.Contains(Path.GetExtension(path)) &&
                 !NativeResourceFileRules.IsCurioTypeFile(relativePath, enabledDlcPrefixes, manifestDirectory) &&
                 !NativeResourceFileRules.IsLootFile(relativePath, enabledDlcPrefixes, manifestDirectory) &&
                 NativeResourceFileRules.ReferenceJsonKind(relativePath, enabledDlcPrefixes, manifestDirectory) == NativeReferenceJsonKind.None))
            {
                continue;
            }

            if (!IsEligibleReferencePath(relativePath, enabledDlcPrefixes, manifestDirectory, actorPaths) ||
                !ContentDirectories.Any(directory =>
                    NativeResourceFileRules.IsInDirectory(relativePath, directory, enabledDlcPrefixes,
                        manifestDirectory && directory is not ("heroes" or "monsters"))) ||
                IsDefinitionOnlyPath(relativePath, enabledDlcPrefixes))
            {
                continue;
            }

            // Missing requests still replace lower providers. A readable winner
            // can satisfy them, so this installation warning is not a read failure.
            if (manifestDirectory && ReferencePathCanAffectContext(
                    NativeResourceFileRules.MountedPath(relativePath, enabledDlcPrefixes), saveContext) &&
                !File.Exists(path) && reported.Add(path))
                issues.Add($"Quantity-item reference file listed by active Mod is missing: {path}");


            // Raw manifest aliases can have different directory eligibility
            // and native result slots. Only physical discovery folds case.
            if (acceptedPaths.Add(path)) yield return path;
        }
    }

    private static bool IsEligibleReferencePath(string path, IReadOnlyList<string> enabledDlcPrefixes,
        bool manifestDirectory, IReadOnlySet<string> actorPaths)
    {
        if (!NativeResourceFileRules.IsEligibleReferenceFile(path, enabledDlcPrefixes, manifestDirectory)) return false;
        if (path.EndsWith("csv", StringComparison.OrdinalIgnoreCase))
            return NativeResourceFileRules.IsCurioTypeFile(path, enabledDlcPrefixes, manifestDirectory);
        // Registered actors open canonical paths, independently of the file
        // used to discover the ID. Preserve Windows aliases for these opens.
        var mounted = NativeResourceFileRules.MountedPath(path, enabledDlcPrefixes);
        if (mounted.StartsWith("heroes/", StringComparison.OrdinalIgnoreCase) ||
            mounted.StartsWith("monsters/", StringComparison.OrdinalIgnoreCase)) return actorPaths.Contains(mounted);
        return true;
    }

    private static bool IsDefinitionOnlyPath(string relativePath, IReadOnlyList<string> enabledDlcPrefixes)
    {
        // Only mounted resource roots identify consumers. A loot/trinkets/
        // subdirectory is still part of the loot consumer, not a trinket library.
        var normalized = NativeResourceFileRules.MountedPath(relativePath, enabledDlcPrefixes);
        return normalized.StartsWith("localization/", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("inventory/", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("effects/", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("scripts/starting_save/", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("shared/buffs/", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("trinkets/", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith(".effects.darkest", StringComparison.OrdinalIgnoreCase);
    }

}
