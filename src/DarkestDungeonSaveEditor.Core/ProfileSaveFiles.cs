using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

internal sealed record SaveBackup(string Directory, SaveEditorLocations Locations, SaveProfile Profile,
    string Operation, string SessionId)
{
    internal string ProfileDirectory => Profile.ProfileDirectory;
    internal string PendingPath => ProfileBackupPaths.RecordPath(
        ProfileBackupPaths.Pending(Locations, Profile, Operation == EditorBattleHistory.CleanupOperation), Directory);
    internal string HistoryPath => ProfileBackupPaths.RecordPath(ProfileBackupPaths.History(Locations, Profile), Directory);
    internal JsonObject? BattleData { get; init; }

    internal void ClearPendingAfterRollback(Exception failure)
    {
        try { File.Delete(PendingPath); }
        catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(EditorText.Format("SaveTransaction_RestoredPending",
                Operation, Directory, PendingPath), new AggregateException(failure, cleanup));
        }
    }

    internal JsonObject Record(object details, int version = 1)
    {
        var record = JsonSerializer.SerializeToNode(details, JsonSupport.SerializerOptions)!.AsObject();
        record.Add("version", version);
        record.Add("operation", Operation);
        record.Add("SessionId", SessionId);
        return record;
    }
}

/// <summary>Profile saves, including persistent expedition folders, without game backup copies or links.</summary>
internal static class ProfileSaveFiles
{
    internal static bool IsBackupDirectory(string name) => name.Equals("backup", StringComparison.OrdinalIgnoreCase);

    // A loose map in the root is only live when persist.game selects it.
    internal static IEnumerable<RaidSaveLocation> PersistentMaps(string profileDirectory)
    {
        foreach (var path in Enumerate(profileDirectory).Where(path =>
                     Path.GetFileName(path).Equals("persist.map.json", StringComparison.OrdinalIgnoreCase))
                     .Order(StringComparer.OrdinalIgnoreCase))
        {
            var relative = Path.GetRelativePath(profileDirectory, Path.GetDirectoryName(path)!);
            if (relative != ".") yield return new RaidSaveLocation(profileDirectory, RaidSaveLocation.NormalizeRelative(relative));
        }
    }

    internal static IEnumerable<string> Enumerate(string profileDirectory)
    {
        var root = RaidSaveLocation.ResolvePath(profileDirectory, string.Empty);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            foreach (var file in Directory.EnumerateFiles(directory, "persist*.json", SearchOption.TopDirectoryOnly))
            {
                _ = RaidSaveLocation.ResolvePath(root, Path.GetRelativePath(root, file));
                yield return file;
            }
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                if (IsBackupDirectory(Path.GetFileName(child)) ||
                    (File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                pending.Push(child);
            }
        }
    }

    internal static string BackupPath(string profileDirectory, string backupDirectory, string source)
    {
        var path = RaidSaveLocation.ResolvePath(backupDirectory, Path.GetRelativePath(profileDirectory, source));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    internal static SaveBackup CreateBackup(SaveEditorLocations locations, SaveProfile profile, string sessionId,
        string operation, object details, params (string TargetPath, string OriginalSha256)[] targets)
    {
        var prefix = operation == "force-town-save-edit" ? "force-town_" : string.Empty;
        var directory = Path.Combine(ProfileBackupPaths.Root(locations, profile),
            $"{prefix}{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var files = new JsonArray();
        foreach (var source in Enumerate(profile.ProfileDirectory).Order(StringComparer.OrdinalIgnoreCase))
        {
            var destination = BackupPath(profile.ProfileDirectory, directory, source);
            var original = Hash(source);
            File.Copy(source, destination, overwrite: false);
            if (Hash(destination) != original || Hash(source) != original)
                throw new IOException(EditorText.Format("ProfileBackup_Changed", source));

            var copy = new FileInfo(destination);
            files.Add(new JsonObject
            {
                ["fileName"] = Path.GetRelativePath(profile.ProfileDirectory, source),
                ["sha256"] = original,
                ["length"] = copy.Length,
                ["lastWriteTimeUtc"] = copy.LastWriteTimeUtc
            });
        }

        var backup = new SaveBackup(directory, locations, profile, operation, sessionId);
        var maintenance = operation == EditorBattleHistory.CleanupOperation;
        var manifest = backup.Record(details, maintenance ? 3 : 1);
        manifest.Add("createdAtUtc", DateTime.UtcNow);
        manifest.Add("ProfileId", profile.ProfileId);
        manifest.Add("SteamUserId", profile.SteamUserId);
        manifest.Add("ProfileDirectory", profile.ProfileDirectory);
        manifest.Add("RaidSaveRelativeDirectory", profile.RaidSaveRelativeDirectory);
        // Maintenance v3 reserves Files for its replacement plan, including files outside the profile.
        manifest.Add(maintenance ? "profileFiles" : "files", files);
        SaveCommitMarker.WriteAtomic(Path.Combine(directory, "backup-manifest.json"), manifest);
        RequireBackedUp(profile, directory, targets);
        return EditorBattleHistory.RecordsPlacements(operation)
            ? backup with { BattleData = EditorBattleHistory.PlacementData(manifest, maintenance) }
            : backup;
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    // Check the editor's completed manifest before starting a transaction. A copy
    // of the same file name in the profile root is not a backup of a nested raid.
    internal static void RequireBackedUp(SaveProfile profile, string backup,
        params (string TargetPath, string OriginalSha256)[] targets)
    {
        var manifest = JsonSupport.ReadObject(Path.Combine(backup, "backup-manifest.json"));
        var entries = manifest[JsonSupport.ReadString(manifest, "operation") == EditorBattleHistory.CleanupOperation
            ? "profileFiles" : "files"] as JsonArray;
        foreach (var (target, original) in targets)
        {
            var relative = RaidSaveLocation.NormalizeRelative(Path.GetRelativePath(profile.ProfileDirectory, target));
            var copy = RaidSaveLocation.ResolvePath(backup, relative);
            if (!ProfileBackupPaths.SameDirectory(JsonSupport.ReadString(manifest, "ProfileDirectory"), profile.ProfileDirectory) ||
                relative.Split(Path.DirectorySeparatorChar).Any(IsBackupDirectory) ||
                entries is null || !entries.OfType<JsonObject>().Any(entry =>
                    JsonSupport.ReadRawString(entry, "fileName").Equals(relative, StringComparison.OrdinalIgnoreCase) &&
                    JsonSupport.ReadString(entry, "sha256").Equals(original, StringComparison.OrdinalIgnoreCase)) ||
                !File.Exists(copy) || !Hash(copy).Equals(original, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(EditorText.Format("ProfileBackup_MissingTarget", relative));
        }
    }
}
