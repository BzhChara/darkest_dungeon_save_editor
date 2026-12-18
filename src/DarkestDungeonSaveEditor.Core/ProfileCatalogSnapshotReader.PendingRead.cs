namespace DarkestDungeonSaveEditor.Core;

public sealed partial class ProfileCatalogSnapshotReader
{
    public ProfileCatalogSnapshot? CurrentSnapshot => _lastSnapshot;
    public SaveProfile Profile => _content.Profile;

    public async Task<PendingRead> BeginReadAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        return new PendingRead(this);
    }

    // Keep the scratch slot and caches private until every participating page
    // has finished. Disposing an interrupted read leaves the published slot alone.
    public sealed class PendingRead : IDisposable
    {
        private ProfileCatalogSnapshotReader? _owner;
        private Inspection? _inspection;
        private CatalogBuild? _build;
        private Task<QuantityItemCatalogResult>? _itemsTask;
        private Task<ProfileQuestBoard.Result>? _boardTask;
        private ProfileCatalogSnapshot? _validated;

        internal PendingRead(ProfileCatalogSnapshotReader owner) => _owner = owner;
        private ProfileCatalogSnapshotReader Owner => _owner ?? throw new ObjectDisposedException(nameof(PendingRead));
        private Inspection Check => _inspection ?? throw new InvalidOperationException();
        public QuantityItemSaveContext Scene => Check.Scene;

        public async Task<ProfileCatalogState> InspectAsync(CatalogBuild build, bool refreshContent, CancellationToken token)
        {
            // Maintenance may have replaced the game file, map or bridge.
            if (_itemsTask is { IsCompleted: false } || _boardTask is { IsCompleted: false })
                throw new InvalidOperationException();
            _inspection = null;
            _validated = null;
            _itemsTask = null;
            _boardTask = null;
            _build = build;
            _inspection = await Owner.InspectAsync(build, refreshContent, token).ConfigureAwait(false);
            return _inspection.State;
        }

        public Task<QuantityItemCatalogResult> LoadQuantityItemsAsync(CancellationToken token)
        {
            var reader = Owner;
            var check = Check;
            if (_itemsTask is not null) return _itemsTask;
            if (check.State is ProfileCatalogSnapshot prior)
                return _itemsTask = Task.FromResult(prior.QuantityItems);

            using var scope = _build!.EnterRead();
            var files = reader.Files(check.State.Content, check.State.FileHashes, check.Scene, token);
            return _itemsTask = Task.Run(() => reader._quantityItems.LoadAsync(files, check.ContentChanged), token);
        }

        public Task LoadQuestBoardAsync(CancellationToken token)
        {
            var reader = Owner;
            var check = Check;
            if (_boardTask is not null) return _boardTask;
            if (check.State is ProfileCatalogSnapshot prior)
                return _boardTask = Task.FromResult(reader._questBoard.Reuse(prior));
            if (check.Board is not null) return _boardTask = Task.FromResult(check.Board);

            using var scope = _build!.EnterRead();
            var files = reader.Files(check.State.Content, check.State.FileHashes, check.Scene, token);
            return _boardTask = Task.Run(() => reader._questBoard.LoadAsync(files, reader._lastSnapshot,
                check.ContentChanged, token), token);
        }

        // Standalone callers need both results. The window joins each job with the other four pages.
        public async Task<QuantityItemCatalogResult> BuildAsync(CancellationToken token)
        {
            var items = LoadQuantityItemsAsync(token);
            await Task.WhenAll(items, LoadQuestBoardAsync(token)).ConfigureAwait(false);
            return await items.ConfigureAwait(false);
        }

        public void Validate(CancellationToken token, bool checkDefinitions = false,
            bool checkBoard = false, bool checkMap = false)
        {
            _validated = null;
            var reader = Owner;
            var check = Check;
            token.ThrowIfCancellationRequested();
            if (_itemsTask is not { IsCompletedSuccessfully: true } || _boardTask is not { IsCompletedSuccessfully: true })
                throw new InvalidOperationException();
            var board = _boardTask.Result;
            var state = check.State;
            var candidate = state as ProfileCatalogSnapshot ??
                new ProfileCatalogSnapshot(state.Content, state.ConfigurationKey, _itemsTask.Result, state.FileHashes, state.ReadAtUtc)
                {
                    ContentFingerprint = state.ContentFingerprint,
                    QuestBoardArtworkFingerprint = board.Artwork.Fingerprint,
                    BattleMapArtworkFingerprint = state.BattleMapArtworkFingerprint,
                    BattleMapImagePaths = state.BattleMapImagePaths,
                    QuestBoard = board.Board,
                    QuestBoardCatalog = board.Catalog
                };
            if (!HashesEqual(candidate.FileHashes, CaptureHashes(candidate.Content.Profile)))
                throw new IOException(EditorText.Get("MainWindow_ProfileSync_006"));
            // A new scene may need its first catalog even with unchanged Mod sources.
            checkDefinitions |= check.ContentChanged || !reader._quantityItems.HasScene(check.Scene) ||
                (candidate.QuestBoardCatalog is not null && !ReferenceEquals(candidate.QuestBoardCatalog, reader._lastSnapshot?.QuestBoardCatalog));
            if (!candidate.ResourcesMatch(checkDefinitions, board.Rebuilt || checkBoard,
                    check.CheckContent || checkMap, token))
                throw new IOException(EditorText.Get("MainWindow_ProfileSync_007"));
            if (check.CheckContent || checkDefinitions)
                ActiveContentResolver.ValidateSourceBindings(candidate.Content.Resolution, candidate.Content.Sources, token);
            token.ThrowIfCancellationRequested();
            _validated = candidate;
        }

        // No I/O here. The dispatcher can still discard a validated read if
        // the game launched, the user switched profiles or the window closed.
        public ProfileCatalogSnapshot Commit(CancellationToken token)
        {
            var reader = Owner;
            var check = Check;
            token.ThrowIfCancellationRequested();
            var candidate = _validated ?? throw new InvalidOperationException();
            _validated = null;
            _inspection = null;
            if (check.State is ProfileCatalogSnapshot) return candidate;

            reader._quantityItems.Publish(candidate.QuantityItems, check.ContentChanged);
            reader._questBoard.Publish(_boardTask!.Result);
            reader._content = candidate.Content;
            reader._configurationKey = candidate.ConfigurationKey;
            reader._contentFingerprint = candidate.ContentFingerprint;
            reader._slot = 1 - reader._slot;
            return reader._lastSnapshot = candidate with { ReadAtUtc = DateTime.UtcNow };
        }

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?._gate.Release();
    }
}
