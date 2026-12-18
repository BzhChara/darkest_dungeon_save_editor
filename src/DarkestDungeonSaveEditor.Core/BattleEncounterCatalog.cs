using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace DarkestDungeonSaveEditor.Core;

public enum BattleEncounterSourceKind
{
    Standard,
    Conditional,
    Additional
}

public enum BattleEncounterClassification
{
    Ordinary,
    FixedBoss,
    RoamingBoss,
    RoamingEncounter,
    ConditionalOrAdditional
}

public sealed record BattleEncounterFileFingerprint(
    string SourceId,
    string Path,
    string RelativePath,
    string Sha256);

public sealed record BattleEncounterTableGuard(
    string DungeonId,
    int Difficulty,
    string GameSavePath,
    string GameSaveSha256,
    IReadOnlyList<ActiveContentSource> ActiveSources,
    IReadOnlyList<BattleEncounterFileFingerprint> EffectiveFiles,
    string Fingerprint)
{
    public ActiveContentResolution? Resolution { get; init; }
}

public sealed record BattleEncounterDefinition(
    int MashType,
    int? MashIndex,
    BattleEncounterSourceKind SourceKind,
    IReadOnlyList<string> MonsterIds,
    double? Weight,
    string SourceLabel,
    string SourcePath,
    string SourceSha256,
    int SourceLine,
    bool CanPlaceDirectly,
    string UnavailableReason,
    BattleEncounterTableGuard TableGuard)
{
    internal ContentSourceLabel? LocalizedSource { get; init; }
    public string DisplaySourceLabel => LocalizedSource?.ToString() ?? SourceLabel;

    public string DisplayName => MonsterIds.Count == 0 ? EditorText.Get("BattleEncounterCatalog_001") : string.Join(" + ", MonsterIds);

    public string ChineseDisplayName =>
        MonsterNames.Count == MonsterIds.Count
            ? string.Join(
                " + ",
                MonsterNames.Select(name =>
                    string.IsNullOrWhiteSpace(name.Chinese) ? "—" : name.Chinese))
            : "—";

    public string OriginDungeonId { get; init; } = string.Empty;

    public int OriginDifficulty { get; init; }

    public string SourceRelativePath { get; init; } = string.Empty;

    public int SourceRecordIndex { get; init; }

    public string? RoamingId { get; init; }

    public BattleEncounterClassification Classification { get; init; }

    public bool HasKnownClassification { get; init; } = true;

    public bool ContainsBossMonster { get; init; }

    public IReadOnlyList<BilingualContentName> MonsterNames { get; init; } = [];

    public BattleMapAreaKind TargetAreaKind => MashType == 0
        ? BattleMapAreaKind.Corridor
        : BattleMapAreaKind.Room;
}

public sealed record BattleEncounterCatalogResult(
    string DungeonId,
    int Difficulty,
    IReadOnlyList<BattleEncounterDefinition> Encounters,
    IReadOnlyList<string> Issues,
    BattleEncounterTableGuard TableGuard)
{
    public IReadOnlyList<BattleEncounterDefinition> BridgeEncounters { get; init; } = [];

    public bool HasActiveGeneratedBridge { get; init; }

    public IReadOnlyList<BattleEncounterDefinition> DirectEncounters => Encounters
        .Where(encounter => encounter.CanPlaceDirectly)
        .ToArray();

    public IReadOnlyList<BattleEncounterDefinition> SpecialEncounters => Encounters
        .Where(encounter => encounter.SourceKind is
            BattleEncounterSourceKind.Conditional or BattleEncounterSourceKind.Additional)
        .ToArray();
}

public static partial class BattleEncounterCatalog
{
    public static BattleEncounterCatalogResult Load(
        ActiveContentSnapshot activeContent,
        BattleMapSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(activeContent);
        ArgumentNullException.ThrowIfNull(snapshot);
        using var buildScope = CatalogBuild.BeginIfNeeded();
        if (!Path.GetFullPath(activeContent.Profile.ProfileDirectory).Equals(
                Path.GetFullPath(snapshot.ProfileDirectory),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(EditorText.Get("BattleEncounterCatalog_002"));
        }

        var issues = new List<string>();
        var effectiveFiles = ResolveEffectiveMashFiles(
            activeContent.Sources,
            snapshot.DungeonId,
            snapshot.Difficulty,
            issues);
        var gameSavePath = Path.Combine(snapshot.ProfileDirectory, "persist.game.json");
        if (!File.Exists(gameSavePath))
        {
            throw new FileNotFoundException(EditorText.Get("BattleEncounterCatalog_003"), gameSavePath);
        }
        if (!ComputeSha256(gameSavePath).Equals(
                activeContent.SourceGameSha256,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                EditorText.Get("BattleEncounterCatalog_004"));
        }

        var fingerprints = effectiveFiles
            .Select(file => CaptureMashFingerprint(file, issues))
            .ToArray();
        var fileOrderIssue = issues.FirstOrDefault();
        var guard = new BattleEncounterTableGuard(
            snapshot.DungeonId,
            snapshot.Difficulty,
            Path.GetFullPath(gameSavePath),
            activeContent.SourceGameSha256,
            activeContent.Sources.ToArray(),
            fingerprints,
            ComputeTableFingerprint(fingerprints)) { Resolution = activeContent.Resolution };

        // The game still counts other enabled Bridge files. They cannot supply
        // new placements, even if all their monster IDs still resolve.
        var otherBridges = activeContent.Sources.Where(source =>
            ManagedBattleEncounterBridgeService.IsOtherLocalBridge(activeContent.Profile, source)).ToHashSet();
        var otherBridgePaths = effectiveFiles.Where(file => otherBridges.Contains(file.Source))
            .Select(file => Path.GetFullPath(file.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unparsedTypes = new HashSet<int>();
        var parsed = effectiveFiles
            .SelectMany(file => ParseFile(file, activeContent.Sources, guard, issues, unparsedTypes))
            .ToArray();
        var globalIssues = new List<string>();
        var availableMonsters = ResolveAvailableMonsterDefinitions(activeContent.Sources, globalIssues);
        var unavailableTypeReasons = parsed
            .Where(entry => entry.SourceKind == BattleEncounterSourceKind.Standard)
            .GroupBy(entry => entry.MashType)
            .ToDictionary(
                group => group.Key,
                group => fileOrderIssue is not null
                    ? EditorText.Format("BattleEncounterCatalog_005", fileOrderIssue)
                    : unparsedTypes.Contains(group.Key)
                    ? EditorText.Get("BattleEncounterCatalog_006")
                    : HasProvenFileOrder(group.ToArray(), out var reason) &&
                      HasProvenRowCounts(RuntimeRows(group, availableMonsters), availableMonsters, out reason) ? string.Empty : reason);
        var indexesByType = new Dictionary<int, int>();
        issues.AddRange(unavailableTypeReasons.Where(pair => !string.IsNullOrEmpty(pair.Value))
            .Select(pair => EditorText.Format("BattleEncounterCatalog_007", pair.Key, pair.Value)));
        var encounters = new List<BattleEncounterDefinition>(parsed.Length);
        foreach (var entry in parsed)
        {
            if (entry.SourceKind != BattleEncounterSourceKind.Standard)
            {
                encounters.Add(entry with
                {
                    MashIndex = null,
                    CanPlaceDirectly = false,
                    UnavailableReason = EditorText.Get("BattleEncounterCatalog_008")
                });
                continue;
            }

            if (IsNativeSkippedRow(entry, availableMonsters))
            {
                encounters.Add(entry with { MashIndex = null, CanPlaceDirectly = false,
                    UnavailableReason = EditorText.Get("BattleEncounterCatalog_009") });
                issues.Add(EditorText.Format("BattleEncounterCatalog_010", entry.SourcePath, entry.SourceLine));
                continue;
            }
            var nextIndex = indexesByType.GetValueOrDefault(entry.MashType);
            indexesByType[entry.MashType] = nextIndex + 1;
            if (!string.IsNullOrEmpty(unavailableTypeReasons.GetValueOrDefault(entry.MashType)))
            {
                encounters.Add(entry with
                {
                    MashIndex = null,
                    CanPlaceDirectly = false,
                    UnavailableReason = unavailableTypeReasons[entry.MashType]
                });
                continue;
            }

            encounters.Add(entry with
            {
                MashIndex = nextIndex,
                CanPlaceDirectly = entry.MonsterIds.Count > 0,
                UnavailableReason = entry.MonsterIds.Count == 0 ? EditorText.Get("BattleEncounterCatalog_Maintenance_004") : string.Empty
            });
        }

        var globalRows = ResolveGlobalEffectiveMashFiles(
                activeContent.Sources,
                globalIssues)
            .Where(file => !otherBridges.Contains(file.Source))
            .SelectMany(file => ParseFile(file, activeContent.Sources, guard, globalIssues))
            .ToArray();
        var bridgeCandidateRows = globalRows.Where(IsBridgeCandidate).ToArray();
        var localization = ContentLocalizationCatalog.Load(
            activeContent,
            parsed
                .Concat(bridgeCandidateRows)
                .SelectMany(encounter => encounter.MonsterIds)
                .Distinct(StringComparer.Ordinal)
                .Select(ContentLocalizationCatalog.GetMonsterNameKey));
        globalIssues.AddRange(localization.Issues);
        var classifiedRows = encounters.Concat(globalRows)
            .DistinctBy(ManagedBattleEncounterBridgeService.ClassificationKey, StringComparer.OrdinalIgnoreCase)
            .Select(encounter => ClassifyEncounter(encounter, availableMonsters.BossIds)).ToArray();
        var managedClassifications = ManagedBattleEncounterBridgeService.ReadClassificationOverrides(
            activeContent, classifiedRows, globalIssues);
        BattleEncounterDefinition ClassifyWithOrigin(BattleEncounterDefinition encounter)
        {
            var classified = ClassifyEncounter(encounter, availableMonsters.BossIds);
            if (otherBridgePaths.Contains(encounter.SourcePath))
                return classified with
                {
                    CanPlaceDirectly = false,
                    HasKnownClassification = false,
                    UnavailableReason = EditorText.Format("ManagedBattleEncounterBridgeService_Classification_005", encounter.DisplayName)
                };
            return managedClassifications.TryGetValue(ManagedBattleEncounterBridgeService.ClassificationKey(encounter), out var original)
                ? classified with { Classification = original ?? classified.Classification, HasKnownClassification = original.HasValue }
                : classified;
        }
        for (var index = 0; index < encounters.Count; index++)
        {
            encounters[index] = LocalizeEncounter(
                ClassifyWithOrigin(encounters[index]),
                localization);
            var missingIds = GetMissingMonsterIds(encounters[index], availableMonsters.Ids);
            if (encounters[index].CanPlaceDirectly && missingIds.Length > 0)
            {
                // Keep the native row and its index: removing it would renumber valid rows.
                encounters[index] = encounters[index] with
                {
                    CanPlaceDirectly = false,
                    UnavailableReason = EditorText.Get("BattleEncounterCatalog_011") + string.Join(", ", missingIds)
                };
                issues.Add(
                    EditorText.Format("BattleEncounterCatalog_012", encounters[index].MashIndex) +
                    FormatUnresolvedEncounter(CreateUnresolvedEncounterDiagnostic(
                        encounters[index], missingIds, availableMonsters.Ids)));
            }
        }

        AddUnresolvedEncounterIssues(bridgeCandidateRows, availableMonsters.Ids, globalIssues);
        foreach (var row in bridgeCandidateRows)
        {
            if (!HasProvenRowCounts([row], availableMonsters, out var reason))
                globalIssues.Add(EditorText.Format("BattleEncounterCatalog_013", reason));
        }

        var bridgeEncounters = bridgeCandidateRows
            .Where(encounter => encounter.MonsterIds.All(availableMonsters.Ids.Contains))
            .Where(encounter => HasProvenRowCounts([encounter], availableMonsters, out _))
            .Select(encounter => LocalizeEncounter(
                ClassifyWithOrigin(encounter) with
                {
                    MashIndex = null,
                    CanPlaceDirectly = false,
                    UnavailableReason = EditorText.Get("BattleEncounterCatalog_014")
                },
                localization))
            .Where(encounter => encounter.HasKnownClassification)
            .OrderBy(encounter => encounter.OriginDungeonId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(encounter => encounter.OriginDifficulty)
            .ThenBy(encounter => encounter.MashType)
            .ThenBy(encounter => encounter.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(encounter => encounter.SourcePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(encounter => encounter.SourceLine)
            .ThenBy(encounter => encounter.SourceRecordIndex)
            .ToArray();
        issues.AddRange(globalIssues);

        return new BattleEncounterCatalogResult(
            snapshot.DungeonId,
            snapshot.Difficulty,
            encounters,
            issues.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            guard)
        {
            BridgeEncounters = bridgeEncounters,
            HasActiveGeneratedBridge = activeContent.Sources.Any(source =>
                ManagedBattleEncounterBridgeService.IsManagedBridgeSource(source) ||
                source.DisplayName.StartsWith(
                    "DDSE Encounter Bridge",
                    StringComparison.OrdinalIgnoreCase) ||
                File.Exists(Path.Combine(source.Directory, "ddse-encounter-bridge.json")) ||
                File.Exists(Path.Combine(source.Directory, "ddse-encounter-bridge-probe.json")))
        };
    }

    public static void ValidateGuard(BattleEncounterTableGuard guard)
    {
        ActiveContentResolver.ValidateSourceBindings(guard.Resolution, guard.ActiveSources);
        ArgumentNullException.ThrowIfNull(guard);
        if (!File.Exists(guard.GameSavePath) ||
            !ComputeSha256(guard.GameSavePath).Equals(
                guard.GameSaveSha256,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                EditorText.Get("BattleEncounterCatalog_015"));
        }

        var issues = new List<string>();
        var currentFiles = ResolveEffectiveMashFiles(
                guard.ActiveSources,
                guard.DungeonId,
                guard.Difficulty,
                issues)
            .Select(file => CaptureMashFingerprint(file, issues))
            .ToArray();
        if (issues.Count > 0 ||
            !currentFiles.SequenceEqual(guard.EffectiveFiles) ||
            !ComputeTableFingerprint(currentFiles).Equals(
                guard.Fingerprint,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                EditorText.Get("BattleEncounterCatalog_016"));
        }
    }

    public static void ValidateDirectEncounter(BattleEncounterDefinition encounter)
    {
        ArgumentNullException.ThrowIfNull(encounter);
        if (!encounter.CanPlaceDirectly ||
            encounter.MashIndex is null or < 0 ||
            encounter.SourceKind != BattleEncounterSourceKind.Standard)
        {
            throw new InvalidOperationException(EditorText.Get("BattleEncounterCatalog_017"));
        }

        ValidateGuard(encounter.TableGuard);
        var parsed = ParseGuardedFiles(encounter.TableGuard, BattleEncounterSourceKind.Standard, encounter.MashType);
        var monsters = ResolveAvailableMonsterDefinitions(encounter.TableGuard.ActiveSources, []);
        var rows = RuntimeRows(parsed
            .Where(candidate =>
                candidate.SourceKind == BattleEncounterSourceKind.Standard &&
                candidate.MashType == encounter.MashType), monsters);
        if (!HasProvenFileOrder(rows, out _) || !HasProvenRowCounts(rows, monsters, out _) ||
            encounter.MashIndex.Value >= rows.Length)
        {
            throw new InvalidOperationException(
                EditorText.Get("BattleEncounterCatalog_018"));
        }

        var expected = rows[encounter.MashIndex.Value];
        if (!SameEncounterIdentity(encounter, expected))
        {
            throw new InvalidOperationException(
                EditorText.Get("BattleEncounterCatalog_019"));
        }
        ValidateMonsterDefinitions(encounter);
    }

    public static void ValidateSpecialEncounter(BattleEncounterDefinition encounter)
    {
        ArgumentNullException.ThrowIfNull(encounter);
        if (encounter.MonsterIds.Count == 0 || encounter.CanPlaceDirectly ||
            encounter.MashIndex is not null ||
            encounter.SourceKind is not (
                BattleEncounterSourceKind.Conditional or BattleEncounterSourceKind.Additional))
        {
            throw new InvalidOperationException(EditorText.Get("BattleEncounterCatalog_020"));
        }

        ValidateGuard(encounter.TableGuard);
        var matches = ParseGuardedFiles(encounter.TableGuard)
            .Any(candidate =>
                candidate.SourceKind is
                    BattleEncounterSourceKind.Conditional or BattleEncounterSourceKind.Additional &&
                SameEncounterIdentity(encounter, candidate));
        if (!matches)
        {
            throw new InvalidOperationException(
                EditorText.Get("BattleEncounterCatalog_021"));
        }
    }

    public static void ValidateBridgeEncounter(BattleEncounterDefinition encounter)
    {
        ArgumentNullException.ThrowIfNull(encounter);
        if (!encounter.HasKnownClassification || !IsBridgeCandidate(encounter) ||
            encounter.CanPlaceDirectly ||
            encounter.MashIndex is not null)
        {
            throw new InvalidOperationException(
                EditorText.Get("BattleEncounterCatalog_022"));
        }

        ValidateGuard(encounter.TableGuard);
        ValidateMonsterDefinitions(encounter);
        var issues = new List<string>();
        var matchingFiles = ResolveEffectiveMashFiles(
                encounter.TableGuard.ActiveSources,
                encounter.OriginDungeonId,
                encounter.OriginDifficulty,
                issues)
            .Where(file => file.Query.SourceKind == encounter.SourceKind &&
                file.Query.Difficulty == encounter.OriginDifficulty &&
                file.Query.DungeonId.Equals(encounter.OriginDungeonId, StringComparison.Ordinal) &&
                Path.GetFullPath(file.Path).Equals(Path.GetFullPath(encounter.SourcePath), StringComparison.OrdinalIgnoreCase) &&
                file.RelativePath.Equals(
                    encounter.SourceRelativePath,
                    StringComparison.Ordinal))
            .ToArray();
        if (matchingFiles.Length == 0)
        {
            throw new InvalidOperationException(
                EditorText.Get("BattleEncounterCatalog_023"));
        }

        // Reopened files may occupy more than one native result slot. The full
        // query/file/hash/record identity proves the source, not its multiplicity.
        var matches = matchingFiles.SelectMany(file => ParseFile(
                file,
                encounter.TableGuard.ActiveSources,
                encounter.TableGuard,
                issues))
            .Any(candidate => IsBridgeCandidate(candidate) && SameEncounterIdentity(encounter, candidate));
        if (!matches)
        {
            throw new InvalidOperationException(
                EditorText.Get("BattleEncounterCatalog_024"));
        }
    }

    private static string[] GetMissingMonsterIds(
        BattleEncounterDefinition encounter,
        IReadOnlySet<string> availableIds) => encounter.MonsterIds
        .Where(monsterId => !availableIds.Contains(monsterId))
        .Distinct(StringComparer.Ordinal)
        .ToArray();

    private static void ValidateMonsterDefinitions(BattleEncounterDefinition encounter)
    {
        if (encounter.MonsterIds.Count == 0)
            throw new InvalidOperationException(EditorText.Get("BattleEncounterCatalog_025"));
        var availableMonsters = ResolveAvailableMonsterDefinitions(encounter.TableGuard.ActiveSources, []);
        var missingIds = GetMissingMonsterIds(encounter, availableMonsters.Ids);
        if (missingIds.Length > 0)
        {
            throw new InvalidOperationException(
                EditorText.Get("BattleEncounterCatalog_026") + string.Join(", ", missingIds));
        }
        if (!HasProvenRowCounts([encounter], availableMonsters, out var reason))
            throw new InvalidOperationException(reason);
    }

    private static IReadOnlyList<EffectiveMashFile> ResolveEffectiveMashFiles(
        IReadOnlyList<ActiveContentSource> sources,
        string dungeonId,
        int difficulty,
        List<string> issues)
    {
        var enabledDlcPrefixes = ContentFileOverlay.GetEnabledDlcPrefixes(sources);
        var candidates = new List<ContentFileCandidate>();
        foreach (var source in sources)
        {
            var discoveryIssues = new List<string>();
            foreach (var path in EnumerateMashFiles(source, enabledDlcPrefixes, discoveryIssues))
            {
                var relativePath = ContentFileOverlay.NormalizeRelativePath(source, path);
                if (relativePath is not null)
                {
                    candidates.Add(new ContentFileCandidate(source, path));
                }
            }

            issues.AddRange(discoveryIssues.Where(issue =>
                issue.StartsWith("Encounter content source is missing:", StringComparison.Ordinal) ||
                issue.StartsWith("Encounter content source could not be scanned:", StringComparison.Ordinal) ||
                issue.StartsWith("Encounter Mod manifest could not be read:", StringComparison.Ordinal)));
        }

        return Enum.GetValues<BattleEncounterSourceKind>().SelectMany(kind =>
            ResolveMashQuery(candidates, sources, new MashQuery(dungeonId, difficulty, kind), issues)).ToArray();
    }

    private static IReadOnlyList<BattleEncounterDefinition> ParseGuardedFiles(
        BattleEncounterTableGuard guard,
        BattleEncounterSourceKind? sourceKind = null,
        int? mashType = null)
    {
        var issues = new List<string>();
        var effectiveFiles = ResolveEffectiveMashFiles(
            guard.ActiveSources,
            guard.DungeonId,
            guard.Difficulty,
            issues);
        var parsed = effectiveFiles
            .Where(file => sourceKind is null || file.Query.SourceKind == sourceKind)
            .SelectMany(file => ParseFile(file, guard.ActiveSources, guard, issues,
                reportNativeAdjustments: false, onlyMashType: mashType))
            .ToArray();
        if (issues.Count > 0)
        {
            throw new InvalidOperationException(
                EditorText.Get("BattleEncounterCatalog_027"));
        }

        return parsed;
    }

    private static bool SameEncounterIdentity(
        BattleEncounterDefinition left,
        BattleEncounterDefinition right) =>
        left.MashType == right.MashType &&
        left.SourceKind == right.SourceKind &&
        left.SourceLine == right.SourceLine &&
        left.SourceRecordIndex == right.SourceRecordIndex &&
        Path.GetFullPath(left.SourcePath).Equals(
            Path.GetFullPath(right.SourcePath),
            StringComparison.OrdinalIgnoreCase) &&
        left.SourceSha256.Equals(right.SourceSha256, StringComparison.OrdinalIgnoreCase) &&
        left.SourceRelativePath.Equals(
            right.SourceRelativePath,
            StringComparison.OrdinalIgnoreCase) &&
        left.OriginDungeonId.Equals(
            right.OriginDungeonId,
            StringComparison.Ordinal) &&
        left.OriginDifficulty == right.OriginDifficulty &&
        string.Equals(left.RoamingId, right.RoamingId, StringComparison.Ordinal) &&
        Nullable.Equals(left.Weight, right.Weight) &&
        left.MonsterIds.SequenceEqual(right.MonsterIds, StringComparer.Ordinal);

    private static bool IsBridgeCandidate(BattleEncounterDefinition encounter) =>
        encounter.MonsterIds.Count > 0 &&
        (((encounter.SourceKind is BattleEncounterSourceKind.Conditional or
            BattleEncounterSourceKind.Additional) && encounter.MashType is 0 or 1) ||
         encounter.SourceKind == BattleEncounterSourceKind.Standard &&
         encounter.MashType is 0 or 1 or 2);

    private static BattleEncounterDefinition ClassifyEncounter(
        BattleEncounterDefinition encounter,
        IReadOnlySet<string> bossMonsterIds)
    {
        var containsBossMonster = encounter.MonsterIds.Any(bossMonsterIds.Contains);
        var classification = encounter.MashType switch
        {
            2 => BattleEncounterClassification.FixedBoss,
            0 or 1 when !string.IsNullOrWhiteSpace(encounter.RoamingId) && containsBossMonster =>
                BattleEncounterClassification.RoamingBoss,
            0 or 1 when !string.IsNullOrWhiteSpace(encounter.RoamingId) =>
                BattleEncounterClassification.RoamingEncounter,
            0 or 1 when encounter.SourceKind is
                    BattleEncounterSourceKind.Conditional or BattleEncounterSourceKind.Additional ||
                encounter.Weight is <= 0 =>
                BattleEncounterClassification.ConditionalOrAdditional,
            _ => BattleEncounterClassification.Ordinary
        };
        return encounter with
        {
            Classification = classification,
            ContainsBossMonster = containsBossMonster
        };
    }

    private static BattleEncounterDefinition LocalizeEncounter(
        BattleEncounterDefinition encounter,
        ContentLocalizationCatalog localization) =>
        encounter with
        {
            MonsterNames = encounter.MonsterIds
                .Select(localization.GetMonsterName)
                .ToArray()
        };

    private static IEnumerable<BattleEncounterDefinition> ParseFile(
        EffectiveMashFile file,
        IReadOnlyList<ActiveContentSource> activeSources,
        BattleEncounterTableGuard guard,
        List<string> issues,
        HashSet<int>? unparsedTypes = null,
        bool reportNativeAdjustments = true,
        int? onlyMashType = null)
    {
        NativeDarkestReader.Record[] records;
        try
        {
            records = NativeDarkestReader.ReadRecordsWithLocationsFromText(File.ReadAllText(file.Path)).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            issues.Add($"Encounter mash could not be read: {file.Path} ({ex.Message})");
            foreach (var type in new[] { 0, 1, 2 }) unparsedTypes?.Add(type);
            yield break;
        }

        var sourceKind = file.Query.SourceKind;
        var sourceHash = ComputeSha256(file.Path);
        var sourceLabel = ContentSourceLabelFormatter.Create(
            file.Source.Id,
            file.ProviderSources,
            activeSources);
        foreach (var record in records)
        {
            var mashType = record.Kind switch
            {
                "hall" => 0,
                "room" => 1,
                "boss" => 2,
                _ => -1
            };
            if (mashType < 0 || onlyMashType is not null && mashType != onlyMashType)
            {
                continue;
            }

            var actorSlots = NativeDarkestReader.ReadRawStringSlots(record.Body, ".types", 5).ToArray();
            // Empty quoted actors still occupy native slots. Limit the raw
            // slots before removing empty actors from the displayed formation.
            string[] monsters;
            string? roamingId;
            try
            {
                monsters = actorSlots.Take(4).Select(token => ReadEncounterString(token, 31))
                    .Where(token => token.Length > 0).ToArray();
                roamingId = NativeDarkestReader.ReadString(record.Body, ".random_dungeon_roaming_id") is { } value
                    ? ReadEncounterString(value, 63) : null;
            }
            catch (DecoderFallbackException)
            {
                if (sourceKind == BattleEncounterSourceKind.Standard) unparsedTypes?.Add(mashType);
                issues.Add(EditorText.Format("BattleEncounterCatalog_028", file.Path, record.SourceLine));
                continue;
            }
            // MashGuide zero-initializes all four actors before the optional
            // .types read. Missing, bare and quoted-empty lists all retain a
            // native slot for index/append/maintenance, but cannot be placed.
            if (monsters.Length == 0 && reportNativeAdjustments)
                issues.Add(EditorText.Format("BattleEncounterCatalog_029", file.Path, record.SourceLine));
            // MashGuide's .types parser copies exactly four 32-byte slots;
            // fifth and later IDs never reach AddMashEntry.
            if (actorSlots.Length > 4)
            {
                if (reportNativeAdjustments)
                    issues.Add(CatalogIssueCode.FormatEncounterSlots(file.Path, record.SourceLine, record.RecordIndex));
            }

            double? weight = ReadNativeChance(record.Body);

            yield return new BattleEncounterDefinition(
                mashType,
                null,
                sourceKind,
                monsters,
                weight,
                sourceLabel.ToString(),
                Path.GetFullPath(file.Path),
                sourceHash,
                record.SourceLine,
                false,
                string.Empty,
                guard)
            {
                LocalizedSource = sourceLabel,
                OriginDungeonId = file.Query.DungeonId,
                OriginDifficulty = file.Query.Difficulty,
                SourceRelativePath = file.RelativePath,
                SourceRecordIndex = record.RecordIndex,
                RoamingId = roamingId
            };
        }
    }

    private static string ComputeTableFingerprint(
        IReadOnlyList<BattleEncounterFileFingerprint> files)
    {
        var canonical = string.Join(
            "\n",
            files.Select(file =>
                $"{file.SourceId}\t{file.RelativePath}\t{file.Path}\t{file.Sha256}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    private static BattleEncounterFileFingerprint CaptureMashFingerprint(EffectiveMashFile file, List<string> issues)
    {
        var hash = string.Empty;
        try { hash = ComputeSha256(file.Path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            issues.Add($"Encounter mash could not be read: {file.Path} ({error.Message})");
        }
        return new(file.Source.Id, Path.GetFullPath(file.Path), file.RelativePath, hash);
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
