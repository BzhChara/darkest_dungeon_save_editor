using System.Text.Json;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public sealed record EditorBattleMaintenanceResult(bool Changed, bool Deferred, int RemovedCombinations,
    int ReindexedCombinations, int ClearedBattles, string? BackupDirectory, IReadOnlyList<string> Reasons)
{
    public static EditorBattleMaintenanceResult Unchanged { get; } = new(false, false, 0, 0, 0, null, []);
    public string? DeferredReason { get; init; }
    public bool RetryWhenGameExits { get; init; }
    public bool RequiresWrite { get; init; }
    public int ReindexedBattles { get; init; }
    public bool RecoveryPerformed { get; init; }
    public string Message => RecoveryPerformed && !Deferred && RemovedCombinations == 0 && ReindexedCombinations == 0 && ClearedBattles == 0 && ReindexedBattles == 0
        ? EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_001")
        : Deferred
        ? DeferredReason ?? EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_002")
        : EditorText.Format("ManagedBattleEncounterBridgeService_Maintenance_003", RemovedCombinations, ReindexedCombinations) +
          EditorText.Format("ManagedBattleEncounterBridgeService_Maintenance_004", ReindexedBattles, ClearedBattles, BackupDirectory, string.Join("；", Reasons));
}

public sealed partial class ManagedBattleEncounterBridgeService
{
    private EditorBattleHistory? _battleHistory;
    private readonly SemaphoreSlim _maintenanceGate = new(1, 1);
    private string? _maintenanceCheckedKey;
    private string? _maintenanceScratch;
    internal Action<string>? BeforeMaintenanceReplace { get; set; }
    internal Action<string>? AfterMaintenanceReplace { get; set; }

    public bool CanRetryDeferredMaintenance => !_gameRunningProbe();

    /// <summary>Explicit offline maintenance. Catalog readers themselves remain read-only.</summary>
    public async Task<EditorBattleMaintenanceResult> ReconcileAsync(ActiveContentSnapshot content,
        string gameDirectory, string? localModDirectory, CancellationToken cancellationToken = default,
        bool inspectOnly = false)
    {
        await _maintenanceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Missing editor configuration must not report successful maintenance.
            localModDirectory = LocalModDirectory.Resolve(gameDirectory, localModDirectory, required: true);
            var owner = ValidateMaintenanceSources(content, cancellationToken);
            SaveEditService.RequireNoUnfinishedSave(_locations, content.Profile);
            var recovery = await RecoverInterruptedMaintenanceAsync(content, gameDirectory,
                localModDirectory, cancellationToken, inspectOnly).ConfigureAwait(false);
            if (inspectOnly && recovery) return EditorBattleMaintenanceResult.Unchanged with { RequiresWrite = true };
            var result = await ReconcileCoreAsync(content, owner, gameDirectory, localModDirectory, cancellationToken, inspectOnly).ConfigureAwait(false);
            return recovery ? result with { Changed = true, RecoveryPerformed = true } : result;
        }
        finally
        {
            // Staging is disposable; committed backups contain the original save,
            // original package and replacement plan. Polling must not grow archives.
            var scratch = _maintenanceScratch;
            _maintenanceScratch = null;
            if (scratch is not null && IsWithinDirectory(scratch, Path.Combine(_locations.WorkspaceDirectory, "encounter_maintenance")))
            {
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            _maintenanceGate.Release();
        }
    }

    private static SaveProfile ValidateMaintenanceSources(ActiveContentSnapshot content, CancellationToken token)
    {
        var owner = ValidateBridgeSources(content.Profile, content, token, out var currentIssues);
        var unresolved = content.Issues.Concat(currentIssues).FirstOrDefault(issue =>
            issue.StartsWith("Failed to read local Mod project", StringComparison.Ordinal) ||
            issue.StartsWith("Ignored ", StringComparison.Ordinal));
        if (unresolved is not null)
            throw new InvalidOperationException(EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_005") + unresolved);
        return owner;
    }

    private async Task<EditorBattleMaintenanceResult> ReconcileCoreAsync(ActiveContentSnapshot content, SaveProfile profile,
        string gameDirectory, string? localModDirectory, CancellationToken token, bool inspectOnly)
    {
        var installRoot = LocalModDirectory.Resolve(gameDirectory, localModDirectory, required: true)!;
        var title = GetProjectTitle(profile);
        var package = Path.Combine(installRoot, GetPackageDirectoryName(profile));
        ValidateManagedPackagePath(installRoot, package);
        var manifestPath = Path.Combine(package, ManifestFileName);
        var hashes = ProfileCatalogSnapshotReader.CaptureHashes(profile);
        if (hashes["persist.game.json"] != content.SourceGameSha256)
            throw new IOException(EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_006"));
        var fingerprint = BattleEncounterCatalog.CaptureContentFingerprint(content.Sources);
        var externalSources = content.Sources.Where(source => !Path.GetFullPath(source.Directory)
            .Equals(package, StringComparison.OrdinalIgnoreCase)).ToArray();
        var externalFingerprint = BattleEncounterCatalog.CaptureContentFingerprint(externalSources);
        var journalRoots = ProfileBackupPaths.Roots(_locations, profile).Where(Directory.Exists).ToArray();
        var journalStamp = string.Join('|', journalRoots.SelectMany(root => Directory.EnumerateFiles(root,
            "commit-result.json", SearchOption.AllDirectories)).Order(StringComparer.Ordinal).Select(path =>
                path + ":" + File.GetLastWriteTimeUtc(path).Ticks));
        var packageHash = File.Exists(manifestPath) ? ComputeSha256(manifestPath) : string.Empty;
        var key = Path.GetFullPath(profile.ProfileDirectory) + fingerprint + packageHash + journalStamp + string.Join('|', hashes.Values);
        if (_maintenanceCheckedKey == key) return EditorBattleMaintenanceResult.Unchanged;

        var inRaid = QuantityItemSaveScene.Read(content).Context == QuantityItemSaveContext.Raid;
        var finalContent = content;
        var reasons = new List<string>();
        var removed = 0;
        var reindexed = 0;
        var invalidated = false;
        var allBridgeBindings = new Dictionary<(string Dungeon, int Difficulty, int Type), HashSet<int>>();
        var affectedBridgeTables = new HashSet<(string Dungeon, int Difficulty, int Type)>();
        var stagedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var originalFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? workspace = null;
        string Workspace() => workspace ??= _maintenanceScratch = Path.Combine(_locations.WorkspaceDirectory, "encounter_maintenance",
            $"{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}");

        if (Directory.Exists(package))
        {
            RejectReparsePoint(installRoot, EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_008"));
            RejectReparsePoint(package, EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_009"));
            var manifest = ReadManifest(manifestPath);
            ValidateManifestIdentity(manifest, profile, title);
            foreach (var table in manifest.Tables)
            foreach (var type in table.Entries.GroupBy(entry => entry.MashType))
                allBridgeBindings[(table.DungeonId, table.Difficulty, type.Key)] =
                    type.Select(entry => entry.MashIndex).ToHashSet();
            var stage = Path.Combine(Workspace(), "package");
            CopyDirectory(package, stage);
            foreach (var path in Directory.EnumerateFiles(package, "*", SearchOption.AllDirectories))
                originalFiles[path] = ComputeSha256(path);
            var monsters = BattleEncounterCatalog.ReadMaintenanceMonsterSizes(content.Sources, usableOnly: true);
            var sourceFingerprint = ComputeContentFingerprint(content.Sources);
            var metadataChanged = false;
            foreach (var table in manifest.Tables)
            {
                var liveMash = Path.GetFullPath(Path.Combine(package, table.RelativeMashPath));
                var stageMash = Path.Combine(stage, table.RelativeMashPath);
                ValidateExistingTable(table, liveMash, sourceFingerprint, requireCurrentContentFingerprint: false);
                // Earlier generators placed options after .types. A short
                // formation therefore contains option tokens in native slots.
                // Retire those records, per the configured cleanup policy; do
                // not teach the general parser to ignore those monster IDs.
                // Ownership requires the entire old generated file, its hash,
                // and every authored ordinal to match the existing manifest.
                var oldGeneratedFile = File.ReadAllText(liveMash) == string.Concat(table.Entries.Select(entry =>
                        $"{(entry.MashType == 0 ? "hall" : entry.MashType == 1 ? "room" : "boss")}: .chance 0 .types {string.Join(' ', entry.MonsterIds)}" +
                        (entry.MashType == 2 ? string.Empty : " .limit 1 .can_be_ambush false") + Environment.NewLine));
                var obsoleteEntries = new HashSet<ManagedBridgeEncounterManifest>();
                // Use the installed carrier's authored ordinals to verify ownership,
                // even when a missing/oversized unit has no usable runtime index.
                var verificationSources = content.Sources.Any(source => Path.GetFullPath(source.Directory)
                    .Equals(package, StringComparison.OrdinalIgnoreCase)) ? content.Sources :
                    content.Sources.Append(new ActiveContentSource($"local:{title}", title, "local", package, -1)).ToArray();
                foreach (var type in table.Entries.Select(entry => entry.MashType).Distinct())
                {
                    var authored = BattleEncounterCatalog.ReadMaintenanceTable(content with { Sources = verificationSources },
                        table.DungeonId, table.Difficulty, type, authoredOnly: true)
                        .Where(row => Path.GetFullPath(row.SourcePath).Equals(liveMash, StringComparison.OrdinalIgnoreCase))
                        .OrderBy(row => row.SourceRecordIndex).ToArray();
                    var entries = table.Entries.Where(entry => entry.MashType == type).OrderBy(entry => entry.FileRowIndex).ToArray();
                    if (authored.Length != entries.Length || entries.Where((entry, index) => entry.FileRowIndex != index).Any())
                        throw new InvalidDataException(EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_010"));
                    foreach (var (entry, index) in entries.Select((entry, index) => (entry, index)))
                    {
                        if (entry.MonsterIds.SequenceEqual(authored[index].MonsterIds, StringComparer.Ordinal)) continue;
                        if (!oldGeneratedFile)
                            throw new InvalidDataException(EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_010"));
                        obsoleteEntries.Add(entry);
                    }
                }
                var retained = new List<ManagedBridgeEncounterManifest>();
                foreach (var entry in table.Entries)
                {
                    if (obsoleteEntries.Contains(entry))
                    {
                        affectedBridgeTables.Add((table.DungeonId, table.Difficulty, entry.MashType));
                        removed++;
                        invalidated = true;
                        reasons.Add(EditorText.Format("ManagedBattleEncounterBridgeService_Maintenance_011", table.DungeonId, table.Difficulty, entry.MashType, entry.MashIndex));
                        continue;
                    }
                    var missing = entry.MonsterIds.Where(id => !monsters.ContainsKey(id)).ToArray();
                    if (missing.Length == 0 && entry.MonsterIds.Any(id => monsters[id] is null))
                        throw new InvalidOperationException(EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_012") + string.Join(", ", entry.MonsterIds));
                    if (missing.Length > 0 || entry.MonsterIds.Count > 4 || entry.MonsterIds.Sum(id => monsters[id] ?? 0) > 4)
                    {
                        affectedBridgeTables.Add((table.DungeonId, table.Difficulty, entry.MashType));
                        removed++;
                        invalidated = true;
                        reasons.Add($"{table.DungeonId}/{table.Difficulty}/{entry.MashType}/{entry.MashIndex}：" +
                            (missing.Length > 0 ? EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_013") + string.Join(", ", missing) : EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_014")));
                    }
                    else retained.Add(entry);
                }
                // Rebuild only the editor's dedicated rows. Empty tables remain valid
                // empty files, avoiding an unrelated directory/manifest deletion transaction.
                File.WriteAllText(stageMash, string.Empty, Utf8NoBom);
                var ordinals = new Dictionary<int, int>();
                foreach (var entry in retained)
                {
                    File.AppendAllText(stageMash, EncounterBridgeRow.Format(entry.MashType, entry.MonsterIds), Utf8NoBom);
                    entry.FileRowIndex = ordinals.GetValueOrDefault(entry.MashType);
                    ordinals[entry.MashType] = entry.FileRowIndex.Value + 1;
                }
                table.Entries = retained;
                metadataChanged |= table.ContentFingerprint != sourceFingerprint;
                table.ContentFingerprint = sourceFingerprint;
                table.GeneratedMashSha256 = ComputeSha256(stageMash);
            }
            WriteManagedPackage(stage, package, manifest);
            var installedSource = content.Sources.SingleOrDefault(source =>
                Path.GetFullPath(source.Directory).Equals(package, StringComparison.OrdinalIgnoreCase));
            var sources = content.Sources.Where(source => !Path.GetFullPath(source.Directory)
                .Equals(package, StringComparison.OrdinalIgnoreCase)).ToList();
            sources.Add(installedSource is null
                ? new ActiveContentSource($"local:{title}", title, "local", stage,
                    checked(sources.Where(source => source.Kind is "local" or "workshop").Select(source => source.LoadOrder).DefaultIfEmpty(1000).Min() - 1))
                : installedSource with { Directory = stage });
            var stagedContent = content with { Sources = sources };
            // An installed but disabled package cannot supply runtime map indexes.
            if (installedSource is not null) finalContent = stagedContent;
            foreach (var table in manifest.Tables)
            foreach (var type in table.Entries.Select(entry => entry.MashType).Distinct())
            {
                var rows = BattleEncounterCatalog.ReadMaintenanceTable(stagedContent, table.DungeonId, table.Difficulty, type)
                    .Where(row => Path.GetFullPath(row.SourcePath).Equals(Path.GetFullPath(Path.Combine(stage, table.RelativeMashPath)), StringComparison.OrdinalIgnoreCase))
                    .OrderBy(row => row.SourceRecordIndex).ToArray();
                foreach (var entry in table.Entries.Where(entry => entry.MashType == type))
                {
                    var row = rows.ElementAtOrDefault(entry.FileRowIndex!.Value);
                    if (row is null || !row.CanPlaceDirectly || !row.MonsterIds.SequenceEqual(entry.MonsterIds, StringComparer.Ordinal))
                        throw new InvalidOperationException(EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_015"));
                    if (entry.MashIndex != row.MashIndex)
                    {
                        affectedBridgeTables.Add((table.DungeonId, table.Difficulty, type));
                        reasons.Add($"{table.DungeonId}/{table.Difficulty}/{type}：{entry.MashIndex} → {row.MashIndex}");
                        entry.MashIndex = row.MashIndex!.Value;
                        reindexed++;
                        invalidated = true;
                    }
                }
            }
            if (invalidated || metadataChanged)
            {
                manifest.UpdatedAtUtc = DateTime.UtcNow;
                WriteManagedPackage(stage, package, manifest);
                foreach (var path in originalFiles.Keys)
                {
                    var candidate = Path.Combine(stage, Path.GetRelativePath(package, path));
                    if (ComputeSha256(candidate) != originalFiles[path]) stagedFiles[path] = candidate;
                }
            }
        }

        var maps = journalRoots.Length > 0 || Directory.Exists(package)
            ? await PlanMapsAsync(finalContent, profile, inRaid, allBridgeBindings, affectedBridgeTables,
                originalFiles, reasons, token).ConfigureAwait(false)
            : [];
        if (maps.Count == 0 && stagedFiles.Count == 0)
        {
            _maintenanceCheckedKey = key;
            return EditorBattleMaintenanceResult.Unchanged;
        }
        if (_gameRunningProbe()) return new(false, true, removed, reindexed, 0, null, reasons) { RetryWhenGameExits = true };
        for (var i = 0; i < maps.Count; i++)
        {
            var snapshot = maps[i].Snapshot;
            // Inspection must not advertise a write which the saved raid state
            // forbids. Otherwise every quiet poll locks the UI and fails again.
            // Reuse the write guard's state rules; malformed saves still fail.
            Directory.CreateDirectory(Workspace());
            var raidCopy = Path.Combine(Workspace(), $"raid-state-{i}.source");
            var decodedRaid = Path.Combine(Workspace(), $"raid-state-{i}.json");
            File.Copy(snapshot.RaidSavePath, raidCopy);
            if (ComputeSha256(raidCopy) != snapshot.RaidSha256)
                throw new IOException(EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_022"));
            await _codec.DecodeAsync(raidCopy, decodedRaid, token).ConfigureAwait(false);
            var raid = JsonSupport.ReadObject(decodedRaid);
            try { BattleMapSaveEditor.ValidateStationaryRaidState(raid); }
            catch (InvalidOperationException blocked)
            {
                // A save/content change will revisit maintenance. Exiting the
                // game alone cannot clear a persisted battle/camp/loot state.
                return new(false, true, removed, reindexed, 0, null, reasons)
                {
                    DeferredReason = EditorText.Format("ManagedBattleEncounterBridgeService_Maintenance_028", blocked.Message)
                };
            }
        }
        if (inspectOnly)
        {
            foreach (var target in stagedFiles.Keys) GuardedSaveReplacement.ValidateReplaceAccess(target);
            foreach (var map in maps) GuardedSaveReplacement.ValidateReplaceAccess(map.Snapshot.MapSavePath);
            return new(false, false, removed, reindexed, 0, null, reasons) { RequiresWrite = true };
        }
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Workspace());
        using var gameLock = new FileStream(Path.Combine(profile.ProfileDirectory, "persist.game.json"),
            FileMode.Open, FileAccess.Read, FileShare.Read);
        if (ComputeSha256(Path.Combine(profile.ProfileDirectory, "persist.game.json")) != content.SourceGameSha256)
            throw new IOException(EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_020"));
        var mapGuards = new List<BattleMapWriteGuard>();
        var targets = maps.Select(map => map.Snapshot.MapSavePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var replacements = new List<GuardedSaveReplacement>();
        var unchangedPackageLocks = new List<FileStream>();
        string? backup = null;
        var cleared = maps.Sum(map => map.Changes.Count(change => change.NewIndex is null));
        var updated = maps.Sum(map => map.Changes.Count) - cleared;
        try
        {
            foreach (var map in maps)
                stagedFiles[map.Snapshot.MapSavePath] = await StageMapAsync(profile, map,
                    Path.Combine(Workspace(), $"map-{mapGuards.Count}"), mapGuards, token).ConfigureAwait(false);
            if (!ProfileCatalogSnapshotReader.HashesEqual(hashes, ProfileCatalogSnapshotReader.CaptureHashes(profile)) ||
                BattleEncounterCatalog.CaptureContentFingerprint(content.Sources) != fingerprint)
                throw new IOException(EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_022"));
            token.ThrowIfCancellationRequested();
            EnsureGameIsNotRunning();
            ValidateMaintenanceSources(content, token);
            SaveEditService.RequireNoUnfinishedTransaction(_locations, profile);
            var readOnlyFiles = originalFiles.Where(pair => !stagedFiles.ContainsKey(pair.Key)).ToArray();
            backup = CreateProfileBackup(profile, Path.GetFileName(Workspace()), content.SourceGameSha256, EditorBattleHistory.CleanupOperation);
            ProfileSaveFiles.RequireBackedUp(profile, backup,
                maps.Select(map => (map.Snapshot.MapSavePath, map.Snapshot.MapSha256)).ToArray());
            if (Directory.Exists(package)) CopyDirectory(package, Path.Combine(backup, "bridge-package"));
            File.WriteAllText(Path.Combine(backup, "backup-manifest.json"), JsonSerializer.Serialize(new
            {
                version = 3, operation = EditorBattleHistory.CleanupOperation,
                profile.ProfileId, profile.SteamUserId, profile.ProfileDirectory, profile.RaidSaveRelativeDirectory,
                Maps = maps.Select(map => new
                {
                    RaidSaveRelativeDirectory = map.RelativeDirectory, map.Snapshot.RaidIdentity,
                    map.Snapshot.RaidSha256, Placements = map.Survivors
                }).ToArray(),
                GameSha256 = hashes["persist.game.json"], RaidSha256 = hashes["persist.raid.json"],
                RemovedCombinations = removed, ReindexedCombinations = reindexed, ReindexedBattles = updated, ClearedBattles = cleared,
                Reasons = reasons, CreatedAtUtc = DateTime.UtcNow,
                ReadOnlyFiles = readOnlyFiles.Select(pair => new { TargetPath = pair.Key, Sha256 = pair.Value }).ToArray(),
                Files = stagedFiles.Select(pair => new { TargetPath = pair.Key, OriginalSha256 = originalFiles[pair.Key],
                    FinalSha256 = ComputeSha256(pair.Value) }).ToArray()
            }, JsonSupport.SerializerOptions), Utf8NoBom);
            // A pending marker is written only after the backup and plan are complete.
            File.WriteAllText(Path.Combine(backup, "maintenance-pending.json"), "{}", Utf8NoBom);
            foreach (var pair in readOnlyFiles)
            {
                var stream = new FileStream(pair.Key, FileMode.Open, FileAccess.Read, FileShare.Read);
                unchangedPackageLocks.Add(stream);
                if (ComputeSha256(pair.Key) != pair.Value) throw new IOException(EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_023"));
            }
            foreach (var guard in mapGuards) guard.ReleaseMapLock();
            // Replace all maps before package files. Rollback restores the package first.
            foreach (var pair in stagedFiles.OrderBy(pair => targets.Contains(pair.Key) ? 0 : 1))
            {
                var replacement = new GuardedSaveReplacement(pair.Key, pair.Value, originalFiles[pair.Key], ComputeSha256(pair.Value),
                    BeforeMaintenanceReplace, AfterMaintenanceReplace, EnsureGameIsNotRunning);
                replacements.Add(replacement);
                replacement.Replace();
            }
            if (BattleEncounterCatalog.CaptureContentFingerprint(externalSources) != externalFingerprint)
                throw new IOException(EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_024"));
            foreach (var replacement in replacements) replacement.Verify();
            EnsureGameIsNotRunning();
            var target = maps.FirstOrDefault()?.Snapshot.MapSavePath ?? Path.Combine(profile.ProfileDirectory, "persist.game.json");
            var result = new SaveCommitResult(profile.ProfileDirectory, target, backup,
                originalFiles.GetValueOrDefault(target) ?? content.SourceGameSha256, ComputeSha256(target), DateTime.UtcNow);
            SaveCommitMarker.Publish(Path.Combine(backup, "commit-result.json"), result);
            foreach (var replacement in replacements) replacement.Complete();
            _maintenanceCheckedKey = null;
            return new(true, false, removed, reindexed, cleared, backup, reasons) { ReindexedBattles = updated };
        }
        catch (Exception error)
        {
            var failures = new List<Exception>();
            foreach (var replacement in replacements.AsEnumerable().Reverse().Where(replacement => replacement.HasReplaced))
            {
                try
                {
                    var recovery = replacement.Recover();
                    if (recovery != SaveFileRecovery.RestoredOriginal)
                        failures.Add(new IOException($"{replacement.TargetPath}：{GuardedSaveReplacement.DescribeRecovery(recovery)}"));
                }
                catch (Exception recoveryError) { failures.Add(recoveryError); }
            }
            if (failures.Count > 0)
                throw new AggregateException(EditorText.Format("ManagedBattleEncounterBridgeService_Maintenance_025", backup), new[] { error }.Concat(failures));
            if (backup is not null) File.WriteAllText(Path.Combine(backup, "maintenance-recovered.json"), "{}", Utf8NoBom);
            throw new InvalidOperationException(EditorText.Format("ManagedBattleEncounterBridgeService_Maintenance_027", backup ?? EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_026"), error.Message), error);
        }
        finally
        {
            foreach (var replacement in replacements) replacement.Dispose();
            foreach (var stream in unchangedPackageLocks) stream.Dispose();
            foreach (var guard in mapGuards) guard.Dispose();
        }
    }
}
