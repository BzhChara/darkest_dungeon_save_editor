using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

// New backups keep the original account/slot naming. Other identities are
// lookup-only and must also match the recorded profile directory.
internal static class ProfileBackupPaths
{
    // Only the placement history can skip these directories. Recovery still scans every journal.
    internal const string NonBattleSuffix = "_nonbattle";

    private static IEnumerable<(string User, string Slot)> Identities(SaveProfile profile)
    {
        yield return (profile.SteamUserId, profile.ProfileId);
        var directory = new DirectoryInfo(SteamDiscovery.NormalizeProfileDirectory(profile.ProfileDirectory));
        var account = directory.Parent?.Parent?.Parent;
        // Older shallow paths could record the drive root or an empty account.
        if (account?.Parent is null) yield return (account?.Name ?? "", directory.Name);
    }

    internal static string Root(SaveEditorLocations locations, SaveProfile profile) =>
        Path.Combine(locations.BackupDirectory, Segment(profile.SteamUserId), Segment(profile.ProfileId));

    internal static IEnumerable<string> Roots(SaveEditorLocations locations, SaveProfile profile)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (user, slot) in Identities(profile))
        {
            var root = Path.Combine(locations.BackupDirectory, Segment(user), Segment(slot));
            if (seen.Add(root)) yield return root;
            // Older bridge maintenance directories truncated long path segments.
            var shortened = Path.Combine(locations.BackupDirectory, Segment(user, 48), Segment(slot, 48));
            if (seen.Add(shortened)) yield return shortened;
        }
    }

    internal static IEnumerable<string> Directories(SaveEditorLocations locations, SaveProfile profile) =>
        Roots(locations, profile).SelectMany(SaveEditService.BackupDirectories);

    internal static IEnumerable<string> SaveTransactionDirectories(SaveEditorLocations locations, SaveProfile profile)
    {
        // A trailing separator used to shift the account by one level and leave the slot empty.
        // Ordinary edits could still run, but Bridge maintenance rejected that slot.
        var directory = new DirectoryInfo(SteamDiscovery.NormalizeProfileDirectory(profile.ProfileDirectory));
        var shiftedRoot = Path.Combine(locations.BackupDirectory, Segment(directory.Parent?.Parent?.Name ?? ""), "unknown");
        return Roots(locations, profile).Append(shiftedRoot).Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(SaveEditService.BackupDirectories);
    }

    internal static bool SameDirectory(string recorded, string selected) =>
        Path.IsPathFullyQualified(recorded) &&
        SteamDiscovery.NormalizeProfileDirectory(recorded).Equals(
            SteamDiscovery.NormalizeProfileDirectory(selected), StringComparison.OrdinalIgnoreCase);

    internal static bool Matches(JsonObject manifest, SaveProfile profile)
    {
        if (!SameDirectory(JsonSupport.ReadString(manifest, "ProfileDirectory"), profile.ProfileDirectory)) return false;
        var slot = JsonSupport.ReadString(manifest, "ProfileId");
        var user = JsonSupport.ReadString(manifest, "SteamUserId");
        return Identities(profile).Any(id => id.Slot.Equals(slot, StringComparison.OrdinalIgnoreCase) &&
            id.User.Equals(user, StringComparison.OrdinalIgnoreCase));
    }

    private static string Segment(string value, int maxLength = int.MaxValue)
    {
        var name = string.IsNullOrWhiteSpace(value) ? "unknown" : value.Trim();
        foreach (var invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_');
        return name.Length <= maxLength ? name : name[..maxLength];
    }
}
