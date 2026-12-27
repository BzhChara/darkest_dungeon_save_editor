using System.Globalization;

namespace DarkestDungeonSaveEditor.Core;

// Internal issue markers are invariant. Only the presentation after a marker is localized.
// Keep these separate from translated text: log severity/grouping must not depend on UI language.
internal static class CatalogIssueCode
{
    // Source diagnostics travel through the same string batches as catalog warnings.
    // Match the invariant code only. Paths, titles and translated messages are payload.
    internal const string MissingLocal = "[DDSE:MissingLocal]";
    internal const string AmbiguousLocal = "[DDSE:AmbiguousLocal]";
    internal const string MissingWorkshop = "[DDSE:MissingWorkshop]";
    internal const string NoLocalRoot = "[DDSE:NoLocalRoot]";
    internal const string NoWorkshopRoot = "[DDSE:NoWorkshopRoot]";
    internal const string UnsupportedMod = "[DDSE:UnsupportedMod]";
    internal const string InvalidModRecord = "[DDSE:InvalidModRecord]";
    internal const string DuplicateMod = "[DDSE:DuplicateMod]";
    internal const string MissingDlc = "[DDSE:MissingDlc]";
    internal const string InvalidDlcRecord = "[DDSE:InvalidDlcRecord]";
    internal const string InvalidModeOrDlc = "[DDSE:InvalidModeOrDlc]";

    internal static string Code(string issue)
    {
        if (!issue.StartsWith("[DDSE:", StringComparison.Ordinal)) return string.Empty;
        var end = issue.IndexOf(']');
        return end < 0 ? string.Empty : issue[..(end + 1)];
    }

    internal static bool IsUnresolvedMod(string code) => code is MissingLocal or AmbiguousLocal
        or MissingWorkshop or NoLocalRoot or NoWorkshopRoot or UnsupportedMod or InvalidModRecord;

    internal static bool IsUnresolvedSource(string code) => code is MissingDlc or InvalidDlcRecord || IsUnresolvedMod(code);

    internal const string MissingContent = "[DDSE:MissingContent]";
    internal const string OutsideManifest = "[DDSE:OutsideManifest]";
    internal const string AmbiguousRequest = "[DDSE:AmbiguousRequest]";
    internal const string FileReadFailure = "[DDSE:FileReadFailure]";

    // Group a translated read failure by its exact path, without parsing the message.
    internal static string FileReadIssue(string path, string message) => FileReadFailure + path + "\t" + message;

    internal static string? MissingFilePath(string issue)
    {
        foreach (var marker in new[] { " listed by Mod is missing: ", " listed by active Mod is missing: " })
        {
            var index = issue.IndexOf(marker, StringComparison.Ordinal);
            if (index > 0 && index + marker.Length < issue.Length) return issue[(index + marker.Length)..];
        }
        return null;
    }

    internal const string EncounterSourceFailure = "[DDSE:EncounterSourceFailure]";
    internal const string RoomPropSourceFailure = "[DDSE:RoomPropSourceFailure]";

    // Discovery feeds both the user-facing log and existing content fingerprints.
    // Only the latter need the original, language-independent labels and wording.
    internal static string DiscoveryMessage(string issue) => DescribeDiscovery(issue, forFingerprint: false);
    internal static string DiscoveryKey(string issue) => DescribeDiscovery(issue, forFingerprint: true);

    private static string DescribeDiscovery(string issue, bool forFingerprint)
    {
        var code = Code(issue);
        if (code is EncounterSourceFailure or RoomPropSourceFailure) return issue[code.Length..];
        if (code is not (MissingContent or OutsideManifest or AmbiguousRequest or FileReadFailure)) return issue;
        var separator = issue.IndexOf('\t', code.Length);
        if (separator < 0)
            return !forFingerprint && MissingFilePath(issue) is { } missing
                ? EditorText.Format("CatalogLogDiagnostics_FileIssues_004", missing)
                : issue[code.Length..];
        if (code == FileReadFailure) return issue[(separator + 1)..];
        var label = issue[code.Length..separator];
        var path = issue[(separator + 1)..];
        return code switch
        {
            OutsideManifest => forFingerprint
                ? $"Ignored {label} manifest path outside its Mod directory: {path}"
                : EditorText.Format("Discovery_OutsideManifest", path),
            AmbiguousRequest => forFingerprint
                ? $"{label} request '{path}' has multiple providers at the same unverified priority and was ignored."
                : EditorText.Format("Discovery_AmbiguousRequest", path),
            _ => forFingerprint
                ? $"{label} content source is missing: {path}"
                : EditorText.Format("Discovery_MissingSource", path)
        };
    }

    internal const string EncounterSlots = "[DDSE:EncounterSlots]";
    internal const string TrinketBuff = "[DDSE:TrinketBuff]";
    internal const string TrinketHero = "[DDSE:TrinketHero]";
    internal const string MissingTrinketBuff = "[DDSE:MissingTrinketBuff]";
    internal const string MissingTrinketHero = "[DDSE:MissingTrinketHero]";
    internal const string InvalidTrinketHero = "[DDSE:InvalidTrinketHero]";
    internal const string CampingSkills = "[DDSE:CampingSkills]";
    internal const string QuestTrinket = "[DDSE:QuestTrinket]";

    // Compare the exact set of missing requirements independently of the Mod's list order.
    // Windows paths cannot contain tabs. Keep the trinket ID last so it can contain any punctuation.
    internal static string TrinketDependency(string code, string path, string id, IEnumerable<string>? missing = null)
    {
        var requirements = missing is null ? "" : string.Join(", ", missing.Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).Select(value => value.Any(char.IsControl)
                ? System.Text.Json.JsonSerializer.Serialize(value) : $"'{value.Replace("'", "''")}'"));
        return code + path + '\t' + requirements + '\t' + id;
    }

    internal const string Record = ";record=";
    internal const string PartialLocalization = "[DDSE:PartialLocalization]'";
    internal const string TownRaidResidue = "[DDSE:TownRaidResidue]";
    internal const string BuffHashOverride = "[DDSE:BuffHashOverride]";
    internal const string NativeHashResolution = "[DDSE:NativeHashResolution]";
    internal const string LocalizationEvidence = "\n[DDSE:LocalizationEvidence]";

    internal static string FormatEncounterSlots(string path, int line, int record) =>
        EncounterSlots + path + ":" + line.ToString(CultureInfo.InvariantCulture) +
        Record + record.ToString(CultureInfo.InvariantCulture);
}
