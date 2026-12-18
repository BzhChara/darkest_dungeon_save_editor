using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public sealed partial class ManagedBattleEncounterBridgeService
{
    internal static IEnumerable<(string Backup, JsonObject Manifest)> PendingMaintenance(
        SaveEditorLocations locations, SaveProfile profile)
    {
        foreach (var backup in ProfileBackupPaths.Directories(locations, profile).Order(StringComparer.Ordinal))
        {
            if (!SaveEditService.HasJournalFile(backup, "maintenance-pending.json") ||
                SaveCommitMarker.IsComplete(Path.Combine(backup, "commit-result.json"), profile.ProfileDirectory) ||
                SaveEditService.HasJournalFile(backup, "maintenance-recovered.json")) continue;
            var manifest = JsonSupport.ReadObject(Path.Combine(backup, "backup-manifest.json"));
            if (JsonSupport.ReadString(manifest, "operation") != EditorBattleHistory.CleanupOperation ||
                !ProfileBackupPaths.Matches(manifest, profile)) continue;
            yield return (backup, manifest);
        }
    }

    private static HashSet<string> RecoveryMapTargets(SaveProfile profile, ActiveContentSnapshot content,
        JsonObject manifest, string backup)
    {
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var version = EditorBattleHistory.MaintenanceVersion(manifest, backup);
        InvalidDataException Invalid() => new(EditorText.Format("ManagedBattleEncounterBridgeService_MaintenanceRecovery_006", backup));
        // An empty plan is valid. A missing entry must never be mistaken for a completed recovery.
        if (manifest["Files"] is not JsonArray files || files.Any(node => node is not JsonObject)) throw Invalid();
        if (version == 2)
        {
            targets.Add(profile.MapSavePath);
            return targets;
        }

        // Only the selected active map and discovered, non-backup persistent pairs
        // are eligible. Every changed map needs its own locked raid dependency.
        var eligible = ProfileSaveFiles.PersistentMaps(profile.ProfileDirectory).ToList();
        if (ProfileGameState.Read(content).InRaid &&
            profile.RaidSaveRelativeDirectory.Length == 0) eligible.Add(profile.RaidLocation);
        if (manifest["Maps"] is not JsonArray maps || manifest["ReadOnlyFiles"] is not JsonArray dependencies) throw Invalid();
        foreach (var node in maps)
        {
            if (node is not JsonObject entry || entry["Placements"] is not JsonArray ||
                JsonSupport.ReadString(entry, "RaidIdentity").Length == 0) throw Invalid();
            var relative = RaidSaveLocation.NormalizeRelative(entry["RaidSaveRelativeDirectory"]?.GetValue<string>() ?? throw Invalid());
            var location = eligible.SingleOrDefault(candidate =>
                candidate.RelativeDirectory.Equals(relative, StringComparison.OrdinalIgnoreCase));
            if (location is null || !targets.Add(location.MapPath) ||
                !dependencies.OfType<JsonObject>().Any(file =>
                    ProfileBackupPaths.SameDirectory(JsonSupport.ReadString(file, "TargetPath"), location.RaidPath) &&
                    JsonSupport.ReadString(file, "Sha256") == JsonSupport.ReadString(entry, "RaidSha256")) ||
                !files.Cast<JsonObject>().Any(file =>
                    ProfileBackupPaths.SameDirectory(JsonSupport.ReadString(file, "TargetPath"), location.MapPath)))
                throw Invalid();
        }
        return targets;
    }

    private async Task<bool> RecoverInterruptedMaintenanceAsync(ActiveContentSnapshot content, string gameDirectory,
        string? localModDirectory, CancellationToken cancellationToken, bool inspectOnly)
    {
        var profile = content.Profile;
        var recovered = false;
        var installRoot = SteamDiscovery.NormalizePath(LocalModDirectory.Resolve(gameDirectory, localModDirectory, required: true)!);
        foreach (var (backup, manifest) in PendingMaintenance(_locations, profile))
        {
            // Preserve the original spelling for encoded package names. A
            // historical backup directory alias cannot select another package.
            var slot = JsonSupport.ReadString(manifest, "ProfileId");
            var user = JsonSupport.ReadString(manifest, "SteamUserId");
            var owner = slot.Equals(profile.ProfileId, StringComparison.OrdinalIgnoreCase) &&
                user.Equals(profile.SteamUserId, StringComparison.OrdinalIgnoreCase)
                ? profile with { ProfileId = slot, SteamUserId = user } : profile;
            var package = Path.Combine(installRoot, GetPackageDirectoryName(owner));
            ValidateManagedPackagePath(installRoot, package);
            EnsureGameIsNotRunning();
            profile = (await RaidSaveLocation.ReadAsync(profile.ProfileDirectory, _codec, cancellationToken).ConfigureAwait(false)).Bind(profile);
            var sharing = inspectOnly ? FileShare.ReadWrite | FileShare.Delete : FileShare.Read;
            using var gameLock = new FileStream(Path.Combine(profile.ProfileDirectory, "persist.game.json"),
                FileMode.Open, FileAccess.Read, sharing);
            var raidPath = profile.RaidSavePath;
            using var raidLock = File.Exists(raidPath) ? new FileStream(raidPath, FileMode.Open, FileAccess.Read, sharing) : null;
            var gameHash = ComputeSha256(gameLock.Name);
            if (gameHash != content.SourceGameSha256)
                throw new IOException(EditorText.Get("ManagedBattleEncounterBridgeService_Maintenance_006"));
            if (gameHash != JsonSupport.ReadString(manifest, "GameSha256") ||
                (File.Exists(raidPath) ? ComputeSha256(raidPath) : null) != manifest["RaidSha256"]?.GetValue<string>())
                throw new IOException(EditorText.Format("ManagedBattleEncounterBridgeService_MaintenanceRecovery_001", backup));
            var plan = new List<(string Target, string Original, string OriginalHash, string FinalHash)>();
            var maps = RecoveryMapTargets(profile, content, manifest, backup);
            var writtenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in manifest["Files"]!.AsArray().Cast<JsonObject>())
            {
                var target = SteamDiscovery.NormalizePath(JsonSupport.ReadString(file, "TargetPath"));
                var isMap = maps.Contains(target);
                if (!writtenTargets.Add(target) || (!isMap && !IsWithinDirectory(target, package)))
                    throw new InvalidDataException(EditorText.Format("ManagedBattleEncounterBridgeService_MaintenanceRecovery_002", target));
                if (!isMap) _ = RaidSaveLocation.ResolvePath(package, Path.GetRelativePath(package, target));
                var original = isMap ? RaidSaveLocation.ResolvePath(backup, Path.GetRelativePath(profile.ProfileDirectory, target)) :
                    Path.Combine(backup, "bridge-package", Path.GetRelativePath(package, target));
                var before = JsonSupport.ReadString(file, "OriginalSha256");
                var after = JsonSupport.ReadString(file, "FinalSha256");
                // A target that still has its original bytes must also have a complete plan.
                if (!SaveCommitMarker.IsSha256(before) || !SaveCommitMarker.IsSha256(after))
                    throw new InvalidDataException(EditorText.Format("ManagedBattleEncounterBridgeService_MaintenanceRecovery_006", backup));
                if (!File.Exists(original) || ComputeSha256(original) != before || !File.Exists(target))
                    throw new IOException(EditorText.Format("ManagedBattleEncounterBridgeService_MaintenanceRecovery_003", backup));
                var current = ComputeSha256(target);
                if (current != before && current != after)
                    throw new IOException(EditorText.Format("ManagedBattleEncounterBridgeService_MaintenanceRecovery_004", backup));
                if (current == after && before != after) plan.Add((target, original, before, after));
            }
            var replacements = new List<GuardedSaveReplacement>();
            var dependencyLocks = new List<FileStream>();
            try
            {
                // Process-exit recovery has lost the original transaction's read locks.
                // Revalidate and lock every unchanged package/retained-raid dependency
                // before restoring any old map references.
                if (manifest["ReadOnlyFiles"] is not JsonArray dependencies)
                    throw new InvalidDataException(EditorText.Format("ManagedBattleEncounterBridgeService_MaintenanceRecovery_005", backup));
                var retainedPaths = ProfileSaveFiles.Enumerate(profile.ProfileDirectory).Where(path =>
                    Path.GetFileName(path).Equals("persist.map.json", StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFileName(path).Equals("persist.raid.json", StringComparison.OrdinalIgnoreCase))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var node in dependencies)
                {
                    if (node is not JsonObject dependency)
                        throw new InvalidDataException(EditorText.Format("ManagedBattleEncounterBridgeService_MaintenanceRecovery_006", backup));
                    var target = SteamDiscovery.NormalizePath(JsonSupport.ReadString(dependency, "TargetPath"));
                    if (writtenTargets.Contains(target) || (!IsWithinDirectory(target, package) && !retainedPaths.Contains(target)))
                        throw new InvalidDataException(EditorText.Format("ManagedBattleEncounterBridgeService_MaintenanceRecovery_007", target));
                    if (IsWithinDirectory(target, package))
                        _ = RaidSaveLocation.ResolvePath(package, Path.GetRelativePath(package, target));
                    var stream = new FileStream(target, FileMode.Open, FileAccess.Read, sharing);
                    dependencyLocks.Add(stream);
                    if (ComputeSha256(target) != JsonSupport.ReadString(dependency, "Sha256"))
                        throw new IOException(EditorText.Format("ManagedBattleEncounterBridgeService_MaintenanceRecovery_008", backup));
                }
                // Restore the old package before restoring its map references.
                if (inspectOnly)
                {
                    foreach (var entry in plan) GuardedSaveReplacement.ValidateReplaceAccess(entry.Target);
                    return true;
                }
                foreach (var entry in plan.OrderBy(entry => entry.Target.EndsWith("persist.map.json", StringComparison.OrdinalIgnoreCase) ? 1 : 0))
                {
                    var replacement = new GuardedSaveReplacement(entry.Target, entry.Original, entry.FinalHash, entry.OriginalHash,
                        requireGameStopped: EnsureGameIsNotRunning);
                    replacements.Add(replacement);
                    replacement.Replace();
                }
                foreach (var replacement in replacements) replacement.Verify();
                SaveCommitMarker.WriteAtomic(Path.Combine(backup, "maintenance-recovered.json"), new { });
                foreach (var replacement in replacements) replacement.Complete();
                _maintenanceCheckedKey = null;
                recovered = true;
            }
            finally
            {
                // An interrupted recovery remains pending and can resume: each
                // target is still checked against the exact before/after bytes.
                foreach (var replacement in replacements) replacement.Dispose();
                foreach (var stream in dependencyLocks) stream.Dispose();
            }
        }
        return recovered;
    }
}
