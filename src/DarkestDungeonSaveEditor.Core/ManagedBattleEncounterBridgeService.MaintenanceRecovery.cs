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
            foreach (var file in manifest["Files"]!.AsArray().OfType<JsonObject>())
            {
                var target = SteamDiscovery.NormalizePath(JsonSupport.ReadString(file, "TargetPath"));
                var mapPath = profile.MapSavePath;
                var isMap = target.Equals(mapPath, StringComparison.OrdinalIgnoreCase);
                if (!isMap && !IsWithinDirectory(target, package))
                    throw new InvalidDataException(EditorText.Format("ManagedBattleEncounterBridgeService_MaintenanceRecovery_002", target));
                if (!isMap) _ = RaidSaveLocation.ResolvePath(package, Path.GetRelativePath(package, target));
                var original = isMap ? RaidSaveLocation.ResolvePath(backup, Path.GetRelativePath(profile.ProfileDirectory, mapPath)) :
                    Path.Combine(backup, "bridge-package", Path.GetRelativePath(package, target));
                var before = JsonSupport.ReadString(file, "OriginalSha256");
                var after = JsonSupport.ReadString(file, "FinalSha256");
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
                if (JsonSupport.ReadInt(manifest, "version") >= 2 && manifest["ReadOnlyFiles"] is not JsonArray)
                    throw new InvalidDataException(EditorText.Format("ManagedBattleEncounterBridgeService_MaintenanceRecovery_005", backup));
                if (manifest["ReadOnlyFiles"] is JsonArray dependencies)
                {
                    var writtenTargets = manifest["Files"]!.AsArray().OfType<JsonObject>()
                        .Select(file => SteamDiscovery.NormalizePath(JsonSupport.ReadString(file, "TargetPath")))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var retainedPaths = ProfileSaveFiles.Enumerate(profile.ProfileDirectory).Where(path =>
                        Path.GetFileName(path) is "persist.map.json" or "persist.raid.json")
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
                File.WriteAllText(Path.Combine(backup, "maintenance-recovered.json"), "{}", Utf8NoBom);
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
