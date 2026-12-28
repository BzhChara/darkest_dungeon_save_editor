using System.Globalization;
using System.Text.RegularExpressions;

namespace DarkestDungeonSaveEditor.Core;

public static partial class BattleEncounterCatalog
{
    // MashGuide formats .*<table>.<difficulty>.mash.darkest. Its dots are
    // regex wildcards; %d supplies a canonical decimal rather than leading zeros.
    private const string MashDifficultyQuery = @".(?<difficulty>-?(?:0|[1-9][0-9]*)).mash.darkest\z";

    private sealed record MashQuery(string DungeonId, int Difficulty, BattleEncounterSourceKind SourceKind);

    // Keep the native query identity even when IO_FindFiles reopens a different
    // provider or returns the same physical file in multiple result slots.
    private sealed record EffectiveMashFile(EffectiveContentFile File, MashQuery Query, MashFiles Files)
    {
        public MashDocument Document => Files.Read(Path);
        public ActiveContentSource Source => File.Source;
        public string Path => File.Path;
        public string RelativePath => File.RelativePath;
        public IReadOnlyList<string> ProviderSources => File.ProviderSources;
        public IReadOnlyList<string> ProviderPaths => File.ProviderPaths;
    }

    // Share physical files inside one load. Each query still resolves its own
    // overlay slots, ordering and collection kind. Guards get a fresh set.
    private sealed class MashFiles
    {
        private readonly IReadOnlyList<ActiveContentSource> _sources;
        private readonly List<(ContentFileCandidate File, string RelativePath, bool Manifest)> _candidates = [];
        private readonly List<string> _discoveryIssues = [];
        private readonly CatalogBuild.FileCache<MashDocument> _documents = new();
        private readonly Dictionary<ActiveContentSource, bool> _managedSources = [];
        private readonly bool _checkOnly;

        internal MashFiles(IReadOnlyList<ActiveContentSource> sources, bool checkOnly = false)
        {
            _sources = sources;
            _checkOnly = checkOnly;
            var prefixes = ContentFileOverlay.GetEnabledDlcPrefixes(sources);
            foreach (var source in sources)
            foreach (var path in EnumerateMashFiles(source, prefixes, _discoveryIssues))
                if (ContentFileOverlay.NormalizeRelativePath(source, path) is { } relative)
                    _candidates.Add((new ContentFileCandidate(source, path), relative, source.Kind is "local" or "workshop"));
        }

        internal MashDocument Read(string path) => _documents.Read(path, Open);
        private MashDocument Open(string path) => new(path, _checkOnly);

        internal bool IsManagedBridge(ActiveContentSource source)
        {
            if (!_managedSources.TryGetValue(source, out var managed))
                _managedSources[source] = managed = ManagedBattleEncounterBridgeService.IsManagedBridgeSource(source);
            return managed;
        }

        internal IReadOnlyList<EffectiveMashFile> ForDungeon(string dungeonId, int difficulty, List<string> issues)
        {
            // Only source failures affect every table. Other entries are checked by the requested query.
            issues.AddRange(_discoveryIssues.Where(issue => CatalogIssueCode.Code(issue) == CatalogIssueCode.EncounterSourceFailure)
                .Select(CatalogIssueCode.DiscoveryMessage));
            return Enum.GetValues<BattleEncounterSourceKind>().SelectMany(kind =>
                Resolve(new MashQuery(dungeonId, difficulty, kind), issues)).ToArray();
        }

        internal IReadOnlyList<EffectiveMashFile> Global(List<string> issues)
        {
            issues.AddRange(_discoveryIssues);
            var queries = _candidates.SelectMany(candidate => DescribeMashQueries(candidate.RelativePath, candidate.Manifest))
                .Distinct();
            return queries.SelectMany(query => Resolve(query, issues)).ToArray();
        }

        private IReadOnlyList<EffectiveMashFile> Resolve(MashQuery query, List<string> issues) =>
            ResolveRuntimeFileOrder(_candidates.Where(candidate => MatchesMashQuery(candidate.RelativePath, query, candidate.Manifest))
                .Select(candidate => candidate.File).ToArray(), _sources, query, issues, this);
    }

    private static IReadOnlyList<string> EnumerateMashFiles(
        ActiveContentSource source,
        IReadOnlyList<string> enabledDlcPrefixes,
        List<string> issues,
        bool forFingerprint = false)
    {
        if (!Directory.Exists(source.Directory))
        {
            issues.Add(CatalogIssueCode.EncounterSourceFailure + (forFingerprint
                ? $"Encounter content source is missing: {source.Directory}"
                : EditorText.Format("BattleEncounter_SourceMissing", source.Directory)));
            return [];
        }

        if (source.Kind is "workshop" or "local")
        {
            return EnumerateManifestMashFiles(source, enabledDlcPrefixes, issues, forFingerprint);
        }

        try
        {
            var directory = Path.Combine(source.Directory, "dungeons");
            if (!Directory.Exists(directory)) return [];
            return NativeDirectoryDiscovery.EnumerateFiles(directory, "*darkest", SearchOption.AllDirectories)
                .Where(path => DescribeMashQueries(Path.GetRelativePath(source.Directory, path), false).Any())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issues.Add(CatalogIssueCode.EncounterSourceFailure + (forFingerprint
                ? $"Encounter content source could not be scanned: {source.Directory} ({ex.Message})"
                : EditorText.Format("BattleEncounter_ScanFailed", source.Directory, EditorText.ReadError(ex))));
            return [];
        }
    }

    private static IReadOnlyList<string> EnumerateManifestMashFiles(
        ActiveContentSource source,
        IReadOnlyList<string> enabledDlcPrefixes,
        List<string> issues,
        bool forFingerprint)
    {
        // Unlike a Windows directory scan, virtual dungeon names are case-sensitive.
        bool IsMash(string path) =>
            (path.StartsWith("dungeons/", StringComparison.Ordinal) ||
             enabledDlcPrefixes.Any(prefix => path.StartsWith(prefix + "/dungeons/", StringComparison.Ordinal))) &&
            DescribeMashQueries(path, true).Any();

        try
        {
            return ContentFileDiscovery.ManifestFiles(source.Directory, "Encounter mash", issues, ["darkest"], IsMash)
                .Distinct(StringComparer.Ordinal).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var path = Path.Combine(source.Directory, "modfiles.txt");
            issues.Add(CatalogIssueCode.EncounterSourceFailure + (forFingerprint
                ? $"Encounter Mod manifest could not be read: {path} ({ex.Message})"
                : EditorText.Format("BattleMap_ManifestReadFailed", path, EditorText.ReadError(ex))));
            return [];
        }
    }

    private static AvailableMonsterDefinitions ResolveAvailableMonsterDefinitions(
        IReadOnlyList<ActiveContentSource> sources,
        List<string> issues)
    {
        var beforeDiscovery = issues.Count;
        var ids = NativeContentFileResolver.DiscoverActorIds(sources, "monsters", issues);
        // A missing file listed in a manifest still registers its ID. A failed
        // enumeration, on the other hand, cannot establish that an ID is absent.
        var complete = issues.Skip(beforeDiscovery).All(issue => CatalogIssueCode.MissingFilePath(issue) is not null);
        var bossIds = new HashSet<string>(StringComparer.Ordinal);
        var usableIds = new HashSet<string>(StringComparer.Ordinal);
        var hashCollisions = NativeResourceIdentity.FindCollisions(ids);
        var sizes = new Dictionary<string, int?>(StringComparer.Ordinal);
        var actorFiles = NativeContentFileResolver.ResolveActorFiles(sources, "monsters", ids, issues);
        foreach (var id in ids)
        {
            // MonsterClass::Create copies the ID, removes its final TWO bytes
            // for the family path, then opens canonical info followed by art.
            // The discovery file's directory is not the definition directory.
            if (hashCollisions.Contains(id) || id.Length < 2 || id.Length > 63 || id.Any(character => character > 127))
            {
                sizes[id] = null; // Native byte truncation has not been reproduced here.
                usableIds.Add(id); // Uncertainty must defer numbering/cleanup, not prove removal.
                continue;
            }
            var stem = $"monsters/{id[..^2]}/{id}/{id}";
            var info = actorFiles.GetValueOrDefault(stem + ".info.darkest");
            var art = actorFiles.GetValueOrDefault(stem + ".art.darkest");
            // An allocated, zero-initialized native class still occupies table
            // slots, but does not prove that a combat definition was loaded.
            // Preserve its native size for numbering; reject only its placement.
            if (info is not null || art is not null) usableIds.Add(id);
            int? size = 0; // Zero-initialized ActorClass, also observed in the runtime table.
            foreach (var file in new[] { info, art }.OfType<EffectiveContentFile>())
            {
                var definition = ReadMonsterDefinition(file.Path, size, issues);
                size = definition.Size;
                if (definition.IsBoss) bossIds.Add(id);
            }
            sizes[id] = size;
        }
        return new AvailableMonsterDefinitions(usableIds, bossIds, sizes, complete);
    }

    private static (int? Size, bool IsBoss) ReadMonsterDefinition(string path, int? size, List<string> issues)
    {
        var isBoss = false;
        try
        {
            // A boss tag can precede a later size override in the same file.
            foreach (var (kind, body) in NativeDarkestReader.ReadRecords(path))
            {
                if (kind == "display" && body.Contains(".size", StringComparison.Ordinal))
                {
                    size = NativeDarkestReader.ReadInt(body, ".size");
                    if (size < 0) size = null;
                }
                else if (kind == "tag" && !isBoss && NativeDarkestReader.ReadString(body, ".id") == "boss")
                    isBoss = true;
            }
            return (size, isBoss);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issues.Add(CatalogIssueCode.FileReadIssue(path,
                EditorText.Format("Encounter_BossRead", path, EditorText.ReadError(ex))));
            return (null, false);
        }
    }

    private static IReadOnlyList<string> EnumerateMonsterInfoFiles(
        ActiveContentSource source, IReadOnlyList<string> enabledDlcPrefixes, List<string> issues)
    {
        try
        {
            return NativeContentFileResolver.EnumerateActorInfoFiles(source, enabledDlcPrefixes, "monsters", issues);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issues.Add($"Monster definition source could not be read: {source.Directory} ({ex.Message})");
            return [];
        }
    }

    private static bool TryReadMashDirectory(
        string relativePath,
        bool manifestDirectory,
        out string dungeonId,
        out string fileName)
    {
        dungeonId = string.Empty;
        fileName = string.Empty;
        var normalized = $"/{relativePath.Replace('\\', '/').TrimStart('/')}";
        const string marker = "/dungeons/";
        var markerIndex = normalized.IndexOf(marker,
            manifestDirectory ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0)
        {
            return false;
        }

        var dungeonStart = markerIndex + marker.Length;
        var dungeonEnd = normalized.IndexOf('/', dungeonStart);
        if (dungeonEnd <= dungeonStart)
        {
            return false;
        }
        dungeonId = normalized[dungeonStart..dungeonEnd];
        fileName = normalized[(normalized.LastIndexOf('/') + 1)..];
        return true;
    }

    private static IEnumerable<MashQuery> DescribeMashQueries(string relativePath, bool manifestDirectory)
    {
        if (!TryReadMashDirectory(relativePath, manifestDirectory, out var dungeonId, out var fileName)) yield break;

        // The physical directory is a Windows path, not the table ID passed to
        // MashGuide. Infer the authored table spelling from the filename while
        // allowing its directory alias (Cove/a.cove.2.mash.darkest). The actual
        // requested table is still compared ordinally by the current-table query.
        // Manifest discovery instead matches the original directory-tree bytes.
        var directory = Regex.Escape(dungeonId);
        foreach (var kind in Enum.GetValues<BattleEncounterSourceKind>())
        {
            var table = kind == BattleEncounterSourceKind.Standard
                ? $"(?<table>{(manifestDirectory ? directory : $"(?i:{directory})")})"
                : QueryTableName(dungeonId, kind);
            var match = Regex.Match(fileName, table + MashDifficultyQuery, RegexOptions.CultureInvariant);
            if (match.Success && int.TryParse(match.Groups["difficulty"].Value, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var difficulty) &&
                match.Groups["difficulty"].Value == difficulty.ToString(CultureInfo.InvariantCulture))
            {
                yield return new MashQuery(kind == BattleEncounterSourceKind.Standard
                    ? match.Groups["table"].Value : dungeonId, difficulty, kind);
            }
        }
    }

    private static bool MatchesMashQuery(string relativePath, MashQuery query, bool manifestDirectory) =>
        TryReadMashDirectory(relativePath, manifestDirectory, out var dungeonId, out var fileName) &&
        dungeonId.Equals(query.DungeonId, manifestDirectory ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) &&
        Regex.IsMatch(fileName, Regex.Escape(QueryTableName(query.DungeonId, query.SourceKind)) +
            "." + query.Difficulty.ToString(CultureInfo.InvariantCulture) + @".mash.darkest\z", RegexOptions.CultureInvariant);

    private static string QueryTableName(string dungeonId, BattleEncounterSourceKind kind) => kind switch
    {
        BattleEncounterSourceKind.Standard => dungeonId,
        BattleEncounterSourceKind.Conditional => "conditional",
        BattleEncounterSourceKind.Additional => "additional",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private sealed record AvailableMonsterDefinitions(
        HashSet<string> Ids,
        HashSet<string> BossIds,
        IReadOnlyDictionary<string, int?> Sizes,
        bool CompleteDiscovery)
    {
        private readonly HashSet<uint> _registeredKeys = Sizes.Keys.Select(Loc2LocalizationReader.HashName).ToHashSet();

        // An unmatched spelling with a registered native key is not a null actor.
        internal bool HasUnknownSize(string id) => Sizes.TryGetValue(id, out var size)
            ? size is null : _registeredKeys.Contains(Loc2LocalizationReader.HashName(id));

        internal BattleEncounterDefinition ResolveFormation(BattleEncounterDefinition row)
        {
            // FillOutBattle (x64 28385) skips null actors in all four slots.
            // Keep unplaceable rows intact for diagnostics and table numbering.
            // Installed Bridge rows must still match their manifest exactly.
            if (!CompleteDiscovery || row.TableGuard.Resolution?.HasUnresolvedSources == true ||
                row.IsManagedBridgeRow || row.MonsterIds.Count < 2 || row.MonsterIds.All(Ids.Contains))
                return row;
            foreach (var id in row.MonsterIds)
                if (!Ids.Contains(id) && (Sizes.ContainsKey(id) || HasUnknownSize(id)))
                    return row;

            var actors = row.MonsterIds.Where(Ids.Contains).ToArray();
            return actors.Length == 0 ? row : row with { MonsterIds = Array.AsReadOnly(actors) };
        }
    }
}
