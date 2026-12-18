using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public static partial class QuantityItemCatalog
{
    private static readonly HashSet<string> WalletInventoryTypes =
        new(StringComparer.Ordinal) { "gold", "heirloom", "shard" };
    private static readonly HashSet<string> EstateInventoryTypes =
        new(StringComparer.Ordinal) { "estate", "estate_currency" };

    public static async Task<QuantityItemCatalogResult> LoadAsync(
        ActiveContentSnapshot activeContent,
        DsonSaveCodec codec,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(activeContent);
        ArgumentNullException.ThrowIfNull(codec);
        codec.ValidateAvailability();

        var scene = ProfileGameState.Read(activeContent);
        var raid = scene.InRaid;
        var name = ProfileQuantityItems.FileName(scene.Context);
        var path = raid ? scene.Location.RaidPath : Path.GetFullPath(activeContent.Profile.EstateSavePath);
        if (!File.Exists(path))
        {
            if (raid) throw new InvalidOperationException(
                "The expedition ended while the quantity-item catalog was being prepared; reload the profile.");
            throw new FileNotFoundException("persist.estate.json was not found in the selected profile.", path);
        }

        var workspace = Path.Combine(activeContent.WorkspaceDirectory, "quantity_items");
        var sourceDirectory = Path.Combine(workspace, "source");
        var decodedDirectory = Path.Combine(workspace, "decoded");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(decodedDirectory);
        var sourceCopy = Path.Combine(sourceDirectory, name);
        var decodedPath = Path.Combine(decodedDirectory, name);
        var originalSha256 = ComputeSha256(path);
        File.Copy(path, sourceCopy, overwrite: false);
        if (!File.Exists(path) ||
            !ComputeSha256(sourceCopy).Equals(originalSha256, StringComparison.OrdinalIgnoreCase) ||
            !ComputeSha256(path).Equals(originalSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{name} changed while the quantity-item catalog was being prepared.");

        await codec.DecodeAsync(sourceCopy, decodedPath, cancellationToken).ConfigureAwait(false);
        var catalog = Build(activeContent, scene.Context, JsonSupport.ReadObject(decodedPath), originalSha256);
        _ = ProfileGameState.Read(activeContent);
        return raid ? catalog : WithRaidResidueNotice(catalog, scene.HasRaidResidue);
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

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
        var items = MergeSavedItems(content, root, scene, definitions, failures.Count > 0,
            issues, out var occupiedSlots, references);
        RaidInventoryStorageDefinition? storage = null;
        if (scene == QuantityItemSaveContext.Raid)
        {
            var raid = RaidInventoryStorageCatalog.Load(content);
            storage = raid.Storage;
            issues.AddRange(raid.Issues);
        }
        return new QuantityItemCatalogResult(items, issues.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), hash)
        {
            SaveContext = scene,
            RaidStorage = storage,
            RaidOccupiedSlots = occupiedSlots,
            DefinitionReadFailures = failures.ToArray()
        };
    }
}
