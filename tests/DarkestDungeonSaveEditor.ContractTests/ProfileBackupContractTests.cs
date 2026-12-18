using System.Text.Json;

internal static partial class ContractSuite
{
    private static void RunProfileBackupContracts(string root)
    {
        var locations = new SaveEditorLocations(root, Path.Combine(root, "work"), Path.Combine(root, "backups"));
        SaveProfile MakeProfile(string folder, bool steam)
        {
            var path = steam ? Path.Combine(root, folder, "userdata", "12345", "262060", "remote", "profile_7") :
                Path.Combine(root, folder, "extracted", "saves", "profile_7");
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "persist.estate.json"), "{}");
            return SteamDiscovery.OpenProfile(path);
        }

        var original = MakeProfile("steam", true);
        var copy = MakeProfile("copy", true);
        var local = MakeProfile("standalone", false);
        var other = MakeProfile(Path.Combine("copy", "standalone"), false);
        Assert(original is { SteamUserId: "12345", ProfileId: "profile_7" } &&
            original == SteamDiscovery.OpenProfile(original.ProfileDirectory + "\\") &&
            original == SteamDiscovery.OpenProfile(original.ProfileDirectory + "/./") &&
            original == SteamDiscovery.OpenProfile(@"\\?\" + original.ProfileDirectory + "\\") &&
            local == SteamDiscovery.OpenProfile(local.ProfileDirectory + "/") &&
            local.SteamUserId == "standalone" && local.SteamUserId == other.SteamUserId &&
            ProfileBackupPaths.Root(locations, local) == Path.Combine(locations.BackupDirectory, "standalone", "profile_7") &&
            ManagedBattleEncounterBridgeService.GetProjectTitle(local) == ManagedBattleEncounterBridgeService.GetProjectTitle(other),
            "Trailing separators must not change the account or slot. Matching slots and third parents share a Bridge title.");

        void Pending(SaveProfile profile, SaveProfile unrelated, string user, string slot, string directory)
        {
            var backup = Path.Combine(locations.BackupDirectory, user, slot.Length == 0 ? "unknown" : slot, "interrupted");
            Directory.CreateDirectory(backup);
            var state = Path.Combine(backup, "transaction-state.json");
            var manifest = Path.Combine(backup, "backup-manifest.json");
            File.WriteAllText(state, """{"status":"restore_failed"}""");
            File.WriteAllText(manifest, JsonSerializer.Serialize(new
            {
                ProfileDirectory = directory, ProfileId = slot, SteamUserId = user
            }));
            var before = ComputeSha256(manifest);
            var alias = SteamDiscovery.OpenProfile(profile.ProfileDirectory + "\\");
            var error = CaptureSaveFailure(() => SaveEditService.RequireNoUnfinishedTransaction(locations, alias));
            Assert(error.Message == EditorText.Format("SaveTransaction_Unfinished", "add-stagecoach-hero", "restore_failed", backup),
                "An original or misfiled interrupted journal must still block the selected profile.");
            SaveEditService.RequireNoUnfinishedTransaction(locations, unrelated);
            File.WriteAllText(state, "{");
            Assert(CaptureSaveFailure(() => SaveEditService.RequireNoUnfinishedTransaction(locations, alias)).Message ==
                EditorText.Format("SaveTransaction_Unreadable", state), "A damaged journal must still protect its owner.");
            SaveEditService.RequireNoUnfinishedTransaction(locations, unrelated);
            Assert(ComputeSha256(manifest) == before, "Looking up history must leave legacy backups intact.");
            File.WriteAllText(state, """{"status":"restored"}""");
            SaveEditService.RequireNoUnfinishedTransaction(locations, alias);
        }
        Pending(original, copy, "12345", "profile_7", original.ProfileDirectory);
        Pending(original, copy, "262060", "", original.ProfileDirectory + "\\");
        Pending(local, other, "standalone", "profile_7", local.ProfileDirectory);
        Pending(local, other, "extracted", "", local.ProfileDirectory + "/");

        // Exercise historical shallow paths without creating anything outside the fixture.
        foreach (var (directory, user) in new[] { (@"E:\manual\saves\profile_7", @"E:\"), (@"E:\saves\profile_7", "") })
        {
            var shallow = local with { ProfileDirectory = directory, SteamUserId = "unknown" };
            var oldRecord = new JsonObject { ["ProfileDirectory"] = directory, ["ProfileId"] = shallow.ProfileId, ["SteamUserId"] = user };
            Assert(ProfileBackupPaths.Matches(oldRecord, shallow) &&
                ProfileBackupPaths.Roots(locations, shallow).Contains(Path.Combine(locations.BackupDirectory,
                    user.Length == 0 ? "unknown" : "E__", shallow.ProfileId)),
                "A drive root or empty account from a shallow manual path must remain discoverable in history.");
        }

        var shiftedRoot = Path.Combine(locations.BackupDirectory, "262060", "unknown");
        var shiftedJournal = Path.Combine(shiftedRoot, "maintenance");
        Directory.CreateDirectory(shiftedJournal);
        File.WriteAllText(Path.Combine(shiftedJournal, "maintenance-pending.json"), "{}");
        var emptySlot = new JsonObject
        {
            ["operation"] = EditorBattleHistory.CleanupOperation,
            ["ProfileDirectory"] = original.ProfileDirectory + "\\", ["ProfileId"] = "", ["SteamUserId"] = "262060"
        };
        File.WriteAllText(Path.Combine(shiftedJournal, "backup-manifest.json"), emptySlot.ToJsonString());
        Assert(!ProfileBackupPaths.Roots(locations, original).Contains(shiftedRoot, StringComparer.OrdinalIgnoreCase) &&
            !ProfileBackupPaths.Matches(emptySlot, original) &&
            !ManagedBattleEncounterBridgeService.PendingMaintenance(locations, original).Any(),
            "Empty-slot backups must not supply battle history or maintenance recovery.");

        var journal = Path.Combine(ProfileBackupPaths.Root(locations, original), "maintenance");
        Directory.CreateDirectory(journal);
        File.WriteAllText(Path.Combine(journal, "maintenance-pending.json"), "{}");
        File.WriteAllText(Path.Combine(journal, "backup-manifest.json"), JsonSerializer.Serialize(new
        {
            version = 2, operation = EditorBattleHistory.CleanupOperation,
            ProfileDirectory = original.ProfileDirectory + "\\", original.ProfileId, original.SteamUserId
        }));
        Assert(ManagedBattleEncounterBridgeService.PendingMaintenance(locations, original).Single().Backup == journal &&
            !ManagedBattleEncounterBridgeService.PendingMaintenance(locations, copy).Any(),
            "Pending maintenance belongs only to the recorded profile directory.");
        var marker = Path.Combine(journal, "commit-result.json");
        SaveCommitMarker.Publish(marker, new SaveCommitResult(@"\\?\" + original.ProfileDirectory + "\\",
            @"\\?\" + original.MapSavePath, @"\\?\" + journal, new string('0', 64), new string('1', 64), DateTime.UtcNow));
        Assert(SaveCommitMarker.IsComplete(marker, original.ProfileDirectory) &&
            !ManagedBattleEncounterBridgeService.PendingMaintenance(locations, original).Any(),
            "A valid commit written with extended paths and a trailing separator must not be recovered again.");

        var backupRoot = Path.Combine(root, "manifest-check");
        var nested = Path.Combine("custom", "part1", "persist.raid.json");
        var target = Path.Combine(original.ProfileDirectory, nested);
        var savedCopy = ProfileSaveFiles.BackupPath(original.ProfileDirectory, backupRoot, target);
        File.WriteAllText(savedCopy, "raid");
        var hash = ComputeSha256(savedCopy);
        void WriteEntry(string fileName, string sha256) =>
            File.WriteAllText(Path.Combine(backupRoot, "backup-manifest.json"),
                JsonSerializer.Serialize(new { original.ProfileDirectory, files = new[] { new { fileName, sha256 } } }));
        void Check() => ProfileSaveFiles.RequireBackedUp(original, backupRoot, (target, hash));
        WriteEntry("persist.raid.json", hash);
        Assert(CaptureSaveFailure(Check) is InvalidOperationException, "Root residue cannot satisfy a nested target.");
        WriteEntry(nested, new string('0', 64));
        Assert(CaptureSaveFailure(Check) is InvalidOperationException, "The recorded original hash must match.");
        WriteEntry(nested, hash);
        Check();
        File.Delete(savedCopy);
        Assert(CaptureSaveFailure(Check) is InvalidOperationException, "A manifest cannot replace a missing backup file.");
        Console.WriteLine("PASS: original profile IDs, directory-matched historical journals and exact backup targets.");
    }
}
