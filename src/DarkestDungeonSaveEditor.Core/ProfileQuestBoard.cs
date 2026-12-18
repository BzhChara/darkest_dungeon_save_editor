namespace DarkestDungeonSaveEditor.Core;

// Board rows, the quest picker and their resolved images must be published together.
internal sealed class ProfileQuestBoard
{
    internal sealed record Result(QuestBoardSnapshot? Board, QuestBoardEditCatalog? Catalog,
        QuestBoardSnapshotReader.ResourceCache? Resources, QuestBoardArtwork.State Artwork,
        bool Refreshed = false, bool ReadDefinitions = false, bool ArtworkChanged = false);

    private QuestBoardSnapshotReader.ResourceCache? _resources;
    internal QuestBoardArtwork.State Artwork { get; private set; } = QuestBoardArtwork.State.Empty;

    internal void Publish(Result result)
    {
        Artwork = result.Artwork;
        _resources = result.Resources;
    }

    internal Result Reuse(ProfileCatalogSnapshot prior) =>
        new(prior.QuestBoard, prior.QuestBoardCatalog, _resources, Artwork);

    internal async Task<Result> LoadAsync(ProfileCatalogFiles files, ProfileCatalogSnapshot? prior,
        bool contentChanged, CancellationToken token)
    {
        if (files.Scene != QuantityItemSaveContext.Town || files.Hashes["persist.quest.json"] is not { } questHash)
        {
            var removed = prior?.QuestBoard is not null;
            return new(null, null, null, QuestBoardArtwork.State.Empty, Refreshed: removed,
                ArtworkChanged: removed && Artwork.Fingerprint != QuestBoardArtwork.State.Empty.Fingerprint);
        }
        if (!contentChanged && prior?.QuestBoard is { } previous && previous.SourceSha256 == questHash &&
            prior.FileHashes["persist.progression.json"] == files.Hashes["persist.progression.json"])
            return Reuse(prior);

        var resources = !contentChanged && _resources is not null
            ? _resources with { Extended = false } : new QuestBoardSnapshotReader.ResourceCache();
        var board = await ReadBoardAsync(files, questHash, resources).ConfigureAwait(false);
        // Inspection already verified the previous image set. Rebind saved rows without
        // reopening those files or recreating picker templates when the requests match.
        if (!contentChanged && prior?.QuestBoardCatalog is { } cached &&
            QuestBoardArtwork.TryBindExisting(board, cached, Artwork, out _) is { } bound)
            return new(bound, cached, resources, Artwork, Refreshed: true, ReadDefinitions: resources.Extended);

        QuestBoardEditCatalog? catalog = QuestBoardEditCatalog.Load(files.Content, resources);
        (board, catalog) = QuestBoardArtwork.Refresh(files.Content.Sources, board, catalog);
        var artwork = QuestBoardArtwork.CaptureResolved(board, catalog, token);
        return new(board, catalog, resources, artwork, Refreshed: true, ReadDefinitions: true,
            ArtworkChanged: artwork.Fingerprint != Artwork.Fingerprint);
    }

    internal async Task<Result?> RefreshCommittedAsync(ProfileCatalogFiles files,
        ProfileCatalogSnapshot prior, CancellationToken token)
    {
        if (files.Hashes["persist.quest.json"] is not { } questHash || prior.QuestBoardCatalog is not { } picker ||
            _resources is null) return null;
        var resources = _resources with { };
        var board = await ReadBoardAsync(files, questHash, resources).ConfigureAwait(false);
        // Discard tentative lookups when a locked provider prevented a reliable answer.
        if (resources.ReadBlocked) return null;
        var (updated, catalog, artwork) = QuestBoardArtwork.RefreshCommitted(
            files.Content.Sources, board, picker, Artwork, token);
        return new(updated, catalog, resources, artwork, Refreshed: true);
    }

    private static async Task<QuestBoardSnapshot> ReadBoardAsync(ProfileCatalogFiles files, string questHash,
        QuestBoardSnapshotReader.ResourceCache resources) =>
        QuestBoardSnapshotReader.ReadData(files.Content, await files.ReadAsync("persist.quest.json").ConfigureAwait(false),
            questHash, files.Hashes["persist.progression.json"] is null ? null :
                await files.ReadAsync("persist.progression.json").ConfigureAwait(false), resources);
}
