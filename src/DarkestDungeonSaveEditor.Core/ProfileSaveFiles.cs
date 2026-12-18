using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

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

    internal static void RequireBackedUp(SaveProfile profile, string backup, IEnumerable<PreparedSaveFile> files) =>
        RequireBackedUp(profile, backup, files.Select(file => (file.TargetPath, file.OriginalSha256)).ToArray());

    // Check the editor's completed manifest before starting a transaction. A copy
    // of the same file name in the profile root is not a backup of a nested raid.
    internal static void RequireBackedUp(SaveProfile profile, string backup,
        params (string TargetPath, string OriginalSha256)[] targets)
    {
        var manifest = JsonSupport.ReadObject(Path.Combine(backup, "backup-manifest.json"));
        var entries = manifest["files"] as JsonArray;
        foreach (var (target, original) in targets)
        {
            var relative = RaidSaveLocation.NormalizeRelative(Path.GetRelativePath(profile.ProfileDirectory, target));
            if (!ProfileBackupPaths.SameDirectory(JsonSupport.ReadString(manifest, "ProfileDirectory"), profile.ProfileDirectory) ||
                relative.Split(Path.DirectorySeparatorChar).Any(IsBackupDirectory) ||
                entries is null || !entries.OfType<JsonObject>().Any(entry =>
                    JsonSupport.ReadRawString(entry, "fileName").Equals(relative, StringComparison.OrdinalIgnoreCase) &&
                    JsonSupport.ReadString(entry, "sha256").Equals(original, StringComparison.OrdinalIgnoreCase)) ||
                !File.Exists(RaidSaveLocation.ResolvePath(backup, relative)))
                throw new InvalidOperationException(EditorText.Format("ProfileBackup_MissingTarget", relative));
        }
    }
}
