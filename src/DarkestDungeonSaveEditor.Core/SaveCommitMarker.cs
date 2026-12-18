using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

internal static class SaveCommitMarker
{
    internal static void Publish(SaveBackup backup, SaveCommitResult result,
        IReadOnlyList<SaveFileCommitResult>? files = null)
    {
        files ??= [new(Path.GetFileName(result.TargetPath), result.TargetPath, result.OriginalSha256, result.FinalSha256)];
        var record = backup.Record(result);
        record.Add("Files", JsonSerializer.SerializeToNode(files, JsonSupport.SerializerOptions));
        Publish(backup, record);
    }

    internal static void Publish(SaveBackup backup, MultiFileSaveCommitResult result) =>
        Publish(backup, backup.Record(result));

    private static void Publish(SaveBackup backup, JsonObject record)
    {
        var receipt = Path.Combine(backup.Directory, "commit-result.json");
        WriteAtomic(receipt, record);
        if (backup.BattleData is null) return;

        try
        {
            // The independent battle record is the commit point. No backup is
            // needed for replay, even after the user removes the entire archive.
            if (backup.BattleData["Maps"] is JsonArray { Count: 0 })
            {
                // Package-only maintenance has no map history to publish.
                File.Delete(backup.PendingPath);
                return;
            }
            record.Remove("Files");
            record.Remove("BackupDirectory");
            record.Add("ProfileId", backup.Profile.ProfileId);
            record.Add("SteamUserId", backup.Profile.SteamUserId);
            foreach (var field in backup.BattleData) record.Add(field.Key, field.Value?.DeepClone());
            if (backup.Operation == EditorBattleHistory.CleanupOperation)
            {
                // Until this rename a crash leaves only a pending recovery.
                // Both files are on the application data volume.
                Directory.CreateDirectory(Path.GetDirectoryName(backup.HistoryPath)!);
                WriteAtomic(backup.PendingPath, record, update: true);
                File.Move(backup.PendingPath, backup.HistoryPath);
            }
            else WriteAtomic(backup.HistoryPath, record);
        }
        catch
        {
            File.Delete(receipt);
            throw;
        }
    }

    // Only pending records may be updated. Never overwrite a receipt.
    internal static void WriteAtomic(string path, object value, bool update = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, JsonSupport.SerializerOptions);
                stream.Flush(flushToDisk: true);
            }
            if (update && File.Exists(path)) File.Replace(temporary, path, null, ignoreMetadataErrors: true);
            else File.Move(temporary, path, overwrite: false);
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    internal static bool IsSha256(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);

    internal static bool IsComplete(JsonObject root, string profileDirectory)
    {
        try
        {
            var profile = JsonSupport.ReadString(root, "ProfileDirectory");
            var target = JsonSupport.ReadString(root, "TargetPath");
            return !string.IsNullOrWhiteSpace(JsonSupport.ReadString(root, "SessionId")) && !string.IsNullOrWhiteSpace(target) &&
                ProfileBackupPaths.SameDirectory(profile, profileDirectory) &&
                IsProfileTarget(profileDirectory, target) &&
                IsSha256(JsonSupport.ReadString(root, "OriginalSha256")) && IsSha256(JsonSupport.ReadString(root, "FinalSha256")) &&
                DateTime.TryParse(JsonSupport.ReadString(root, "CommittedAtUtc"), CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var time) && time != default;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsProfileTarget(string profileDirectory, string target)
    {
        profileDirectory = SteamDiscovery.NormalizeProfileDirectory(profileDirectory);
        target = SteamDiscovery.NormalizePath(target);
        var relative = Path.GetRelativePath(profileDirectory, target);
        _ = RaidSaveLocation.ResolvePath(profileDirectory, relative);
        var parts = relative.Split(Path.DirectorySeparatorChar);
        return parts.Length == 1 ||
            ((Path.GetFileName(target) is "persist.map.json" or "persist.raid.json") &&
             !parts.Any(ProfileSaveFiles.IsBackupDirectory));
    }
}
