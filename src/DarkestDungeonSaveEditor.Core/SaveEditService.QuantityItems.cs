using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public sealed partial class SaveEditService
{
    public async Task<PreparedQuantityItemEdit> PrepareQuantityItemEditAsync(
        SaveProfile profile,
        QuantityItemDefinition item,
        int targetAmount,
        ActiveContentSnapshot? activeContent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(item);
        NativeInventoryIdentity.RequireWritable(item.SaveIdentityIssue);
        QuantityItemSaveEditor.ValidateTargetAmount(item, targetAmount);

        if (item.HasProviderConflict)
        {
            throw new InvalidOperationException(
                $"Quantity item '{item.DisplayId}' has unresolved definitions and is read-only; review the catalog diagnostics.");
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
        var saveContext = item.StorageKind == QuantityItemStorageKind.RaidInventory
            ? QuantityItemSaveContext.Raid
            : QuantityItemSaveContext.Town;
        if (scene.Context != saveContext)
        {
            throw new InvalidOperationException(saveContext == QuantityItemSaveContext.Town
                ? EditorText.Get("SaveEditService_QuantityItems_001")
                : EditorText.Get("SaveEditService_QuantityItems_002"));
        }
        ValidateQuantityItemSaveContext(profile, saveContext);
        var readFailures = new List<string>();
        var (currentDefinitions, storage, manifestFingerprints) =
            ReadQuantityItemInputs(activeContent, saveContext, item.StorageKind, readFailures);
        ValidateManifestFingerprints(
            manifestFingerprints,
            "after the quantity-item catalog was loaded; reload the content catalog");
        var currentItem = currentDefinitions.SingleOrDefault(definition =>
            definition.CatalogKey.Equals(item.CatalogKey, StringComparison.Ordinal));
        if (item.IsSaveOnly)
        {
            RequireCompleteSaveOnlyDefinitions(readFailures);
            if (currentDefinitions.Any(definition =>
                    NativeQuantityItemIdentity.FromDefinition(definition) == NativeQuantityItemIdentity.FromDefinition(item)))
            {
                throw new InvalidOperationException(
                    "The selected save-only item gained an active content definition after the catalog was loaded; reload the content catalog.");
            }
        }
        else if (currentItem is null ||
                 currentItem.HasProviderConflict ||
                 !QuantityItemDefinitionMatches(currentItem, item))
        {
            throw new InvalidOperationException(
                "The selected quantity-item definition changed after the catalog was loaded; reload the content catalog.");
        }

        if (item.StorageKind != QuantityItemStorageKind.Wallet && storage is null)
        {
            throw new InvalidOperationException(saveContext == QuantityItemSaveContext.Town
                ? EditorText.Get("Inventory_EstateUnavailable")
                : "The active expedition inventory capacity could not be resolved; reload the content catalog and review its diagnostics.");
        }

        var itemSourceSha256 = item.IsSaveOnly ? string.Empty : ComputeSha256(item.SourcePath);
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
        var originalRoot = JsonSupport.ReadObject(decodedPath);
        var (updatedRoot, preview) = saveContext == QuantityItemSaveContext.Raid
            ? RaidInventorySaveEditor.SetAmount(
                originalRoot,
                item,
                targetAmount,
                storage!.MaxSlots)
            : QuantityItemSaveEditor.SetAmount(originalRoot, item, targetAmount, storage?.MaxSlots);
        JsonSupport.WriteObject(proposedPath, updatedRoot);

        await _codec.EncodeAsync(proposedPath, encodedPath, sourceCopy, cancellationToken).ConfigureAwait(false);
        await _codec.DecodeAsync(encodedPath, roundTripPath, cancellationToken).ConfigureAwait(false);
        var roundTripRoot = JsonSupport.ReadObject(roundTripPath);
        var roundTripAmount = saveContext == QuantityItemSaveContext.Raid
            ? RaidInventorySaveEditor.CountAmount(roundTripRoot, item, storage!.MaxSlots)
            : QuantityItemSaveEditor.CountAmount(roundTripRoot, item, storage?.MaxSlots);
        if (roundTripAmount != targetAmount || !JsonNode.DeepEquals(updatedRoot, roundTripRoot))
        {
            throw new InvalidDataException(
                $"DSON roundtrip validation failed for '{item.DisplayId}': " +
                $"expectedAmount={targetAmount}, actualAmount={roundTripAmount}, " +
                $"fullDocumentMatch={JsonNode.DeepEquals(updatedRoot, roundTripRoot)}.");
        }

        if (sourceWasDson && !RevisionMatches(sourceCopy, encodedPath))
        {
            throw new InvalidDataException("Encoded save did not preserve the original DSON revision bytes.");
        }

        var prepared = new PreparedQuantityItemEdit(
            sessionId,
            profile,
            item,
            preview,
            new PreparedQuantityItemContentGuard(
                activeContent.SourceGameSha256,
                activeContent.Sources.ToArray(),
                item.SourcePath,
                itemSourceSha256,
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
        return CommitInventory(prepared.Profile, prepared.SessionId, "set-quantity-item", new
        {
            itemId = prepared.Item.DisplayId,
            storage = prepared.Item.StorageKind.ToString(),
            prepared.Preview.ExistingAmount,
            prepared.Preview.TargetAmount
        }, GetQuantityItemTargetPath(prepared.Profile, guard.SaveContext), prepared.EncodedPath,
            prepared.OriginalSha256, prepared.EncodedSha256, guard.ManifestFingerprints,
            [guard.ItemSourcePath, guard.StorageSourcePath], () => ValidateQuantityItemContentGuard(prepared));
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
        {
            throw new InvalidOperationException(
                EditorText.Get("SaveEditService_QuantityItems_002"));
        }

    }

    private static (IReadOnlyList<QuantityItemDefinition> Definitions, EffectiveInventoryCapacity? Storage,
        IReadOnlyList<PreparedContentFileFingerprint> Fingerprints) ReadQuantityItemInputs(
        ActiveContentSnapshot content, QuantityItemSaveContext context, QuantityItemStorageKind kind, List<string> readFailures,
        IReadOnlyList<PreparedContentFileFingerprint>? expected = null)
    {
        // Both inventory queries use the same suffix. Hash all bytes, but validate
        // only their paths. The preview's final on-disk check runs outside this scope.
        using var check = CatalogBuild.BeginManifestCheck(out var manifests, "darkest");
        var fingerprints = CheckManifestInputs(content.Sources, expected,
            path => manifests.Read(path).Sha256.ToLowerInvariant(), "after preview; prepare a new preview");
        var definitions = QuantityItemCatalog.LoadDefinitions(content, context, readFailures: readFailures);
        var storage = kind == QuantityItemStorageKind.Wallet ? null :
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

        NativeInventoryIdentity.RequireWritable(prepared.Item.SaveIdentityIssue);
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
            prepared.ContentGuard.SaveContext, prepared.Item.StorageKind, readFailures, prepared.ContentGuard.ManifestFingerprints);
        if (prepared.Item.StorageKind != QuantityItemStorageKind.Wallet)
        {
            if (currentStorage is null ||
                currentStorage.MaxSlots != prepared.ContentGuard.InventoryCapacity ||
                !Path.GetFullPath(currentStorage.SourcePath).Equals(
                    Path.GetFullPath(prepared.ContentGuard.StorageSourcePath),
                    StringComparison.OrdinalIgnoreCase) ||
                !currentStorage.SourceSha256.Equals(
                    prepared.ContentGuard.StorageSourceSha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(prepared.ContentGuard.SaveContext == QuantityItemSaveContext.Town
                    ? EditorText.Get("Inventory_EstateChanged")
                    : "The active expedition inventory capacity changed after preview; prepare a new preview.");
            }
        }

        var currentItem = currentDefinitions.SingleOrDefault(definition =>
            definition.CatalogKey.Equals(prepared.Item.CatalogKey, StringComparison.Ordinal));
        if (prepared.Item.IsSaveOnly)
        {
            RequireCompleteSaveOnlyDefinitions(readFailures);
            if (currentDefinitions.Any(definition =>
                    NativeQuantityItemIdentity.FromDefinition(definition) == NativeQuantityItemIdentity.FromDefinition(prepared.Item)))
            {
                throw new InvalidOperationException(
                    "The selected save-only item gained an active content definition after preview; prepare a new preview.");
            }

            return;
        }

        if (currentItem is null ||
            currentItem.HasProviderConflict ||
            !QuantityItemDefinitionMatches(currentItem, prepared.Item) ||
            !Path.GetFullPath(currentItem.SourcePath).Equals(
                Path.GetFullPath(prepared.ContentGuard.ItemSourcePath),
                StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(currentItem.SourcePath) ||
            !ComputeSha256(currentItem.SourcePath).Equals(
                prepared.ContentGuard.ItemSourceSha256,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The selected quantity-item definition changed after preview; prepare a new preview.");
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
