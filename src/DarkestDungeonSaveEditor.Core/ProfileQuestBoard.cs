namespace DarkestDungeonSaveEditor.Core;

// Board rows, the quest picker and their resolved images must be published together.
internal sealed class ProfileQuestBoard
{
    internal sealed record Result(QuestBoardSnapshot? Board, QuestBoardEditCatalog? Catalog,
        QuestBoardSnapshotReader.ResourceCache? Resources, QuestBoardArtwork.State Artwork,
        bool Rebuilt, bool ContentChanged);

    private QuestBoardSnapshotReader.ResourceCache? _resources;
    internal QuestBoardArtwork.State Artwork { get; private set; } = QuestBoardArtwork.State.Empty;

    internal void Publish(Result result)
    {
        Artwork = result.Artwork;
        _resources = result.Resources;
    }

    internal Result Reuse(ProfileCatalogSnapshot prior) =>
        new(prior.QuestBoard, prior.QuestBoardCatalog, _resources, Artwork, false, false);

    internal async Task<Result> LoadAsync(ProfileCatalogFiles files, ProfileCatalogSnapshot? prior,
        bool contentChanged, CancellationToken token)
    {
        if (files.Scene != QuantityItemSaveContext.Town || files.Hashes["persist.quest.json"] is not { } questHash)
        {
            var removed = prior?.QuestBoard is not null;
            return new(null, null, null, QuestBoardArtwork.State.Empty, prior is null || removed,
                contentChanged || (removed && Artwork.Fingerprint != QuestBoardArtwork.State.Empty.Fingerprint));
        }
        if (!contentChanged && prior?.QuestBoard is { } previous && previous.SourceSha256 == questHash &&
            prior.FileHashes["persist.progression.json"] == files.Hashes["persist.progression.json"])
            return Reuse(prior);

        var resources = !contentChanged && _resources is not null ? _resources with { } : new QuestBoardSnapshotReader.ResourceCache();
        var board = await ReadBoardAsync(files, questHash, resources).ConfigureAwait(false);
        var cached = contentChanged ? null : prior?.QuestBoardCatalog;
        QuestBoardEditCatalog? catalog = cached ?? QuestBoardEditCatalog.Load(files.Content, resources);
        (board, catalog) = QuestBoardArtwork.Refresh(files.Content.Sources, board, catalog);
        var artwork = QuestBoardArtwork.CaptureResolved(board, catalog, token);
        // New artwork invalidates other pages too, but only a reused picker needs rebuilding.
        var artworkChanged = artwork.Fingerprint != Artwork.Fingerprint;
        if (cached is not null && artworkChanged)
        {
            catalog = QuestBoardEditCatalog.Load(files.Content, resources);
            (board, catalog) = QuestBoardArtwork.Refresh(files.Content.Sources, board, catalog);
            artwork = QuestBoardArtwork.CaptureResolved(board, catalog, token);
        }
        return new(board, catalog, resources, artwork, true, contentChanged || artworkChanged);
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
        return new(updated, catalog, resources, artwork, true, false);
    }

    private static async Task<QuestBoardSnapshot> ReadBoardAsync(ProfileCatalogFiles files, string questHash,
        QuestBoardSnapshotReader.ResourceCache resources) =>
        QuestBoardSnapshotReader.ReadData(files.Content, await files.ReadAsync("persist.quest.json").ConfigureAwait(false),
            questHash, files.Hashes["persist.progression.json"] is null ? null :
                await files.ReadAsync("persist.progression.json").ConfigureAwait(false), resources);
}
