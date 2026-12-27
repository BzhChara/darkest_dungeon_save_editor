namespace DarkestDungeonSaveEditor.Core;

public static partial class CatalogLogDiagnostics
{
    // A definition can occur in different files, and IDs differing only in case are distinct.
    private readonly record struct Dependency(string Code, string Path, string Id, string Missing = "");

    private static Dependency? ReadDependency(string raw)
    {
        var code = CatalogIssueCode.Code(raw);
        if (code is CatalogIssueCode.CampingSkills or CatalogIssueCode.QuestTrinket)
            return new Dependency(code, string.Empty, raw[code.Length..]);
        if (code is not (CatalogIssueCode.TrinketBuff or CatalogIssueCode.TrinketHero or
            CatalogIssueCode.MissingTrinketBuff or CatalogIssueCode.MissingTrinketHero or CatalogIssueCode.InvalidTrinketHero))
            return null;
        var fields = raw[code.Length..].Split('\t', 3);
        if (fields.Length != 3 || fields[0].Length == 0 || fields[2].Length == 0) return null;
        return new Dependency(code, fields[0], fields[2], fields[1]);
    }

    private static IEnumerable<DiagnosticLogEntry> DependencyWarnings(
        Dictionary<Dependency, HashSet<string>> dependencies, string listSeparator)
    {
        // Deduplicate across catalogs first. Keep each reporting scope with its own IDs.
        foreach (var group in dependencies.GroupBy(pair => (pair.Key.Code, pair.Key.Missing,
                     Modules: string.Join(listSeparator, pair.Value.Order(StringComparer.Ordinal))), pair => pair.Key))
        {
            var entries = group.OrderBy(item => item.Path, StringComparer.Ordinal)
                .ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
            yield return new DiagnosticLogEntry(DiagnosticLogLevel.Warning,
                EditorText.Get("CatalogLogDiagnostics_002") + DependencyMessage(entries[0], entries.Length) +
                EditorText.Get("CatalogLogDiagnostics_003") + group.Key.Modules)
            {
                FileDetails = entries.Length == 1 ? null : string.Join(Environment.NewLine,
                    entries.GroupBy(item => item.Path, StringComparer.Ordinal).Select(file =>
                        "  " + (file.Key.Length == 0 ? "" : Clean(file.Key) + " · ") +
                        string.Join(listSeparator, file.Select(item => ListId(item.Id, listSeparator)))))
            };
        }
    }

    private static string ListId(string id, string separator)
    {
        if (id.Any(char.IsControl)) return System.Text.Json.JsonSerializer.Serialize(id);
        return id.Length == 0 || id.Contains('"') || id.Contains(separator, StringComparison.Ordinal)
            ? "\"" + id.Replace("\"", "\"\"") + "\"" : id;
    }

    private static string DependencyMessage(Dependency entry, int count)
    {
        var id = Clean(entry.Id);
        if (entry.Code is CatalogIssueCode.MissingTrinketBuff or CatalogIssueCode.MissingTrinketHero or CatalogIssueCode.InvalidTrinketHero)
        {
            var reasons = new List<string>();
            if (entry.Missing.Length > 0)
                reasons.Add(EditorText.Format(entry.Code == CatalogIssueCode.MissingTrinketBuff
                    ? "TrinketCatalog_MissingBuffs" : "TrinketCatalog_MissingHeroClasses", entry.Missing));
            if (entry.Code == CatalogIssueCode.InvalidTrinketHero)
                reasons.Add(EditorText.Get("TrinketCatalog_InvalidHeroRequirements"));
            var reason = string.Join(EditorText.Get("Text_FieldSeparator"), reasons);
            return count == 1 ? EditorText.Format("TrinketCatalog_IgnoredDefinition", id, reason, Clean(entry.Path))
                : EditorText.Format("CatalogLogDiagnostics_SkippedTrinkets", count, reason);
        }
        return entry.Code switch
        {
            CatalogIssueCode.TrinketBuff when count > 1 => EditorText.Format("CatalogLogDiagnostics_TrinketBuffs", count),
            CatalogIssueCode.TrinketHero when count > 1 => EditorText.Format("CatalogLogDiagnostics_TrinketHeroes", count),
            CatalogIssueCode.CampingSkills when count > 1 => EditorText.Format("CatalogLogDiagnostics_CampingSkills", count),
            CatalogIssueCode.QuestTrinket when count > 1 => EditorText.Format("CatalogLogDiagnostics_QuestTrinkets", count),
            CatalogIssueCode.TrinketBuff => EditorText.Format("CatalogLogDiagnostics_TrinketBuff", id, Clean(entry.Path)),
            CatalogIssueCode.TrinketHero => EditorText.Format("CatalogLogDiagnostics_TrinketHero", id, Clean(entry.Path)),
            CatalogIssueCode.CampingSkills => EditorText.Format("HeroClassCatalog_001", id) +
                EditorText.Get("InitialQuirkSelectionDialog_016") + EditorText.Format("HeroClassCatalog_002",
                    EditorText.Format("StagecoachHeroCandidateFactory_Progression_001", id)),
            CatalogIssueCode.QuestTrinket => EditorText.Format("QuestBoard_MissingTrinket", id),
            _ => throw new InvalidOperationException()
        };
    }
}
