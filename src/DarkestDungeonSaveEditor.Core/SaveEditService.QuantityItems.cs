using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public sealed partial class SaveEditService
{
    public Task<PreparedQuantityItemEdit> PrepareQuantityItemEditAsync(
        SaveProfile profile, QuantityItemDefinition item, int targetAmount,
        ActiveContentSnapshot? activeContent, CancellationToken cancellationToken = default) =>
        PrepareQuantityItemsAsync(profile, [item], targetAmount, activeContent, cancellationToken);

    public async Task<PreparedQuantityItemEdit> PrepareQuantityItemsAsync(
        SaveProfile profile, IReadOnlyList<QuantityItemDefinition> selection, int targetAmount,
        ActiveContentSnapshot? activeContent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var items = selection.ToArray();
        if (items.Length == 0) throw new InvalidOperationException(EditorText.Get("MainWindow_EditWorkflow_002"));
        var ids = new HashSet<NativeQuantityItemIdentity>();
        foreach (var item in items)
        {
            ArgumentNullException.ThrowIfNull(item);
            NativeInventoryIdentity.RequireWritable(item.SaveIdentityIssue);
            QuantityItemSaveEditor.ValidateTargetAmount(item, targetAmount);
            if (!ids.Add(NativeQuantityItemIdentity.FromDefinition(item)))
                throw new InvalidOperationException(EditorText.Format("MultiSelection_Duplicate", item.DisplayId));
            if (item.HasProviderConflict)
                throw new InvalidOperationException(EditorText.Format("Inventory_ItemUnverified", item.DisplayId));
        }

        ValidateProfile(profile);
        if (activeContent is null)
        {
            throw new InvalidOperationException(
                "The active content snapshot is unavailable; quantity-item preview and commit are disabled.");
        }

        ValidateActiveContentSnapshot(profile, activeContent);
        var scene = ProfileGameState.FromVerifiedSnapshot(activeContent);
        profile = scene.Location.Bind(profile);
        var saveContext = scene.Context;
        var raid = saveContext == QuantityItemSaveContext.Raid;
        if (items.Any(item => (item.StorageKind == QuantityItemStorageKind.RaidInventory) != raid))
            throw new InvalidOperationException(raid
                ? EditorText.Get("SaveEditService_QuantityItems_001")
                : EditorText.Get("SaveEditService_QuantityItems_002"));

        ValidateQuantityItemSaveContext(profile, saveContext);
        var needsStorage = items.Any(item => item.StorageKind != QuantityItemStorageKind.Wallet);
        var readFailures = new List<string>();
        var (currentDefinitions, storage, manifestFingerprints) =
            ReadQuantityItemInputs(activeContent, saveContext, needsStorage, readFailures);
        ValidateManifestFingerprints(
            manifestFingerprints,
            "after the quantity-item catalog was loaded; reload the content catalog");
        ValidateQuantityDefinitions(items, currentDefinitions, readFailures, afterPreview: false);
        if (needsStorage && storage is null)
            throw new InvalidOperationException(QuantityStorageUnavailable(saveContext));

        var definitionFiles = CaptureDefinitionFiles(items.Where(item => !item.IsSaveOnly).Select(item => item.SourcePath));
        var targetSavePath = saveContext == QuantityItemSaveContext.Raid
            ? profile.RaidSavePath
            : profile.EstateSavePath;
        var targetFileName = Path.GetFileName(targetSavePath);
        var originalHash = ComputeSha256(targetSavePath);
        var sessionId = $"{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}";
        var workspace = Path.Combine(_locations.WorkspaceDirectory, sessionId);
        var sourceDirectory = Path.Combine(workspace, "source");
        var decodedDirectory = Path.Combine(workspace, "decoded");
        var encodedDirectory = Path.Combine(workspace, "encoded");
        var roundTripDirectory = Path.Combine(workspace, "roundtrip");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(decodedDirectory);
        Directory.CreateDirectory(encodedDirectory);
        Directory.CreateDirectory(roundTripDirectory);

        var sourceCopy = Path.Combine(sourceDirectory, targetFileName);
        var decodedPath = Path.Combine(decodedDirectory, targetFileName);
        var proposedPath = Path.Combine(
            decodedDirectory,
            $"{Path.GetFileNameWithoutExtension(targetFileName)}.proposed.json");
        var encodedPath = Path.Combine(encodedDirectory, targetFileName);
        var roundTripPath = Path.Combine(roundTripDirectory, targetFileName);
        File.Copy(targetSavePath, sourceCopy, overwrite: false);

        var copyHash = ComputeSha256(sourceCopy);
        _ = ProfileGameState.Read(activeContent);
        ValidateQuantityItemSaveContext(profile, saveContext);
        var currentHash = ComputeSha256(targetSavePath);
        if (!copyHash.Equals(originalHash, StringComparison.OrdinalIgnoreCase) ||
            !currentHash.Equals(originalHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The target save changed while the item edit workspace was being prepared.");
        }

        var sourceWasDson = DsonSaveCodec.IsDson(sourceCopy);
        await _codec.DecodeAsync(sourceCopy, decodedPath, cancellationToken).ConfigureAwait(false);
        var updatedRoot = JsonSupport.ReadObject(decodedPath);
        // Release slots before growing stacks, independent of the selected row order.
        var ordered = raid ? items.OrderBy(item =>
            RaidInventorySaveEditor.CountAmount(updatedRoot, item) < targetAmount).ToArray() : items;
        var changes = new List<QuantityItemChange>(items.Length);
        foreach (var item in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var preview = raid
                ? RaidInventorySaveEditor.SetAmountInPlace(updatedRoot, item, targetAmount, storage!.MaxSlots, items.Length > 1)
                : QuantityItemSaveEditor.SetAmountInPlace(updatedRoot, item, targetAmount, items.Length > 1,
                    storage?.MaxSlots, createMissingZero: false);
            changes.Add(new(item, preview));
        }
        if (changes.All(c => c.Preview.ExistingAmount == targetAmount && c.Preview.RemovedEntries == 0))
            throw new InvalidOperationException(EditorText.Get("MultiSelection_Unchanged"));
        JsonSupport.WriteObject(proposedPath, updatedRoot);

        await _codec.EncodeAsync(proposedPath, encodedPath, sourceCopy, cancellationToken).ConfigureAwait(false);
        await _codec.DecodeAsync(encodedPath, roundTripPath, cancellationToken).ConfigureAwait(false);
        var roundTripRoot = JsonSupport.ReadObject(roundTripPath);
        foreach (var item in items)
        {
            var roundTripAmount = raid
                ? RaidInventorySaveEditor.CountAmount(roundTripRoot, item, storage!.MaxSlots)
                : QuantityItemSaveEditor.CountAmount(roundTripRoot, item, storage?.MaxSlots);
            if (roundTripAmount != targetAmount)
                throw new InvalidDataException(
                    $"DSON roundtrip validation failed for '{item.DisplayId}': expectedAmount={targetAmount}, actualAmount={roundTripAmount}.");
        }
        if (!JsonNode.DeepEquals(updatedRoot, roundTripRoot))
            throw new InvalidDataException("DSON roundtrip validation failed for the prepared inventory.");

        if (sourceWasDson && !RevisionMatches(sourceCopy, encodedPath))
        {
            throw new InvalidDataException("Encoded save did not preserve the original DSON revision bytes.");
        }

        var prepared = new PreparedQuantityItemEdit(
            sessionId,
            profile,
            changes,
            new PreparedQuantityItemContentGuard(
                activeContent.SourceGameSha256,
                activeContent.Sources.ToArray(),
                definitionFiles,
                manifestFingerprints)
            {
                Resolution = activeContent.Resolution,
                SaveContext = saveContext,
                InventoryCapacity = storage?.MaxSlots,
                StorageSourcePath = storage?.SourcePath ?? string.Empty,
                StorageSourceSha256 = storage?.SourceSha256 ?? string.Empty
            },
            workspace,
            sourceCopy,
            proposedPath,
            encodedPath,
            roundTripPath,
            originalHash,
            ComputeSha256(encodedPath),
            sourceWasDson,
            DateTime.UtcNow);
        WriteJson(Path.Combine(workspace, "session.json"), prepared);
        return prepared;
    }

    public Task<SaveCommitResult> CommitAsync(
        PreparedQuantityItemEdit prepared,
        CancellationToken cancellationToken = default) => CommitAsTask(() =>
    {
        ArgumentNullException.ThrowIfNull(prepared);
        cancellationToken.ThrowIfCancellationRequested();
        var guard = prepared.ContentGuard;
        var details = prepared.Changes.Select(c => new
        {
            itemId = c.Item.DisplayId,
            storage = c.Item.StorageKind.ToString(),
            c.Preview.ExistingAmount,
            c.Preview.TargetAmount
        }).ToArray();
        return CommitSingleFile(prepared.Profile, prepared.SessionId, "set-quantity-item",
            details.Length == 1 ? details[0] : new { items = details },
            GetQuantityItemTargetPath(prepared.Profile, guard.SaveContext), prepared.EncodedPath,
            prepared.OriginalSha256, prepared.EncodedSha256, guard.ManifestFingerprints,
            guard.DefinitionFiles.Select(file => file.Path).Append(guard.StorageSourcePath),
            () => ValidateQuantityItemContentGuard(prepared));
    });

    private static string GetQuantityItemTargetPath(
        SaveProfile profile,
        QuantityItemSaveContext saveContext) =>
        saveContext == QuantityItemSaveContext.Raid
            ? profile.RaidSavePath
            : profile.EstateSavePath;

    private static void ValidateQuantityItemSaveContext(
        SaveProfile profile,
        QuantityItemSaveContext saveContext)
    {
        var raidExists = File.Exists(profile.RaidSavePath);
        if (saveContext == QuantityItemSaveContext.Raid && !raidExists)
            throw new InvalidOperationException(EditorText.Format("ProfileGameState_004", profile.RaidSavePath));
    }

    private static string QuantityStorageUnavailable(QuantityItemSaveContext context) =>
        EditorText.Get(context == QuantityItemSaveContext.Raid ? "CatalogRestriction_RaidStorage" : "Inventory_EstateUnavailable");

    private static (IReadOnlyList<QuantityItemDefinition> Definitions, EffectiveInventoryCapacity? Storage,
        IReadOnlyList<PreparedContentFileFingerprint> Fingerprints) ReadQuantityItemInputs(
        ActiveContentSnapshot content, QuantityItemSaveContext context, bool needsStorage, List<string> readFailures,
        IReadOnlyList<PreparedContentFileFingerprint>? expected = null)
    {
        // Both inventory queries use the same suffix. Hash all bytes, but validate
        // only their paths. The preview's final on-disk check runs outside this scope.
        using var check = CatalogBuild.BeginManifestCheck(out var manifests, "darkest");
        var fingerprints = CheckManifestInputs(content.Sources, expected,
            path => manifests.Read(path).Sha256.ToLowerInvariant(), "after preview; prepare a new preview");
        var definitions = QuantityItemCatalog.LoadDefinitions(content, context, readFailures: readFailures);
        var storage = !needsStorage ? null :
            InventorySystemConfigCatalog.ReadCapacity(content.Sources, context == QuantityItemSaveContext.Raid ? "raid" : "estate", []);
        return (definitions, storage, fingerprints);
    }

    private static void ValidateQuantityItemContentGuard(PreparedQuantityItemEdit prepared)
    {
        ActiveContentResolver.ValidateSourceBindings(prepared.ContentGuard.Resolution, prepared.ContentGuard.Sources);
        ValidateQuantityItemSaveContext(prepared.Profile, prepared.ContentGuard.SaveContext);
        var gameSavePath = Path.Combine(prepared.Profile.ProfileDirectory, "persist.game.json");
        if (!File.Exists(gameSavePath) ||
            !ComputeSha256(gameSavePath).Equals(
                prepared.ContentGuard.SourceGameSha256,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The active Mod/DLC configuration changed after preview; prepare a new preview.");
        }

        var items = prepared.Changes.Select(c => c.Item).ToArray();
        var needsStorage = items.Any(item => item.StorageKind != QuantityItemStorageKind.Wallet);
        var currentSnapshot = new ActiveContentSnapshot(
            prepared.Profile,
            string.Empty,
            prepared.ContentGuard.Sources,
            [],
            string.Empty,
            string.Empty,
            0,
            prepared.ContentGuard.SourceGameSha256);
        var readFailures = new List<string>();
        var (currentDefinitions, currentStorage, _) = ReadQuantityItemInputs(currentSnapshot,
            prepared.ContentGuard.SaveContext, needsStorage, readFailures, prepared.ContentGuard.ManifestFingerprints);
        if (needsStorage)
        {
            if (currentStorage is null)
                throw new InvalidOperationException(QuantityStorageUnavailable(prepared.ContentGuard.SaveContext));
            if (currentStorage.MaxSlots != prepared.ContentGuard.InventoryCapacity ||
                !Path.GetFullPath(currentStorage.SourcePath).Equals(
                    Path.GetFullPath(prepared.ContentGuard.StorageSourcePath),
                    StringComparison.OrdinalIgnoreCase) ||
                !currentStorage.SourceSha256.Equals(
                    prepared.ContentGuard.StorageSourceSha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(prepared.ContentGuard.SaveContext == QuantityItemSaveContext.Town
                    ? EditorText.Get("Inventory_EstateChanged")
                    : EditorText.Get("Inventory_RaidChanged"));
            }
        }

        ValidateQuantityDefinitions(items, currentDefinitions, readFailures, afterPreview: true);
        ValidateDefinitionFiles(prepared.ContentGuard.DefinitionFiles);
    }

    private static void ValidateQuantityDefinitions(
        IReadOnlyList<QuantityItemDefinition> items, IReadOnlyList<QuantityItemDefinition> definitions,
        IReadOnlyList<string> readFailures, bool afterPreview)
    {
        var byKey = definitions.ToLookup(d => d.CatalogKey, StringComparer.Ordinal);
        ILookup<NativeQuantityItemIdentity, QuantityItemDefinition>? byIdentity = null;
        foreach (var item in items)
        {
            NativeInventoryIdentity.RequireWritable(item.SaveIdentityIssue);
            if (item.IsSaveOnly)
            {
                RequireCompleteSaveOnlyDefinitions(readFailures);
                byIdentity ??= definitions.ToLookup(NativeQuantityItemIdentity.FromDefinition);
                var matches = byIdentity[NativeQuantityItemIdentity.FromDefinition(item)];
                if (matches.Any(definition => definition.HasProviderConflict))
                    throw new InvalidOperationException(EditorText.Format("Inventory_ItemUnverified", item.DisplayId));
                if (matches.Any())
                    throw new InvalidOperationException(EditorText.Format(afterPreview
                        ? "Inventory_ItemNowDefinedAfterPreview" : "Inventory_ItemNowDefined", item.DisplayId));
                continue;
            }

            var current = byKey[item.CatalogKey].SingleOrDefault();
            if (current is null || current.HasProviderConflict)
                throw new InvalidOperationException(EditorText.Format("Inventory_ItemUnverified", item.DisplayId));
            if (!QuantityItemDefinitionMatches(current, item))
                throw new InvalidOperationException(EditorText.Format(afterPreview
                    ? "Inventory_ItemChangedAfterPreview" : "Inventory_ItemChanged", item.DisplayId));
        }
    }

    private static void RequireCompleteSaveOnlyDefinitions(IReadOnlyList<string> readFailures)
    {
        if (readFailures.Count > 0)
            throw new InvalidOperationException(
                EditorText.Get("SaveEditService_QuantityItems_005"));
    }

    private static bool QuantityItemDefinitionMatches(
        QuantityItemDefinition left,
        QuantityItemDefinition right)
    {
        return left.CatalogKey.Equals(right.CatalogKey, StringComparison.Ordinal) &&
               left.InventoryType.Equals(right.InventoryType, StringComparison.Ordinal) &&
               left.ItemId.Equals(right.ItemId, StringComparison.Ordinal) &&
               left.StorageKind == right.StorageKind &&
               left.BaseStackLimit == right.BaseStackLimit &&
               left.EstateCanBeProvision == right.EstateCanBeProvision &&
               left.Source.Equals(right.Source, StringComparison.OrdinalIgnoreCase) &&
               Path.GetFullPath(left.SourcePath).Equals(
                   Path.GetFullPath(right.SourcePath),
                   StringComparison.OrdinalIgnoreCase) &&
               left.HasProviderConflict == right.HasProviderConflict &&
               left.AllSources.SequenceEqual(right.AllSources, StringComparer.OrdinalIgnoreCase);
    }
}
