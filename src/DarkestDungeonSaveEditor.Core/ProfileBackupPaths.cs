using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

// Backups are only opened by the write that made them or by a pending recovery.
// The two kinds of live journals are independent of the backup directory.
internal static class ProfileBackupPaths
{
    private static string Folder(string root, SaveProfile profile) =>
        Path.Combine(root, Segment(profile.SteamUserId), Segment(profile.ProfileId));

    internal static string Root(SaveEditorLocations locations, SaveProfile profile) =>
        Folder(locations.BackupDirectory, profile);

    internal static string History(SaveEditorLocations locations, SaveProfile profile) =>
        Folder(Path.Combine(locations.ApplicationDataDirectory, "battle-history"), profile);

    internal static string Pending(SaveEditorLocations locations, SaveProfile profile, bool maintenance) =>
        Folder(Path.Combine(locations.ApplicationDataDirectory, "pending", maintenance ? "maintenance" : "saves"), profile);

    internal static string RecordPath(string folder, string backup) =>
        Path.Combine(folder, Path.GetFileName(backup) + ".json");

    internal static IEnumerable<string> Records(string folder)
    {
        try { return Directory.GetFileSystemEntries(folder, "*.json").Order(StringComparer.Ordinal); }
        catch (DirectoryNotFoundException) { return []; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(EditorText.Format("SaveTransaction_Unreadable", folder), error);
        }
    }

    internal static IEnumerable<(string Path, string Backup, JsonObject Record)> PendingRecords(
        SaveEditorLocations locations, SaveProfile profile, bool maintenance)
    {
        foreach (var path in Records(Pending(locations, profile, maintenance)))
        {
            JsonObject record;
            try
            {
                record = JsonSupport.ReadObject(path);
                var directory = JsonSupport.ReadString(record, "ProfileDirectory");
                if (!Path.IsPathFullyQualified(directory)) throw new InvalidDataException(path);
                if (!SameDirectory(directory, profile.ProfileDirectory)) continue;
                if (string.IsNullOrWhiteSpace(JsonSupport.ReadString(record, "operation")) ||
                    string.IsNullOrWhiteSpace(JsonSupport.ReadString(record, "SessionId"))) throw new InvalidDataException(path);
            }
            catch (Exception error)
            {
                throw new InvalidOperationException(EditorText.Format("SaveTransaction_Unreadable", path), error);
            }
            var name = Path.GetFileNameWithoutExtension(path);
            if (name is "" or "." or "..") throw new InvalidDataException(path);
            yield return (path, Path.Combine(Root(locations, profile), name), record);
        }
    }

    internal static bool SameDirectory(string recorded, string selected) =>
        Path.IsPathFullyQualified(recorded) &&
        SteamDiscovery.NormalizeProfileDirectory(recorded).Equals(
            SteamDiscovery.NormalizeProfileDirectory(selected), StringComparison.OrdinalIgnoreCase);

    internal static bool Matches(JsonObject record, SaveProfile profile) =>
        SameDirectory(JsonSupport.ReadString(record, "ProfileDirectory"), profile.ProfileDirectory) &&
        JsonSupport.ReadString(record, "ProfileId").Equals(profile.ProfileId, StringComparison.OrdinalIgnoreCase) &&
        JsonSupport.ReadString(record, "SteamUserId").Equals(profile.SteamUserId, StringComparison.OrdinalIgnoreCase);

    private static string Segment(string value)
    {
        var name = string.IsNullOrWhiteSpace(value) ? "unknown" : value.Trim();
        foreach (var invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_');
        return name;
    }
}
