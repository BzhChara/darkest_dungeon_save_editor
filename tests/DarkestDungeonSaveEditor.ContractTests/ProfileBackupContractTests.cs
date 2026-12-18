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
        SaveCommitMarker.WriteAtomic(marker, new SaveCommitResult(@"\\?\" + original.ProfileDirectory + "\\",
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
        File.WriteAllText(savedCopy, "tampered");
        Assert(CaptureSaveFailure(Check) is InvalidOperationException, "A matching manifest does not excuse damaged backup bytes.");
        File.Delete(savedCopy);
        Assert(CaptureSaveFailure(Check) is InvalidOperationException, "A manifest cannot replace a missing backup file.");
        VerifyHistoryFilter(locations with { BackupDirectory = Path.Combine(root, "history-filter") }, original);
        VerifyAtomicJournal(locations, original);
        Console.WriteLine("PASS: original profile IDs, directory-matched historical journals and exact backup targets.");
    }

    private static void VerifyHistoryFilter(SaveEditorLocations locations, SaveProfile profile)
    {
        var target = profile.EstateSavePath;
        var hash = ComputeSha256(target).ToLowerInvariant();
        var item = ProfileSaveFiles.CreateBackup(locations, profile, "inventory", "set-quantity-item",
            new { itemId = "gold" }, (target, hash));
        var state = Path.Combine(item.Directory, "transaction-state.json");
        SaveCommitMarker.WriteAtomic(state, new { operation = item.Operation, status = "backup_complete" });
        Assert(CaptureSaveFailure(() => SaveEditService.RequireNoUnfinishedTransaction(locations, profile))
            .Message.Contains(item.Directory), "Unrelated backup names must never bypass transaction checks.");
        SaveCommitMarker.WriteAtomic(state, new { status = "committed" }, update: true);
        SaveCommitMarker.Publish(item, new SaveCommitResult(profile.ProfileDirectory, target,
            item.Directory, hash, hash, DateTime.UtcNow));
        var legacy = Path.Combine(ProfileBackupPaths.Root(locations, profile), "20231111_121314_000_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(legacy);
        var manifest = Path.Combine(legacy, "backup-manifest.json");
        SaveCommitMarker.WriteAtomic(manifest, new
        {
            profile.ProfileDirectory, profile.ProfileId, profile.SteamUserId, operation = "PlaceBattle"
        });
        SaveCommitMarker.WriteAtomic(Path.Combine(legacy, "commit-result.json"), new SaveCommitResult(
            profile.ProfileDirectory, profile.MapSavePath, legacy, hash, hash, DateTime.UtcNow));

        EditorBattleHistory Read() => new(locations, profile, default);
        using (File.Open(Path.Combine(item.Directory, "backup-manifest.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var history = Read();
            Assert(history.HasRecords && history.Stamp.Contains(legacy) && !history.Stamp.Contains(item.Directory),
                "Battle history must read unmarked releases without opening unrelated new manifests.");
        }
        using (File.Open(manifest, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert(CaptureSaveFailure(() => Read()) is IOException,
                "An unreadable unmarked manifest cannot be treated as an unrelated edit.");
        Console.WriteLine("PASS: new unrelated backups bypass only battle history, unmarked journals still checked.");
    }

    private static void VerifyAtomicJournal(SaveEditorLocations locations, SaveProfile profile)
    {
        var target = profile.EstateSavePath;
        var original = ComputeSha256(target);
        var backup = ProfileSaveFiles.CreateBackup(locations, profile, "session", "set-quantity-item",
            new { itemId = "gold" }, (target, original));
        var state = Path.Combine(backup.Directory, "transaction-state.json");
        SaveCommitMarker.WriteAtomic(state, new { status = "backup_complete" });
        using (File.OpenRead(state))
        {
            var error = CaptureSaveFailure(() => SaveCommitMarker.WriteAtomic(state, new { status = "committed" }, update: true));
            Assert(error is IOException && JsonSupport.ReadString(JsonSupport.ReadObject(state), "status") == "backup_complete",
                "A failed journal update must leave the last complete state readable.");
        }
        SaveCommitMarker.WriteAtomic(state, new { status = "restored" }, update: true);
        var path = Path.Combine(backup.Directory, "commit-result.json");
        var encoded = Path.Combine(backup.Directory, "test.encoded");
        File.WriteAllText(encoded, "proposed");
        Directory.CreateDirectory(path);
        using (var replacement = new GuardedSaveReplacement(target, encoded, original, ComputeSha256(encoded),
                   requireGameStopped: () => { }))
        {
            var failure = CaptureSaveFailure(() => SaveEditService.CommitSingle(backup, replacement, () => { }));
            Assert(failure is InvalidOperationException && replacement.HasReplaced &&
                failure.Message.Contains(backup.Operation, StringComparison.Ordinal) &&
                failure.Message.Contains(target, StringComparison.Ordinal),
                "A publication failure after replacement must identify both the operation and the file.");
        }
        Assert(ComputeSha256(target) == original &&
            !File.Exists(path) && !Directory.EnumerateFiles(backup.Directory, "*.tmp").Any(),
            "Failure to publish a single-file receipt must restore the original and discard temporary records.");

        var trinket = ProfileSaveFiles.CreateBackup(locations, profile, "trinket-session", "add-trinket",
            new { Id = "test" }, (target, original));
        using var blocked = new GuardedSaveReplacement(target, encoded, original, ComputeSha256(encoded),
            requireGameStopped: () => { }) { BeforeRecoveryLock = _ => throw new IOException("Recovery blocked") };
        var errorDuringRecovery = CaptureSaveFailure(() => SaveEditService.CommitSingle(trinket, blocked,
            () => throw new IOException("Validation failed")));
        Assert(errorDuringRecovery is AggregateException &&
            new[] { trinket.Operation, target, trinket.Directory, blocked.DisplacedPath }.All(value =>
                errorDuringRecovery.Message.Contains(value, StringComparison.Ordinal)) &&
            !File.Exists(Path.Combine(trinket.Directory, "commit-result.json")) && ComputeSha256(blocked.DisplacedPath) == original,
            "Incomplete recovery of the same estate file must identify the trinket edit and both recovery paths.");
    }

    private static void VerifySaveJournal(string directory, string operation, params string[] writeOrder)
    {
        var manifest = JsonSupport.ReadObject(Path.Combine(directory, "backup-manifest.json"));
        var receipt = JsonSupport.ReadObject(Path.Combine(directory, "commit-result.json"));
        var session = JsonSupport.ReadString(manifest, "SessionId");
        var profile = JsonSupport.ReadString(manifest, "ProfileDirectory");
        Assert(session.Length > 0 && JsonSupport.ReadString(receipt, "SessionId") == session &&
            JsonSupport.ReadString(manifest, "operation") == operation && JsonSupport.ReadString(receipt, "operation") == operation &&
            JsonSupport.ReadString(receipt, "ProfileDirectory") == profile &&
            JsonSupport.ReadString(receipt, "BackupDirectory") == directory &&
            receipt["CommittedAtUtc"]!.GetValue<DateTime>() != default &&
            !Directory.EnumerateFiles(directory, "*.tmp").Any(), $"Incomplete receipt for {operation}.");

        var entries = manifest[operation == EditorBattleHistory.CleanupOperation ? "profileFiles" : "files"]!.AsArray();
        Assert(entries.Count > 0 && entries.Count == ProfileSaveFiles.Enumerate(profile).Count(),
            $"The backup for {operation} must include the whole profile.");
        foreach (var entry in entries.OfType<JsonObject>())
        {
            var copy = Path.Combine(directory, JsonSupport.ReadString(entry, "fileName"));
            Assert(ComputeSha256(copy).Equals(JsonSupport.ReadString(entry, "sha256"), StringComparison.OrdinalIgnoreCase) &&
                new FileInfo(copy).Length == entry["length"]!.GetValue<long>() &&
                File.GetLastWriteTimeUtc(copy) == entry["lastWriteTimeUtc"]!.GetValue<DateTime>(),
                $"Invalid backup metadata for {copy}.");
        }
        var files = receipt["Files"]!.AsArray();
        Assert(files.Count > 0 && files.All(file => ComputeSha256(file!["TargetPath"]!.GetValue<string>())
            .Equals(file["FinalSha256"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase)),
            $"All committed hashes must match the targets of {operation}.");
        var statePath = Path.Combine(directory, "transaction-state.json");
        if (writeOrder.Length == 0)
        {
            Assert(!File.Exists(statePath) && SaveCommitMarker.IsComplete(Path.Combine(directory, "commit-result.json"), profile),
                $"The single-target marker for {operation} must remain readable.");
            return;
        }
        var state = JsonSupport.ReadObject(statePath);
        Assert(JsonSupport.ReadString(state, "operation") == operation && JsonSupport.ReadString(state, "SessionId") == session &&
            JsonSupport.ReadString(state, "status") == "committed" && state["updatedAtUtc"]!.GetValue<DateTime>() != default &&
            state["replacedFiles"]!.AsArray().Select(node => node!.GetValue<string>()).SequenceEqual(writeOrder),
            $"The transaction journal for {operation} must identify the real relative targets in write order.");
    }
}
