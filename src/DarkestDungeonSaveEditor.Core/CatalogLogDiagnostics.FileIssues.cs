using System.Globalization;

namespace DarkestDungeonSaveEditor.Core;

public static partial class CatalogLogDiagnostics
{
    private static bool AddEncounterSlotNotice(string raw, string module, Dictionary<string, LogGroup> groups)
    {
        const string prefix = CatalogIssueCode.EncounterSlots;
        const string recordMarker = CatalogIssueCode.Record;
        if (!raw.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var recordStart = raw.LastIndexOf(recordMarker, StringComparison.Ordinal);
        if (recordStart < prefix.Length) return false;
        var lineStart = raw.LastIndexOf(':', recordStart);
        if (lineStart <= prefix.Length ||
            !int.TryParse(raw.AsSpan(lineStart + 1, recordStart - lineStart - 1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var line) ||
            !int.TryParse(raw.AsSpan(recordStart + recordMarker.Length), NumberStyles.None,
                CultureInfo.InvariantCulture, out var record)) return false;

        var path = raw[prefix.Length..lineStart];
        var key = "encounter-slots\0" + path.ToUpperInvariant();
        if (!groups.TryGetValue(key, out var group))
        {
            group = new LogGroup(DiagnosticLogLevel.Information,
                EditorText.Format("CatalogLogDiagnostics_FileIssues_001", Clean(path)) +
                EditorText.Get("CatalogLogDiagnostics_FileIssues_002"));
            groups.Add(key, group);
        }
        group.Modules.Add(module);
        group.Locations.Add((line, record));
        return true;
    }

    private static string FormatLocations(LogGroup group)
    {
        if (group.Locations.Count == 0) return string.Empty;
        var ranges = new List<string>();
        var start = group.Locations.First();
        var end = start;
        foreach (var location in group.Locations.Skip(1))
        {
            // Compress only when both coordinates advance together; gaps and
            // multiple records on one line must retain their exact positions.
            if ((long)location.Line == (long)end.Line + 1 && (long)location.Record == (long)end.Record + 1)
            {
                end = location;
                continue;
            }
            ranges.Add(FormatRange(start, end));
            start = end = location;
        }
        ranges.Add(FormatRange(start, end));
        return EditorText.Format("CatalogLogDiagnostics_FileIssues_003", group.Locations.Count) + string.Join(", ", ranges);

        static string FormatRange((int Line, int Record) start, (int Line, int Record) end) => start == end
            ? $"{start.Line}/{start.Record}" : $"{start.Line}/{start.Record}–{end.Line}/{end.Record}";
    }

    private static (string Key, DiagnosticLogLevel Level, string Message, string? Evidence)? DescribeFileAccess(
        string raw, IReadOnlySet<string> missingPaths)
    {
        var path = CatalogIssueCode.MissingFilePath(raw);
        string? evidence = null;
        if (path is null)
        {
            const string prefix = CatalogIssueCode.FileReadFailure;
            if (!raw.StartsWith(prefix, StringComparison.Ordinal)) return null;
            var end = raw.IndexOf('\t', prefix.Length);
            if (end <= prefix.Length || end == raw.Length - 1) return null;
            path = raw[prefix.Length..end];
            evidence = Clean(raw[(end + 1)..]);
            if (!missingPaths.Contains(path)) return (raw, DiagnosticLogLevel.Warning, evidence, null);
        }

        // Only an explicit missing-file report joins dependent read failures.
        // Keep every original reason/module; unrelated read errors stay separate.
        return ("missing-file\0" + path.ToUpperInvariant(), DiagnosticLogLevel.Warning,
            EditorText.Format("CatalogLogDiagnostics_FileIssues_004", Clean(path)), evidence);
    }
}
