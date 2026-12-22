using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public sealed partial class SaveEditService
{
    public Task<PreparedTrinketEdit> PrepareTrinketEditAsync(
        SaveProfile profile, TrinketDefinition trinket, int copies, TrinketStorageDefinition? expectedStorage,
        ActiveContentSnapshot? activeContent, CancellationToken cancellationToken = default) =>
        PrepareTrinketsAsync(profile, [trinket], copies, expectedStorage, activeContent, cancellationToken);

    public async Task<PreparedTrinketEdit> PrepareTrinketsAsync(
        SaveProfile profile, IReadOnlyList<TrinketDefinition> selection, int copies, TrinketStorageDefinition? expectedStorage,
        ActiveContentSnapshot? activeContent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var trinkets = selection.ToArray();
        if (trinkets.Length == 0) throw new InvalidOperationException(EditorText.Get("MainWindow_EditWorkflow_012"));
        ValidateProfile(profile);
        var ids = new HashSet<uint>();
        foreach (var trinket in trinkets)
        {
            ArgumentNullException.ThrowIfNull(trinket);
            NativeInventoryIdentity.RequireWritable(trinket.SaveIdentityIssue);
            RequireVerifiedTrinket(trinket, activeContent);
            if (!ids.Add(NativeResourceIdentity.HashCString(trinket.Id)))
                throw new InvalidOperationException(EditorText.Format("MultiSelection_Duplicate", trinket.Id));
        }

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
        var (currentCatalog, manifestFingerprints) = ReadCatalogInputs(activeContent, TrinketCatalog.Load);
        ValidateManifestFingerprints(manifestFingerprints, "after the catalog was loaded; reload the content catalog");
        var currentStorage = currentCatalog.Storage
            ?? throw new InvalidOperationException(
                "The active trinket storage capacity could not be resolved; preview and commit are disabled.");
        if (!StorageDefinitionMatches(currentStorage, expectedStorage))
        {
            throw new InvalidOperationException(
                "The active trinket storage configuration changed after the catalog was loaded; reload the content catalog.");
        }

        ValidateTrinketDefinitions(trinkets, currentCatalog.Trinkets, activeContent,
            "after the catalog was loaded; reload the content catalog");
        var definitionFiles = CaptureDefinitionFiles(trinkets.Select(trinket => trinket.SourcePath));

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
        var updatedRoot = JsonSupport.ReadObject(decodedPath);
        var originalSummary = TrinketSaveEditor.Summarize(updatedRoot, currentStorage.MaxSlots);
        var changes = TrinketSaveEditor.AddCopiesInPlace(updatedRoot, trinkets, copies, currentStorage.MaxSlots);
        var expectedSummary = TrinketSaveEditor.Summarize(updatedRoot, currentStorage.MaxSlots);
        JsonSupport.WriteObject(proposedPath, updatedRoot);

        await _codec.EncodeAsync(proposedPath, encodedPath, sourceCopy, cancellationToken).ConfigureAwait(false);
        await _codec.DecodeAsync(encodedPath, roundTripPath, cancellationToken).ConfigureAwait(false);
        var roundTripRoot = JsonSupport.ReadObject(roundTripPath);
        var resultSummary = TrinketSaveEditor.Summarize(roundTripRoot, currentStorage.MaxSlots);
        var counts = TrinketSaveEditor.CountHeldCopies(roundTripRoot, currentStorage.MaxSlots);
        foreach (var change in changes)
        {
            var id = change.Trinket.Id;
            if (counts.GetValueOrDefault(NativeResourceIdentity.HashCString(id)) != change.Preview.ResultingCopies)
                throw new InvalidDataException($"DSON roundtrip validation failed for '{id}'.");
        }
        if (resultSummary != expectedSummary || !JsonNode.DeepEquals(updatedRoot, roundTripRoot))
            throw new InvalidDataException("DSON roundtrip validation failed for the prepared trinket storage.");

        if (sourceWasDson && !RevisionMatches(sourceCopy, encodedPath))
        {
            throw new InvalidDataException("Encoded save did not preserve the original DSON revision bytes.");
        }

        var prepared = new PreparedTrinketEdit(
            sessionId,
            profile,
            changes,
            new PreparedTrinketContentGuard(
                activeContent.SourceGameSha256,
                activeContent.Sources.ToArray(),
                currentStorage.MaxSlots,
                currentStorage.Source,
                currentStorage.SourcePath,
                currentStorage.SourceSha256,
                definitionFiles,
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

    public Task<SaveCommitResult> CommitAsync(
        PreparedTrinketEdit prepared,
        CancellationToken cancellationToken = default) => CommitAsTask(() =>
    {
        ArgumentNullException.ThrowIfNull(prepared);
        cancellationToken.ThrowIfCancellationRequested();
        var guard = prepared.ContentGuard;
        var details = prepared.Changes.Select(c => new { c.Trinket.Id, c.Preview.RequestedCopies }).ToArray();
        return CommitSingleFile(prepared.Profile, prepared.SessionId, "add-trinket",
            details.Length == 1 ? details[0] : new { trinkets = details },
            prepared.Profile.EstateSavePath, prepared.EncodedPath,
            prepared.OriginalSha256, prepared.EncodedSha256, guard.ManifestFingerprints,
            guard.DefinitionFiles.Select(file => file.Path).Append(guard.StorageSourcePath),
            () => ValidateTrinketContentGuard(prepared));
    });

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

        var currentSnapshot = new ActiveContentSnapshot(
            prepared.Profile,
            string.Empty,
            prepared.ContentGuard.Sources,
            sourceIssues,
            string.Empty,
            string.Empty,
            0,
            prepared.ContentGuard.SourceGameSha256) { Resolution = prepared.ContentGuard.Resolution };
        var (currentCatalog, _) = ReadCatalogInputs(currentSnapshot, TrinketCatalog.Load,
            prepared.ContentGuard.ManifestFingerprints);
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


        ValidateTrinketDefinitions(prepared.Changes.Select(c => c.Trinket), currentCatalog.Trinkets,
            currentSnapshot, "after preview; prepare a new preview");
        ValidateDefinitionFiles(prepared.ContentGuard.DefinitionFiles, "trinket");
    }

    private static void ValidateTrinketDefinitions(IEnumerable<TrinketDefinition> selected,
        IEnumerable<TrinketDefinition> definitions, ActiveContentSnapshot content, string context)
    {
        var byId = definitions.ToLookup(t => t.Id, StringComparer.Ordinal);
        foreach (var trinket in selected)
        {
            var current = byId[trinket.Id].SingleOrDefault();
            if (current is not null) RequireVerifiedTrinket(current, content);
            if (current is null || current.SaveIdentityIssue.Length > 0 || !TrinketDefinitionMatches(current, trinket))
                throw new InvalidOperationException($"The selected trinket definition changed {context}. {trinket.Id}");
        }
    }

    private static void RequireVerifiedTrinket(TrinketDefinition trinket, ActiveContentSnapshot? content)
    {
        if (!trinket.HasProviderConflict) return;
        var sourceIssues = CatalogLogDiagnostics.FormatUnresolvedSources(content?.Resolution is not null ? content.Issues : []);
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
