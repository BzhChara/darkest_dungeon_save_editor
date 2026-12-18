using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public sealed partial class SaveEditService
{
    public async Task<PreparedTrinketEdit> PrepareTrinketEditAsync(
        SaveProfile profile,
        TrinketDefinition trinket,
        int copies,
        TrinketStorageDefinition? expectedStorage,
        ActiveContentSnapshot? activeContent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(trinket);
        NativeInventoryIdentity.RequireWritable(trinket.SaveIdentityIssue);
        _codec.ValidateAvailability();
        ValidateProfile(profile);
        RequireVerifiedTrinket(trinket, activeContent);

        if (expectedStorage is null)
        {
            throw new InvalidOperationException(
                "The active trinket storage capacity could not be resolved; preview and commit are disabled.");
        }

        if (activeContent is null)
        {
            throw new InvalidOperationException(
                "The active content snapshot is unavailable; trinket preview and commit are disabled.");
        }

        ValidateActiveContentSnapshot(profile, activeContent);
        var manifestFingerprints = CaptureManifestFingerprints(activeContent.Sources);
        var currentCatalog = TrinketCatalog.Load(activeContent);
        ValidateManifestFingerprints(manifestFingerprints, "after the catalog was loaded; reload the content catalog");
        var currentStorage = currentCatalog.Storage
            ?? throw new InvalidOperationException(
                "The active trinket storage capacity could not be resolved; preview and commit are disabled.");
        if (!StorageDefinitionMatches(currentStorage, expectedStorage))
        {
            throw new InvalidOperationException(
                "The active trinket storage configuration changed after the catalog was loaded; reload the content catalog.");
        }

        var currentTrinket = currentCatalog.Trinkets.SingleOrDefault(item =>
            item.Id.Equals(trinket.Id, StringComparison.Ordinal));
        if (currentTrinket is not null) RequireVerifiedTrinket(currentTrinket, activeContent);
        if (currentTrinket is null ||
            currentTrinket.SaveIdentityIssue.Length > 0 ||
            !TrinketDefinitionMatches(currentTrinket, trinket))
        {
            throw new InvalidOperationException(
                "The selected trinket definition changed after the catalog was loaded; reload the content catalog.");
        }

        var currentTrinketSourceSha256 = ComputeSha256(currentTrinket.SourcePath);

        var originalHash = ComputeSha256(profile.EstateSavePath);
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

        var sourceCopy = Path.Combine(sourceDirectory, "persist.estate.json");
        var decodedPath = Path.Combine(decodedDirectory, "persist.estate.json");
        var proposedPath = Path.Combine(decodedDirectory, "persist.estate.proposed.json");
        var encodedPath = Path.Combine(encodedDirectory, "persist.estate.json");
        var roundTripPath = Path.Combine(roundTripDirectory, "persist.estate.json");
        File.Copy(profile.EstateSavePath, sourceCopy, overwrite: false);

        var copyHash = ComputeSha256(sourceCopy);
        var currentHash = ComputeSha256(profile.EstateSavePath);
        if (!copyHash.Equals(originalHash, StringComparison.OrdinalIgnoreCase) ||
            !currentHash.Equals(originalHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The estate save changed while the edit workspace was being prepared.");
        }

        var sourceWasDson = DsonSaveCodec.IsDson(sourceCopy);
        await _codec.DecodeAsync(sourceCopy, decodedPath, cancellationToken).ConfigureAwait(false);
        var originalRoot = JsonSupport.ReadObject(decodedPath);
        var originalSummary = TrinketSaveEditor.Summarize(originalRoot);
        var (updatedRoot, preview) = TrinketSaveEditor.AddCopies(
            originalRoot,
            trinket,
            copies,
            currentStorage.MaxSlots);
        var expectedSummary = TrinketSaveEditor.Summarize(updatedRoot);
        JsonSupport.WriteObject(proposedPath, updatedRoot);

        await _codec.EncodeAsync(proposedPath, encodedPath, sourceCopy, cancellationToken).ConfigureAwait(false);
        await _codec.DecodeAsync(encodedPath, roundTripPath, cancellationToken).ConfigureAwait(false);
        var roundTripRoot = JsonSupport.ReadObject(roundTripPath);
        var resultSummary = TrinketSaveEditor.Summarize(roundTripRoot);
        var roundTripCopies = TrinketSaveEditor.CountCopies(roundTripRoot, trinket.Id);
        if (roundTripCopies != preview.ResultingCopies ||
            resultSummary != expectedSummary ||
            !JsonNode.DeepEquals(updatedRoot, roundTripRoot))
        {
            throw new InvalidDataException(
                $"DSON roundtrip validation failed for '{trinket.Id}': " +
                $"expectedCopies={preview.ResultingCopies}, actualCopies={roundTripCopies}, " +
                $"fullDocumentMatch={JsonNode.DeepEquals(updatedRoot, roundTripRoot)}.");
        }

        if (sourceWasDson && !RevisionMatches(sourceCopy, encodedPath))
        {
            throw new InvalidDataException("Encoded save did not preserve the original DSON revision bytes.");
        }

        var prepared = new PreparedTrinketEdit(
            sessionId,
            profile,
            trinket,
            preview,
            new PreparedTrinketContentGuard(
                activeContent.SourceGameSha256,
                activeContent.Sources.ToArray(),
                currentStorage.MaxSlots,
                currentStorage.Source,
                currentStorage.SourcePath,
                currentStorage.SourceSha256,
                currentTrinket.SourcePath,
                currentTrinketSourceSha256,
                manifestFingerprints) { Resolution = activeContent.Resolution },
            originalSummary,
            resultSummary,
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

    public async Task<SaveCommitResult> CommitAsync(
        PreparedTrinketEdit prepared,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        cancellationToken.ThrowIfCancellationRequested();
        var guard = prepared.ContentGuard;
        await Task.CompletedTask.ConfigureAwait(false);
        return CommitInventory(prepared.Profile, prepared.SessionId, "add-trinket", new
        {
            prepared.Trinket.Id,
            prepared.Preview.RequestedCopies
        }, prepared.Profile.EstateSavePath, prepared.EncodedPath,
            prepared.OriginalSha256, prepared.EncodedSha256, guard.ManifestFingerprints,
            [guard.StorageSourcePath, guard.TrinketSourcePath], () => ValidateTrinketContentGuard(prepared));
    }

    private static void ValidateTrinketContentGuard(PreparedTrinketEdit prepared)
    {
        ActiveContentResolver.ValidateSourceBindings(prepared.ContentGuard.Resolution, prepared.ContentGuard.Sources,
            out var sourceIssues);
        var gameSavePath = Path.Combine(prepared.Profile.ProfileDirectory, "persist.game.json");
        if (!File.Exists(gameSavePath) ||
            !ComputeSha256(gameSavePath).Equals(
                prepared.ContentGuard.SourceGameSha256,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The active Mod/DLC configuration changed after preview; prepare a new preview.");
        }

        ValidateManifestFingerprints(
            prepared.ContentGuard.ManifestFingerprints,
            "after preview; prepare a new preview");

        var currentSnapshot = new ActiveContentSnapshot(
            prepared.Profile,
            string.Empty,
            prepared.ContentGuard.Sources,
            sourceIssues,
            string.Empty,
            string.Empty,
            0,
            prepared.ContentGuard.SourceGameSha256) { Resolution = prepared.ContentGuard.Resolution };
        var currentCatalog = TrinketCatalog.Load(currentSnapshot);
        var currentStorage = currentCatalog.Storage;
        if (currentStorage is null ||
            currentStorage.MaxSlots != prepared.ContentGuard.StorageCapacity ||
            !currentStorage.Source.Equals(prepared.ContentGuard.StorageSource, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFullPath(currentStorage.SourcePath).Equals(
                Path.GetFullPath(prepared.ContentGuard.StorageSourcePath),
                StringComparison.OrdinalIgnoreCase) ||
            !currentStorage.SourceSha256.Equals(
                prepared.ContentGuard.StorageSourceSha256,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The active trinket storage configuration changed after preview; prepare a new preview.");
        }


        var currentTrinket = currentCatalog.Trinkets.SingleOrDefault(item =>
            item.Id.Equals(prepared.Trinket.Id, StringComparison.Ordinal));
        if (currentTrinket is not null) RequireVerifiedTrinket(currentTrinket, currentSnapshot);
        if (currentTrinket is null ||
            currentTrinket.SaveIdentityIssue.Length > 0 ||
            !TrinketDefinitionMatches(currentTrinket, prepared.Trinket) ||
            !Path.GetFullPath(currentTrinket.SourcePath).Equals(
                Path.GetFullPath(prepared.ContentGuard.TrinketSourcePath),
                StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(currentTrinket.SourcePath) ||
            !ComputeSha256(currentTrinket.SourcePath).Equals(
                prepared.ContentGuard.TrinketSourceSha256,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The selected trinket definition changed after preview; prepare a new preview.");
        }
    }

    private static void RequireVerifiedTrinket(TrinketDefinition trinket, ActiveContentSnapshot? content)
    {
        if (!trinket.HasProviderConflict) return;
        var sourceIssues = CatalogLogDiagnostics.FormatUnresolvedModSources(content?.Resolution is not null ? content.Issues : []);
        throw new InvalidOperationException(sourceIssues.Length > 0
            ? EditorText.Format("SaveEditService_Trinkets_UnresolvedMods", trinket.Id, sourceIssues)
            : EditorText.Format("SaveEditService_Trinkets_Unverified", trinket.Id));
    }

    private static bool StorageDefinitionMatches(
        TrinketStorageDefinition left,
        TrinketStorageDefinition right)
    {
        return left.MaxSlots == right.MaxSlots &&
               left.Source.Equals(right.Source, StringComparison.OrdinalIgnoreCase) &&
               Path.GetFullPath(left.SourcePath).Equals(
                   Path.GetFullPath(right.SourcePath),
                   StringComparison.OrdinalIgnoreCase) &&
               left.SourceSha256.Equals(right.SourceSha256, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TrinketDefinitionMatches(
        TrinketDefinition left,
        TrinketDefinition right)
    {
        return left.Id.Equals(right.Id, StringComparison.Ordinal) &&
               left.Rarity.Equals(right.Rarity, StringComparison.Ordinal) &&
               left.Limit == right.Limit &&
               left.Price == right.Price &&
               left.Source.Equals(right.Source, StringComparison.OrdinalIgnoreCase) &&
               Path.GetFullPath(left.SourcePath).Equals(
                   Path.GetFullPath(right.SourcePath),
                   StringComparison.OrdinalIgnoreCase) &&
               left.IsStateful == right.IsStateful &&
               left.StatefulFields.SequenceEqual(right.StatefulFields, StringComparer.OrdinalIgnoreCase) &&
               left.QuestUses == right.QuestUses &&
               left.TriggerLimit == right.TriggerLimit &&
               left.HasProviderConflict == right.HasProviderConflict &&
               left.AllSources.SequenceEqual(right.AllSources, StringComparer.OrdinalIgnoreCase) &&
               left.LocalizedName == right.LocalizedName;
    }
}
