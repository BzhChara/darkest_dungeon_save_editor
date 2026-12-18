using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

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

        var scene = QuantityItemSaveScene.Read(activeContent);
        if (scene.Context == QuantityItemSaveContext.Raid)
        {
            var raidCatalog = await LoadRaidAsync(activeContent, codec, cancellationToken).ConfigureAwait(false);
            _ = QuantityItemSaveScene.Read(activeContent);
            return raidCatalog;
        }

        var estatePath = Path.GetFullPath(activeContent.Profile.EstateSavePath);
        if (!File.Exists(estatePath))
        {
            throw new FileNotFoundException("persist.estate.json was not found in the selected profile.", estatePath);
        }

        var workspace = Path.Combine(activeContent.WorkspaceDirectory, "quantity_items");
        var sourceDirectory = Path.Combine(workspace, "source");
        var decodedDirectory = Path.Combine(workspace, "decoded");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(decodedDirectory);
        var sourceCopy = Path.Combine(sourceDirectory, "persist.estate.json");
        var decodedPath = Path.Combine(decodedDirectory, "persist.estate.json");
        var originalSha256 = ComputeSha256(estatePath);
        File.Copy(estatePath, sourceCopy, overwrite: false);
        if (!ComputeSha256(sourceCopy).Equals(originalSha256, StringComparison.OrdinalIgnoreCase) ||
            !ComputeSha256(estatePath).Equals(originalSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "persist.estate.json changed while the quantity-item catalog was being prepared.");
        }

        await codec.DecodeAsync(sourceCopy, decodedPath, cancellationToken).ConfigureAwait(false);
        _ = QuantityItemSaveScene.Read(activeContent);
        var catalog = Load(activeContent, JsonSupport.ReadObject(decodedPath), originalSha256);
        return WithRaidResidueNotice(catalog, scene.HasRaidResidue);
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

    private static async Task<QuantityItemCatalogResult> LoadRaidAsync(
        ActiveContentSnapshot activeContent,
        DsonSaveCodec codec,
        CancellationToken cancellationToken)
    {
        var raidPath = RaidSaveLocation.FromGame(activeContent.Profile.ProfileDirectory,
            JsonSupport.ReadObject(activeContent.DecodedGamePath)).RaidPath;
        if (!File.Exists(raidPath))
        {
            throw new InvalidOperationException(
                "The expedition ended while the quantity-item catalog was being prepared; reload the profile.");
        }

        var workspace = Path.Combine(activeContent.WorkspaceDirectory, "quantity_items");
        var sourceDirectory = Path.Combine(workspace, "source");
        var decodedDirectory = Path.Combine(workspace, "decoded");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(decodedDirectory);
        var sourceCopy = Path.Combine(sourceDirectory, "persist.raid.json");
        var decodedPath = Path.Combine(decodedDirectory, "persist.raid.json");
        var originalSha256 = ComputeSha256(raidPath);
        File.Copy(raidPath, sourceCopy, overwrite: false);
        if (!File.Exists(raidPath) ||
            !ComputeSha256(sourceCopy).Equals(originalSha256, StringComparison.OrdinalIgnoreCase) ||
            !ComputeSha256(raidPath).Equals(originalSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "persist.raid.json changed while the expedition item catalog was being prepared.");
        }

        await codec.DecodeAsync(sourceCopy, decodedPath, cancellationToken).ConfigureAwait(false);
        return LoadRaid(activeContent, JsonSupport.ReadObject(decodedPath), originalSha256);
    }

    public static QuantityItemCatalogResult Load(
        ActiveContentSnapshot activeContent,
        JsonObject estateRoot,
        string sourceEstateSha256 = "")
    {
        ArgumentNullException.ThrowIfNull(activeContent);
        ArgumentNullException.ThrowIfNull(estateRoot);
        using var buildScope = CatalogBuild.BeginIfNeeded();
        var issues = new List<string>();
        var readFailures = new List<string>();
        var referenceDefinitions = new List<QuantityItemDefinition>();
        var definitions = LoadDefinitions(activeContent, QuantityItemSaveContext.Town, issues, readFailures, referenceDefinitions);
        var savedEntries = ReadSavedEntries(estateRoot, issues);
        var savedEntryCounts = savedEntries
            .GroupBy(entry => entry.NativeIdentity)
            .ToDictionary(
                group => group.Key,
                group => group.Count());
        var amounts = savedEntries
            .GroupBy(entry => entry.NativeIdentity)
            .ToDictionary(
                group => group.Key,
                group => SumAmounts(group.Select(entry => entry.Amount), group.Key));

        var referenceAnalysis = QuantityItemReferenceAnalyzer.Analyze(
            activeContent,
            referenceDefinitions,
            QuantityItemSaveContext.Town,
            issues);
        var merged = new List<QuantityItemDefinition>(definitions.Count + savedEntries.Count);
        var definedIdentities = new HashSet<NativeQuantityItemIdentity>();
        foreach (var definition in definitions)
        {
            var identity = NativeQuantityItemIdentity.FromDefinition(definition);
            definedIdentities.Add(identity);
            amounts.TryGetValue(identity, out var currentAmount);
            savedEntryCounts.TryGetValue(identity, out var savedEntryCount);
            referenceAnalysis.TryGetValue(definition.CatalogKey, out var reference);
            merged.Add(definition with
            {
                CurrentAmount = currentAmount,
                IsPresentInSave = savedEntryCount > 0,
                SavedEntryCount = savedEntryCount,
                ReferenceStatus = reference?.Status ?? QuantityItemReferenceStatus.AnalysisIncomplete,
                ReferenceEvidence = reference?.Evidence ?? []
            });
        }

        foreach (var entry in savedEntries
                     .Where(entry => !definedIdentities.Contains(entry.NativeIdentity))
                     .DistinctBy(entry => entry.NativeIdentity))
        {
            merged.Add(new QuantityItemDefinition(
                entry.PersistedType,
                entry.StorageKind == QuantityItemStorageKind.Wallet ? string.Empty : entry.PersistedId,
                entry.StorageKind,
                null,
                null,
                amounts[entry.NativeIdentity],
                "save",
                string.Empty,
                readFailures.Count > 0,
                [])
            {
                SourceLabel = EditorText.Get("QuantityItemCatalog_Refresh_002"),
                IsPresentInSave = true,
                SavedEntryCount = savedEntryCounts[entry.NativeIdentity],
                ReferenceStatus = QuantityItemReferenceStatus.SaveOnly,
                ReferenceEvidence = readFailures.Count > 0
                    ? [EditorText.Get("QuantityItemCatalog_Refresh_003")]
                    : [EditorText.Get("QuantityItemCatalog_Refresh_005")]
            });
        }

        var requestedKeys = merged.SelectMany(GetLocalizationKeys).Distinct(StringComparer.Ordinal);
        var localization = ContentLocalizationCatalog.Load(activeContent, requestedKeys);
        issues.AddRange(localization.Issues);
        var localized = merged
            .Select(definition => definition with
            {
                LocalizedName = ResolveLocalizedName(localization, definition),
                LocalizedSource = definition.IsSaveOnly
                    ? null
                    : ContentSourceLabelFormatter.Create(
                        definition.Source,
                        definition.AllSources,
                        activeContent.Sources,
                        useDeclaredEffectiveSource: true)
            })
            .OrderBy(definition => definition.DisplayId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(definition => definition.InventoryType, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new QuantityItemCatalogResult(
            localized,
            issues.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            sourceEstateSha256)
        {
            SaveContext = QuantityItemSaveContext.Town,
            DefinitionReadFailures = readFailures.ToArray()
        };
    }

    public static QuantityItemCatalogResult LoadRaid(
        ActiveContentSnapshot activeContent,
        JsonObject raidRoot,
        string sourceRaidSha256 = "")
    {
        ArgumentNullException.ThrowIfNull(activeContent);
        ArgumentNullException.ThrowIfNull(raidRoot);
        using var buildScope = CatalogBuild.BeginIfNeeded();
        var issues = new List<string>();
        var occupiedSlots = JsonSupport.RequireObject(
            raidRoot,
            "base_root",
            "party",
            "inventory",
            "items").Count;
        var readFailures = new List<string>();
        var definitions = LoadDefinitions(activeContent, QuantityItemSaveContext.Raid, issues, readFailures);
        var savedEntries = ReadSavedRaidEntries(raidRoot, issues);
        var savedEntryCounts = savedEntries
            .GroupBy(entry => entry.NativeIdentity)
            .ToDictionary(group => group.Key, group => group.Count());
        var amounts = savedEntries
            .GroupBy(entry => entry.NativeIdentity)
            .ToDictionary(
                group => group.Key,
                group => SumAmounts(group.Select(entry => entry.Amount), group.Key));
        var referenceAnalysis = QuantityItemReferenceAnalyzer.Analyze(
            activeContent,
            definitions,
            QuantityItemSaveContext.Raid,
            issues);
        var merged = new List<QuantityItemDefinition>(definitions.Count + savedEntries.Count);
        var definedIdentities = new HashSet<NativeQuantityItemIdentity>();
        foreach (var definition in definitions)
        {
            var identity = NativeQuantityItemIdentity.FromDefinition(definition);
            definedIdentities.Add(identity);
            amounts.TryGetValue(identity, out var currentAmount);
            savedEntryCounts.TryGetValue(identity, out var savedEntryCount);
            referenceAnalysis.TryGetValue(definition.CatalogKey, out var reference);
            merged.Add(definition with
            {
                CurrentAmount = currentAmount,
                IsPresentInSave = savedEntryCount > 0,
                SavedEntryCount = savedEntryCount,
                ReferenceStatus = reference?.Status ?? QuantityItemReferenceStatus.AnalysisIncomplete,
                ReferenceEvidence = reference?.Evidence ?? []
            });
        }

        foreach (var entry in savedEntries
                     .Where(entry => !definedIdentities.Contains(entry.NativeIdentity))
                     .DistinctBy(entry => entry.NativeIdentity))
        {
            merged.Add(new QuantityItemDefinition(
                entry.PersistedType,
                entry.PersistedId,
                QuantityItemStorageKind.RaidInventory,
                null,
                null,
                amounts[entry.NativeIdentity],
                "save",
                string.Empty,
                readFailures.Count > 0,
                [])
            {
                SourceLabel = EditorText.Get("QuantityItemCatalog_Refresh_001"),
                IsPresentInSave = true,
                SavedEntryCount = savedEntryCounts[entry.NativeIdentity],
                ReferenceStatus = QuantityItemReferenceStatus.SaveOnly,
                ReferenceEvidence = readFailures.Count > 0
                    ? [EditorText.Get("QuantityItemCatalog_002")]
                    : [EditorText.Get("QuantityItemCatalog_Refresh_004")]
            });
        }

        var requestedKeys = merged.SelectMany(GetLocalizationKeys).Distinct(StringComparer.Ordinal);
        var localization = ContentLocalizationCatalog.Load(activeContent, requestedKeys);
        issues.AddRange(localization.Issues);
        var localized = merged
            .Select(definition => definition with
            {
                LocalizedName = ResolveLocalizedName(localization, definition),
                LocalizedSource = definition.IsSaveOnly
                    ? null
                    : ContentSourceLabelFormatter.Create(
                        definition.Source,
                        definition.AllSources,
                        activeContent.Sources,
                        useDeclaredEffectiveSource: true)
            })
            .OrderBy(definition => definition.DisplayId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(definition => definition.InventoryType, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var raidStorage = RaidInventoryStorageCatalog.Load(activeContent);
        issues.AddRange(raidStorage.Issues);
        return new QuantityItemCatalogResult(
            localized,
            issues.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            sourceRaidSha256)
        {
            SaveContext = QuantityItemSaveContext.Raid,
            RaidStorage = raidStorage.Storage,
            RaidOccupiedSlots = occupiedSlots,
            DefinitionReadFailures = readFailures.ToArray()
        };
    }

}
