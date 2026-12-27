using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DarkestDungeonSaveEditor.Core;

internal sealed record QuantityItemReferenceAnalysis(
    QuantityItemReferenceStatus Status,
    IReadOnlyList<string> Evidence);

internal static partial class QuantityItemReferenceAnalyzer
{
    private static readonly string[] ContentDirectories =
    [
        "campaign",
        "curios",
        "dungeons",
        "heroes",
        "loot",
        "monsters",
        "props",
        "raid",
        "rules",
        "scripts",
        "shared",
        "torch",
        "upgrades"
    ];

    private static readonly HashSet<string> TextExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".json", ".darkest", ".csv" };

    public static IReadOnlyDictionary<string, QuantityItemReferenceAnalysis> Analyze(
        ActiveContentSnapshot activeContent,
        IReadOnlyList<QuantityItemDefinition> definitions,
        QuantityItemSaveContext saveContext,
        List<string> issues)
    {
        ArgumentNullException.ThrowIfNull(activeContent);
        ArgumentNullException.ThrowIfNull(definitions);
        ArgumentNullException.ThrowIfNull(issues);

        var index = new QuantityItemIndex(definitions);
        var activeEvidence = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var incompleteEvidence = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var lootTables = new LootTableLibrary();
        var rootLootEvidence = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var uncertainLootEvidence = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var scanComplete = true;
        var upgradeFilesComplete = true;
        var files = FindEffectiveFiles(activeContent, saveContext, issues, ref scanComplete, ref upgradeFilesComplete,
            out var lootFilesComplete, out var questOrderKnown);
        var quests = new QuestReferences(questOrderKnown);
        if (saveContext == QuantityItemSaveContext.Raid) scanComplete &= questOrderKnown;
        var eventIds = new Dictionary<uint, string>();
        var eventReads = new OrderedDefinitionReadState(firstMatch: true);
        var dlcPrefixes = ContentFileOverlay.GetEnabledDlcPrefixes(activeContent.Sources);

        foreach (var definition in definitions.Where(definition => definition.EstateCanBeProvision == true))
        {
            AddEvidence(
                activeEvidence,
                definition.CatalogKey,
                saveContext == QuantityItemSaveContext.Town
                    ? EditorText.Get("QuantityItemReferenceAnalyzer_001")
                    : EditorText.Get("QuantityItemReferenceAnalyzer_002"));
        }

        // A skipped ambiguous table may precede any readable variant. Keep direct
        // evidence from unrelated consumers, but do not infer absence from this scan.
        scanComplete &= lootFilesComplete;
        foreach (var file in ReadFiles(files.Where(file => file.IsLootFile), saveContext, issues))
        {
            var parsed = !file.ReadFailed && ParseLootFile(file, index, lootTables, incompleteEvidence, issues, lootFilesComplete);
            scanComplete &= parsed;
            lootFilesComplete &= parsed;
        }

        if (saveContext == QuantityItemSaveContext.Town)
            scanComplete &= ParseUpgradeReferences(ReadFiles(files.Where(file => file.JsonKind == NativeReferenceJsonKind.Upgrades),
                saveContext, issues), index, activeEvidence, incompleteEvidence, issues, upgradeFilesComplete);

        var raid = saveContext == QuantityItemSaveContext.Raid ? RaidInputs.CreateIfNeeded(activeContent) : null;
        var roots = files.Where(file => !file.IsLootFile && file.JsonKind != NativeReferenceJsonKind.Upgrades);
        foreach (var file in ReadFiles(roots, saveContext, issues))
        {
            if (!file.ReadFailed) raid?.Read(file);
            var isEvent = NativeResourceFileRules.IsTownEventFile(file.File.RelativePath, dlcPrefixes);
            var parsed = !file.ReadFailed && ParseRootFile(
                file,
                index,
                lootTables.Codes,
                saveContext,
                activeEvidence,
                rootLootEvidence,
                incompleteEvidence,
                uncertainLootEvidence,
                quests,
                issues,
                isEvent ? eventIds : null,
                isEvent ? eventReads : null);
            scanComplete &= parsed;
            if (isEvent && !parsed) eventReads.RecordFailure();
            if (file.JsonKind == NativeReferenceJsonKind.QuestTypes && !parsed) quests.CanVerify = false;
        }

        if (raid is not null)
            scanComplete &= raid.ResolveLoot(rootLootEvidence, uncertainLootEvidence, issues);
        TraverseLootRoots(lootTables, rootLootEvidence, uncertainLootEvidence, quests.Loot, activeEvidence, incompleteEvidence);

        var sourcesById = activeContent.Sources.ToDictionary(
            source => source.Id,
            StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, QuantityItemReferenceAnalysis>(StringComparer.Ordinal);
        foreach (var group in definitions.GroupBy(definition => definition.CatalogKey, StringComparer.Ordinal))
        {
            var definition = group.First();
            var hasOfficialOrigin = group.SelectMany(item => item.AllSources).Any(sourceId =>
                sourcesById.TryGetValue(sourceId, out var source) &&
                source.Kind is not ("workshop" or "local"));
            if (hasOfficialOrigin)
            {
                result[definition.CatalogKey] = new QuantityItemReferenceAnalysis(
                    QuantityItemReferenceStatus.OfficialContent,
                    [EditorText.Get("QuantityItemReferenceAnalyzer_003")]);
                continue;
            }

            if (activeEvidence.TryGetValue(definition.CatalogKey, out var evidence))
            {
                result[definition.CatalogKey] = new QuantityItemReferenceAnalysis(
                    QuantityItemReferenceStatus.ConfirmedActive,
                    evidence.Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray());
                continue;
            }

            incompleteEvidence.TryGetValue(definition.CatalogKey, out evidence);
            if (!scanComplete || evidence is not null)
            {
                result[definition.CatalogKey] = new QuantityItemReferenceAnalysis(
                    QuantityItemReferenceStatus.AnalysisIncomplete,
                    evidence?.Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray() ??
                    [EditorText.Get("QuantityItemReferenceAnalyzer_004")]);
                continue;
            }

            result[definition.CatalogKey] = new QuantityItemReferenceAnalysis(
                QuantityItemReferenceStatus.SuspectedUnused,
                [saveContext == QuantityItemSaveContext.Raid
                    ? EditorText.Get("QuantityItemReferenceAnalyzer_005")
                    : EditorText.Get("QuantityItemReferenceAnalyzer_006")]);
        }

        return result;
    }
}
