using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

internal static class SaveCommitMarker
{
    internal static void Publish(SaveBackup backup, SaveCommitResult result,
        IReadOnlyList<SaveFileCommitResult>? files = null)
    {
        // Keep the single-target fields used by released map history and recovery readers.
        files ??= [new(Path.GetFileName(result.TargetPath), result.TargetPath, result.OriginalSha256, result.FinalSha256)];
        var record = backup.Record(result);
        record.Add("Files", JsonSerializer.SerializeToNode(files, JsonSupport.SerializerOptions));
        Publish(backup, record);
    }

    internal static void Publish(SaveBackup backup, MultiFileSaveCommitResult result) =>
        Publish(backup, backup.Record(result));

    private static void Publish(SaveBackup backup, JsonObject record) =>
        WriteAtomic(Path.Combine(backup.Directory, "commit-result.json"), record);

    // Only transaction progress may supersede an earlier record. Never overwrite a receipt.
    internal static void WriteAtomic(string path, object value, bool update = false)
    {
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

    internal static bool IsComplete(string path, string profileDirectory) =>
        ReadComplete(path, profileDirectory) is not null;

    internal static JsonObject? ReadComplete(string path, string profileDirectory)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var root = JsonSupport.ReadObject(path);
            var profile = JsonSupport.ReadString(root, "ProfileDirectory");
            var target = JsonSupport.ReadString(root, "TargetPath");
            var backup = JsonSupport.ReadString(root, "BackupDirectory");
            return !string.IsNullOrWhiteSpace(profile) && !string.IsNullOrWhiteSpace(target) && !string.IsNullOrWhiteSpace(backup) &&
                ProfileBackupPaths.SameDirectory(profile, profileDirectory) &&
                IsProfileTarget(profileDirectory, target) &&
                ProfileBackupPaths.SameDirectory(backup, Path.GetDirectoryName(SteamDiscovery.NormalizePath(path))!) &&
                IsSha256(JsonSupport.ReadString(root, "OriginalSha256")) && IsSha256(JsonSupport.ReadString(root, "FinalSha256")) &&
                DateTime.TryParse(JsonSupport.ReadString(root, "CommittedAtUtc"), CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var time) && time != default ? root : null;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return null;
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
