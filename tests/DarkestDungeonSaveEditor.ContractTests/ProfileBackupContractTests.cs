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

        foreach (var oldRoot in new[] { ProfileBackupPaths.Root(locations, original),
                     Path.Combine(locations.BackupDirectory, "262060", "unknown") })
        {
            var old = Path.Combine(oldRoot, "old-transaction");
            Directory.CreateDirectory(old);
            var state = Path.Combine(old, "transaction-state.json");
            File.WriteAllText(state, """{"status":"restore_failed"}""");
            File.WriteAllText(Path.Combine(old, "maintenance-pending.json"), "{}");
            var manifest = Path.Combine(old, "backup-manifest.json");
            File.WriteAllText(manifest, JsonSerializer.Serialize(new
            {
                version = 2, operation = EditorBattleHistory.CleanupOperation,
                original.ProfileDirectory, original.ProfileId, original.SteamUserId
            }));
            var before = ComputeSha256(manifest);
            SaveEditService.RequireNoUnfinishedTransaction(locations, original);
            using (File.Open(state, FileMode.Open, FileAccess.Read, FileShare.None))
            using (File.Open(manifest, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                SaveEditService.RequireNoUnfinishedTransaction(locations, original);
                Assert(!ManagedBattleEncounterBridgeService.PendingMaintenance(locations, original).Any(),
                    "Old backups must be ignored even when unreadable or interrupted.");
            }
            Assert(ComputeSha256(manifest) == before, "Old backups must not be migrated or modified.");
        }

        var backup = Path.Combine(ProfileBackupPaths.Root(locations, original), "interrupted");
        var pending = PendingSavePath(locations, original, backup);
        SaveCommitMarker.WriteAtomic(pending, new { original.ProfileDirectory, SessionId = "sample",
            operation = "add-stagecoach-hero", status = "restore_failed" });
        var alias = SteamDiscovery.OpenProfile(original.ProfileDirectory + "\\");
        Assert(CaptureSaveFailure(() => SaveEditService.RequireNoUnfinishedTransaction(locations, alias)).Message ==
            EditorText.Format("SaveTransaction_Unfinished", "add-stagecoach-hero", "restore_failed", backup, pending),
            "The new pending write must block this profile across path spelling changes.");
        SaveEditService.RequireNoUnfinishedTransaction(locations, copy);
        File.WriteAllText(pending, "{");
        Assert(CaptureSaveFailure(() => SaveEditService.RequireNoUnfinishedTransaction(locations, original)).Message ==
            EditorText.Format("SaveTransaction_Unreadable", pending), "A broken active journal must block editing.");
        File.Delete(pending);

        var journal = Path.Combine(ProfileBackupPaths.Root(locations, original), "maintenance");
        Directory.CreateDirectory(journal);
        File.WriteAllText(Path.Combine(journal, "backup-manifest.json"), JsonSerializer.Serialize(new
        {
            version = 3, operation = EditorBattleHistory.CleanupOperation, SessionId = "sample",
            ProfileDirectory = original.ProfileDirectory + "\\", original.ProfileId, original.SteamUserId
        }));
        var pendingMaintenance = BeginTestMaintenance(locations, original, journal);
        Assert(ManagedBattleEncounterBridgeService.PendingMaintenance(locations, original).Single().Backup == journal &&
            !ManagedBattleEncounterBridgeService.PendingMaintenance(locations, copy).Any(),
            "Pending maintenance belongs only to the recorded profile directory.");
        File.Delete(pendingMaintenance);
        SaveEditService.RequireNoUnfinishedTransaction(locations, original);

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
        Console.WriteLine("PASS: profile IDs, isolated live journals, ignored legacy backups and exact backup targets.");
    }

    private static string PendingSavePath(SaveEditorLocations locations, SaveProfile profile, string backup) =>
        ProfileBackupPaths.RecordPath(ProfileBackupPaths.Pending(locations, profile, false), backup);

    private static string BattleRecordPath(SaveEditorLocations locations, SaveProfile profile, string backup) =>
        ProfileBackupPaths.RecordPath(ProfileBackupPaths.History(locations, profile), backup);

    private static string BeginTestMaintenance(SaveEditorLocations locations, SaveProfile profile, string backup)
    {
        var path = ProfileBackupPaths.RecordPath(ProfileBackupPaths.Pending(locations, profile, true), backup);
        SaveCommitMarker.WriteAtomic(path, new { profile.ProfileDirectory, SessionId = "sample",
            operation = EditorBattleHistory.CleanupOperation });
        return path;
    }

    private static void VerifyHistoryFilter(SaveEditorLocations locations, SaveProfile profile)
    {
        var target = profile.EstateSavePath;
        var hash = ComputeSha256(target).ToLowerInvariant();
        var item = ProfileSaveFiles.CreateBackup(locations, profile, "inventory", "set-quantity-item",
            new { itemId = "gold" }, (target, hash));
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
        Assert(!Read().HasRecords && !File.Exists(item.HistoryPath) && !File.Exists(item.PendingPath),
            "Neither an old placement nor a new inventory edit can supply a battle record.");
        var battle = ProfileSaveFiles.CreateBackup(locations, profile, "map", "DeleteContent",
            new { RaidIdentity = "raid", AreaId = "area", TileId = "tile" }, (target, hash));
        Assert(!Read().HasRecords, "A backup before commit does not establish battle history.");
        SaveCommitMarker.Publish(battle, new SaveCommitResult(profile.ProfileDirectory, profile.MapSavePath,
            battle.Directory, hash, hash, DateTime.UtcNow));
        using (File.Open(manifest, FileMode.Open, FileAccess.Read, FileShare.None))
        using (File.Open(Path.Combine(battle.Directory, "backup-manifest.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        using (File.Open(Path.Combine(battle.Directory, "commit-result.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var history = Read();
            var detached = new EditorBattleHistory(locations with { BackupDirectory = Path.Combine(locations.ApplicationDataDirectory, "missing") },
                profile, default);
            Assert(history.HasRecords && history.Stamp.Contains(battle.HistoryPath) && !history.Stamp.Contains(legacy) &&
                detached.Stamp == history.Stamp && !JsonSupport.ReadObject(battle.HistoryPath).ContainsKey("BackupDirectory"),
                "Only independent published records contribute to battle history.");
        }
        using (File.Open(battle.HistoryPath, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert(CaptureSaveFailure(() => Read()) is IOException,
                "An unreadable current battle record must not be mistaken for an unrelated edit.");
        Console.WriteLine("PASS: battle history is independent of old and current backups.");
    }

    private static void VerifyAtomicJournal(SaveEditorLocations locations, SaveProfile profile)
    {
        var target = profile.EstateSavePath;
        var original = ComputeSha256(target);
        var backup = ProfileSaveFiles.CreateBackup(locations, profile, "session", "set-quantity-item",
            new { itemId = "gold" }, (target, original));
        var state = backup.PendingPath;
        SaveCommitMarker.WriteAtomic(state, new { status = "backup_complete" });
        using (File.OpenRead(state))
        {
            var error = CaptureSaveFailure(() => SaveCommitMarker.WriteAtomic(state, new { status = "committed" }, update: true));
            Assert(error is IOException && JsonSupport.ReadString(JsonSupport.ReadObject(state), "status") == "backup_complete",
                "A failed journal update must leave the last complete state readable.");
        }
        File.Delete(state);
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
        Assert(!File.Exists(Path.Combine(directory, "transaction-state.json")) &&
            !File.Exists(Path.Combine(directory, "maintenance-pending.json")),
            "Active transaction records must not be archived with completed backups.");
        if (writeOrder.Length == 0)
            Assert(SaveCommitMarker.IsSha256(JsonSupport.ReadString(receipt, "OriginalSha256")) &&
                ComputeSha256(JsonSupport.ReadString(receipt, "TargetPath"))
                    .Equals(JsonSupport.ReadString(receipt, "FinalSha256"), StringComparison.OrdinalIgnoreCase),
                $"The primary receipt for {operation} must describe the committed file.");
        else
            Assert(files.Select(node => Path.GetRelativePath(profile, node!["TargetPath"]!.GetValue<string>())).Order()
                .SequenceEqual(writeOrder.Order()), $"The receipt for {operation} must cover all write targets.");
    }
}
