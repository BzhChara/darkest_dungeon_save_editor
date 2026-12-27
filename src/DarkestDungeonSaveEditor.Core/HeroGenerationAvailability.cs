namespace DarkestDungeonSaveEditor.Core;

public sealed record HeroGenerationAvailability(int ResolveLevel, string UnavailableReason)
{
    public bool CanGenerate => string.IsNullOrEmpty(UnavailableReason);
    internal bool IncompleteCampingSkills { get; init; }
    internal (string Key, object Target)? ProgressionIssue { get; init; }
    internal bool? ReasonInChinese { get; init; }
}

public static partial class StagecoachHeroCandidateFactory
{
    public static IReadOnlyList<HeroGenerationAvailability> GetGenerationAvailability(
        HeroClassCatalogResult catalog,
        HeroClassDefinition heroClass)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(heroClass);
        return Enumerable.Range(0, Math.Max(1, catalog.ResolveLevelThresholds.Count))
            .Select(level => CheckLevel(catalog, heroClass, level))
            .ToArray();
    }

    public static string GetPreviewRestriction(HeroClassCatalogResult catalog, HeroClassDefinition heroClass, int level)
    {
        var availability = heroClass.GenerationAvailability.SingleOrDefault(a => a.ResolveLevel == level);
        if (availability is null) return EditorText.Get("MainWindow_RowModels_008");
        if (availability.CanGenerate) return string.Empty;
        if (availability.IncompleteCampingSkills) return EditorText.Get("CatalogRestriction_CampingSkills");
        if (availability.ProgressionIssue is { } issue) return EditorText.Format(issue.Key, issue.Target);
        // Other errors contain formatted names and numbers in the catalog's original language.
        return availability.ReasonInChinese is bool chinese && chinese != EditorText.IsChinese
            ? CheckLevel(catalog, heroClass, level).UnavailableReason
            : availability.UnavailableReason;
    }

    private static HeroGenerationAvailability CheckLevel(HeroClassCatalogResult catalog, HeroClassDefinition heroClass, int level)
    {
        try
        {
            // Pure in-memory preflight: use the complete generation path so
            // UI availability cannot drift from skill/upgrade/HP validation.
            // User-selected quirks are still checked by the actual preview.
            _ = Generate(catalog, heroClass, seed: 0, level, []);
            return new HeroGenerationAvailability(level, string.Empty);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            return new HeroGenerationAvailability(level, error.Message)
            {
                IncompleteCampingSkills = error is IncompleteCampingSkillsException,
                ProgressionIssue = (error as IncompleteProgressionException)?.Restriction,
                ReasonInChinese = EditorText.IsChinese
            };
        }
    }
}
