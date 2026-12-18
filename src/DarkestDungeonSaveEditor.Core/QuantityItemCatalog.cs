using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public static partial class QuantityItemCatalog
{
    private static readonly HashSet<string> WalletInventoryTypes =
        new(StringComparer.Ordinal) { "gold", "heirloom", "shard" };
    private static readonly HashSet<string> EstateInventoryTypes =
        new(StringComparer.Ordinal) { "estate", "estate_currency" };

    internal static QuantityItemCatalogResult WithRaidResidueNotice(QuantityItemCatalogResult catalog, bool hasResidue)
    {
        static bool IsNotice(string issue) => issue.StartsWith(CatalogIssueCode.TownRaidResidue, StringComparison.Ordinal);
        if (catalog.Issues.Any(IsNotice) == hasResidue) return catalog;
        return catalog with
        {
            Issues = hasResidue
                ? catalog.Issues.Append(CatalogIssueCode.TownRaidResidue + EditorText.Get("QuantityItemCatalog_001")).ToArray()
                : catalog.Issues.Where(issue => !IsNotice(issue)).ToArray()
        };
    }

    public static QuantityItemCatalogResult Load(
        ActiveContentSnapshot activeContent,
        JsonObject estateRoot,
        string sourceEstateSha256 = "")
    {
        ArgumentNullException.ThrowIfNull(activeContent);
        ArgumentNullException.ThrowIfNull(estateRoot);
        return Build(activeContent, QuantityItemSaveContext.Town, estateRoot, sourceEstateSha256);
    }

    public static QuantityItemCatalogResult LoadRaid(
        ActiveContentSnapshot activeContent,
        JsonObject raidRoot,
        string sourceRaidSha256 = "")
    {
        ArgumentNullException.ThrowIfNull(activeContent);
        ArgumentNullException.ThrowIfNull(raidRoot);
        return Build(activeContent, QuantityItemSaveContext.Raid, raidRoot, sourceRaidSha256);
    }

    private static QuantityItemCatalogResult Build(ActiveContentSnapshot content, QuantityItemSaveContext scene,
        JsonObject root, string hash)
    {
        using var buildScope = CatalogBuild.BeginIfNeeded();
        var issues = new List<string>();
        var failures = new List<string>();
        // Only town wallets collapse several (type, id) definitions into one display row.
        var walletVariants = scene == QuantityItemSaveContext.Town ? new List<QuantityItemDefinition>() : null;
        var definitions = LoadDefinitions(content, scene, issues, failures, walletVariants);
        var references = QuantityItemReferenceAnalyzer.Analyze(content, walletVariants ?? definitions, scene, issues);
        var saveIssues = new List<string>();
        int? estateCapacity = null;
        RaidInventoryStorageDefinition? storage = null;
        if (scene == QuantityItemSaveContext.Raid)
        {
            var raid = RaidInventoryStorageCatalog.Load(content);
            storage = raid.Storage;
            issues.AddRange(raid.Issues);
        }
        else
        {
            estateCapacity = InventorySystemConfigCatalog.ReadCapacity(content.Sources, "estate", issues)?.MaxSlots;
        }
        var items = MergeSavedItems(content, root, scene, storage?.MaxSlots ?? estateCapacity, definitions, failures.Count > 0,
            issues, saveIssues, out var occupiedSlots, references);
        var resources = issues.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return new QuantityItemCatalogResult(items, CombineIssues(resources, saveIssues), hash)
        {
            ResourceIssues = resources,
            SaveIssues = saveIssues.ToArray(),
            SaveContext = scene,
            RaidStorage = storage,
            EstateCapacity = estateCapacity,
            RaidOccupiedSlots = occupiedSlots,
            DefinitionReadFailures = failures.ToArray()
        };
    }
}
