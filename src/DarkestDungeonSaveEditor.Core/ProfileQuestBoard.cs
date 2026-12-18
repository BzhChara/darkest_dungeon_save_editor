namespace DarkestDungeonSaveEditor.Core;

// Board rows, the quest picker and their resolved images must be published together.
internal sealed class ProfileQuestBoard
{
    internal sealed record Result(QuestBoardSnapshot? Board, QuestBoardEditCatalog? Catalog,
        QuestBoardSnapshotReader.ResourceCache? Resources, QuestBoardArtwork.State Artwork,
        bool Refreshed = false, bool ReadDefinitions = false, bool ArtworkChanged = false);

    private QuestBoardSnapshotReader.ResourceCache? _resources;
    private QuestBoardArtwork.State _townArtwork = QuestBoardArtwork.State.Empty;

    internal void Publish(Result result, QuantityItemSaveContext scene)
    {
        // Even a full refresh in a raid has no board. Keep the last visible bindings
        // until the next town publication, without retaining its rows or templates.
        if (scene == QuantityItemSaveContext.Town) _townArtwork = result.Artwork;
        _resources = result.Resources;
    }

    internal Result Reuse(ProfileCatalogSnapshot prior) =>
        new(prior.QuestBoard, prior.QuestBoardCatalog, _resources,
            prior.QuestBoard is null ? QuestBoardArtwork.State.Empty : _townArtwork);

    internal async Task<Result> LoadAsync(ProfileCatalogFiles files, ProfileCatalogSnapshot? prior,
        bool contentChanged, CancellationToken token)
    {
        if (files.Scene != QuantityItemSaveContext.Town || files.Hashes["persist.quest.json"] is not { } questHash)
        {
            var removed = prior?.QuestBoard is not null;
            return new(null, null, null, QuestBoardArtwork.State.Empty, Refreshed: removed,
                ArtworkChanged: removed && files.Scene == QuantityItemSaveContext.Town);
        }
        if (!contentChanged && prior?.QuestBoard is { } previous && previous.SourceSha256 == questHash &&
            prior.FileHashes["persist.progression.json"] == files.Hashes["persist.progression.json"])
            return Reuse(prior);

        var resources = !contentChanged && _resources is not null
            ? _resources with { Extended = false } : new QuestBoardSnapshotReader.ResourceCache();
        var rewards = new QuestTrinketDefinitions(files.Content);
        var board = await ReadBoardAsync(files, questHash, resources, rewards).ConfigureAwait(false);
        // The saved rows determine which images are needed, not the available templates.
        var catalog = contentChanged ? null : prior?.QuestBoardCatalog;
        if (catalog is not null && QuestBoardArtwork.TryBindExisting(board, catalog, _townArtwork, out _) is { } bound)
            return new(bound, catalog, resources, _townArtwork, Refreshed: true, ReadDefinitions: resources.Extended);

        // A different set of requested images can still use the same definitions.
        var readDefinitions = catalog is null || resources.Extended;
        catalog ??= QuestBoardEditCatalog.Load(files.Content, resources, rewards);
        (board, catalog) = QuestBoardArtwork.Refresh(files.Content.Sources, board, catalog);
        var artwork = QuestBoardArtwork.CaptureResolved(board, catalog, token);
        // Restoring a missing quest file in town still requires a full refresh.
        // For two visible boards, compare only the images requested by both.
        var restored = prior is { QuantityItems.SaveContext: QuantityItemSaveContext.Town, QuestBoard: null };
        var artworkChanged = restored || artwork.Images.Any(pair =>
            _townArtwork.Images.TryGetValue(pair.Key, out var old) && old != pair.Value);
        return new(board, catalog, resources, artwork, Refreshed: true, ReadDefinitions: readDefinitions,
            ArtworkChanged: artworkChanged);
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
            files.Content.Sources, board, picker, _townArtwork, token);
        return new(updated, catalog, resources, artwork, Refreshed: true);
    }

    private static async Task<QuestBoardSnapshot> ReadBoardAsync(ProfileCatalogFiles files, string questHash,
        QuestBoardSnapshotReader.ResourceCache resources, QuestTrinketDefinitions? rewards = null) =>
        QuestBoardSnapshotReader.ReadData(files.Content, await files.ReadAsync("persist.quest.json").ConfigureAwait(false),
            questHash, files.Hashes["persist.progression.json"] is null ? null :
            await files.ReadAsync("persist.progression.json").ConfigureAwait(false), resources, rewards);
}
