namespace DarkestDungeonSaveEditor.Core;

/// <summary>Presentation-only grouping; the catalogs' original Issues remain authoritative.</summary>
public static partial class CatalogLogDiagnostics
{
    internal const string LocalizationEvidenceMarker = CatalogIssueCode.LocalizationEvidence;

    public static IReadOnlyList<DiagnosticLogEntry> Summarize(
        IEnumerable<(string Module, IReadOnlyList<string> Issues)> inputs)
    {
        var batches = inputs.Select(input => (input.Module, Issues: input.Issues.Select(CatalogIssueCode.DiscoveryMessage).ToArray())).ToArray();
        var missingPaths = batches.SelectMany(input => input.Issues).Select(ReadMissingFilePath)
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var groups = new Dictionary<string, LogGroup>(StringComparer.Ordinal);
        var dependencies = new Dictionary<Dependency, HashSet<string>>();
        foreach (var (module, issues) in batches)
        {
            foreach (var raw in issues.Distinct(StringComparer.Ordinal))
            {
                if (ReadDependency(raw) is { } dependency)
                {
                    if (!dependencies.TryGetValue(dependency, out var modules))
                        dependencies.Add(dependency, modules = new(StringComparer.Ordinal));
                    modules.Add(module);
                    continue;
                }
                if (AddEncounterSlotNotice(raw, module, groups)) continue;
                var parsed = DescribeFileAccess(raw, missingPaths) ?? Describe(raw);
                if (!groups.TryGetValue(parsed.Key, out var group))
                {
                    group = new LogGroup(parsed.Level, parsed.Message)
                    {
                        IsSourceIssue = CatalogIssueCode.IsUnresolvedSource(CatalogIssueCode.Code(raw))
                    };
                    groups.Add(parsed.Key, group);
                }
                group.Modules.Add(module);
                if (parsed.Evidence is not null)
                {
                    if (!group.Evidence.TryGetValue(parsed.Evidence, out var modules))
                    {
                        modules = new HashSet<string>(StringComparer.Ordinal);
                        group.Evidence.Add(parsed.Evidence, modules);
                    }
                    modules.Add(module);
                }
            }
        }

        var listSeparator = EditorText.Get("Text_ListSeparator");
        var fieldSeparator = EditorText.Get("Text_FieldSeparator");
        return groups.Values.Select(group => (group.IsSourceIssue, Entry: new DiagnosticLogEntry(group.Level,
                (group.Level == DiagnosticLogLevel.Information ? EditorText.Get("CatalogLogDiagnostics_001") : EditorText.Get("CatalogLogDiagnostics_002")) +
                group.Message + FormatLocations(group) + EditorText.Get("CatalogLogDiagnostics_003") + string.Join(listSeparator, group.Modules.Order(StringComparer.Ordinal)) +
                (group.Evidence.Count == 0 ? string.Empty : fieldSeparator + string.Join(fieldSeparator, group.Evidence.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => EditorText.Format("CatalogLogDiagnostics_004", string.Join(listSeparator, pair.Value.Order(StringComparer.Ordinal)), pair.Key)))))))
            .Concat(DependencyWarnings(dependencies, listSeparator).Select(entry => (IsSourceIssue: false, Entry: entry)))
            .OrderByDescending(item => item.Entry.Level)
            // The UI shows only the first 30 entries. Keep source failures ahead
            // of the per-item dependency warnings they can cause in either language.
            .ThenByDescending(item => item.IsSourceIssue)
            .ThenBy(item => item.Entry.Message, StringComparer.Ordinal)
            .Select(item => item.Entry)
            .ToArray();
    }

    public static string FormatSourceCounts(ActiveContentSnapshot content)
    {
        var modSources = content.Sources.Count(source => source.Kind is "local" or "workshop");
        var codes = content.Issues.Select(CatalogIssueCode.Code).ToArray();
        var invalidRecords = codes.Count(code => code == CatalogIssueCode.InvalidModRecord);
        var unresolved = codes.Count(CatalogIssueCode.IsUnresolvedMod) - invalidRecords;
        var duplicates = codes.Count(code => code == CatalogIssueCode.DuplicateMod);
        return EditorText.Format("CatalogLogDiagnostics_005", (long)content.AppliedModCount + invalidRecords, content.AppliedModCount, invalidRecords) +
            EditorText.Format("CatalogLogDiagnostics_006", modSources) +
            EditorText.Format("CatalogLogDiagnostics_007", unresolved, duplicates) +
            EditorText.Format("CatalogLogDiagnostics_008", content.Sources.Count);
    }

    private static (string Key, DiagnosticLogLevel Level, string Message, string? Evidence) Describe(string raw)
    {
        foreach (var prefix in new[] { "Failed to read localization '", "Failed to read hero names '" })
        {
            if (!raw.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }
            var end = raw.IndexOf("': ", prefix.Length, StringComparison.Ordinal);
            if (end < 0)
            {
                break;
            }
            var path = raw[prefix.Length..end];
            var reasonAndEvidence = raw[(end + 3)..];
            var marker = reasonAndEvidence.IndexOf(LocalizationEvidenceMarker, StringComparison.Ordinal);
            var reason = marker < 0 ? reasonAndEvidence : reasonAndEvidence[..marker];
            var evidence = marker < 0 ? null : Clean(reasonAndEvidence[(marker + LocalizationEvidenceMarker.Length)..]);
            // Same Windows path + exact failure reason. Different reasons are not collapsed.
            return ("localization\0" + path.ToUpperInvariant() + "\0" + reason, DiagnosticLogLevel.Warning,
                EditorText.Format("CatalogLogDiagnostics_009", Clean(path), Clean(reason)) +
                EditorText.Get("CatalogLogDiagnostics_010"),
                evidence);
        }

        const string partialPrefix = CatalogIssueCode.PartialLocalization;
        if (raw.StartsWith(partialPrefix, StringComparison.Ordinal))
        {
            var end = raw.IndexOf("';", partialPrefix.Length, StringComparison.Ordinal);
            if (end >= 0)
            {
                return ("localization-partial\0" + raw[partialPrefix.Length..end].ToUpperInvariant() + "\0" + raw[(end + 2)..],
                    DiagnosticLogLevel.Warning,
                    EditorText.Format("CatalogLogDiagnostics_PartialFile", Clean(raw[partialPrefix.Length..end]), Clean(raw[(end + 2)..])), null);
            }
        }

        if (raw.StartsWith(CatalogIssueCode.TownRaidResidue, StringComparison.Ordinal))
        {
            return (raw, DiagnosticLogLevel.Information, Clean(raw[CatalogIssueCode.TownRaidResidue.Length..]), null);
        }
        if (raw.StartsWith(CatalogIssueCode.BuffHashOverride, StringComparison.Ordinal))
        {
            return (raw, DiagnosticLogLevel.Information, Clean(raw[CatalogIssueCode.BuffHashOverride.Length..]), null);
        }
        if (raw.StartsWith(CatalogIssueCode.NativeHashResolution, StringComparison.Ordinal))
        {
            return (raw, DiagnosticLogLevel.Information, Clean(raw[CatalogIssueCode.NativeHashResolution.Length..]), null);
        }
        var code = CatalogIssueCode.Code(raw);
        if (code == CatalogIssueCode.DuplicateMod)
            return (raw, DiagnosticLogLevel.Information,
                EditorText.Format("CatalogLogDiagnostics_DuplicateMod", Clean(raw[code.Length..])), null);
        if (code == CatalogIssueCode.InvalidModeOrDlc)
            return (raw, DiagnosticLogLevel.Warning, Clean(raw[code.Length..]), null);
        return (raw, DiagnosticLogLevel.Warning, DescribeSourceIssue(raw, code, forLoading: false), null);
    }

    internal static string FormatUnresolvedSources(IEnumerable<string> issues, bool forLoading = false) =>
        string.Join(forLoading ? Environment.NewLine : " ", issues.Distinct(StringComparer.Ordinal)
            .Select(raw => (raw, code: CatalogIssueCode.Code(raw)))
            .Where(issue => CatalogIssueCode.IsUnresolvedSource(issue.code))
            .Select(issue => DescribeSourceIssue(issue.raw, issue.code, forLoading)));

    private static string DescribeSourceIssue(string raw, string code, bool forLoading)
    {
        var value = Clean(raw[code.Length..]);
        return code switch
        {
            CatalogIssueCode.MissingDlc => EditorText.Format("ActiveContentResolver_MissingDlc", value),
            CatalogIssueCode.InvalidDlcRecord => EditorText.Format("ActiveContentResolver_InvalidDlcRecord", value),
            CatalogIssueCode.NoLocalRoot => EditorText.Format("CatalogLogDiagnostics_UnavailableLocalDirectory", value),
            CatalogIssueCode.MissingLocal => EditorText.Format("CatalogLogDiagnostics_MissingLocalMod", value),
            CatalogIssueCode.AmbiguousLocal => EditorText.Format("CatalogLogDiagnostics_AmbiguousLocalMod", value),
            CatalogIssueCode.MissingWorkshop => forLoading
                ? EditorText.Format("ActiveContentResolver_MissingWorkshopMod", value)
                : EditorText.Get("CatalogLogDiagnostics_011") + value + EditorText.Get("CatalogLogDiagnostics_012"),
            CatalogIssueCode.NoWorkshopRoot => EditorText.Format("CatalogLogDiagnostics_UnavailableWorkshopDirectory", value),
            CatalogIssueCode.InvalidModRecord => EditorText.Format("ActiveContentResolver_InvalidModRecord", value),
            CatalogIssueCode.UnsupportedMod => value,
            _ => Clean(raw)
        };
    }

    private static string Clean(string value) => value.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');

    private sealed class LogGroup(DiagnosticLogLevel level, string message)
    {
        public DiagnosticLogLevel Level { get; } = level;
        public string Message { get; } = message;
        public bool IsSourceIssue { get; init; }
        public HashSet<string> Modules { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, HashSet<string>> Evidence { get; } = new(StringComparer.Ordinal);
        public SortedSet<(int Line, int Record)> Locations { get; } = [];
    }
}
