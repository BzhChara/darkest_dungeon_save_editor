using System.Collections.Concurrent;

namespace DarkestDungeonSaveEditor.Core;

/// <summary>Only Mod manifests and localization tables are shared across jobs in one build.</summary>
public sealed class CatalogBuild
{
    // Nested discovery helpers and Task.Run workers inherit the calling read.
    // Never attach the batch to a saved snapshot, a source or an edit guard.
    private static readonly AsyncLocal<CatalogBuild?> Active = new();
    private readonly FileCache<string[]> _lines = new();
    private ModManifestBatch? _checked;
    internal FileCache<ContentLocalizationCatalog.XmlTable> XmlText { get; } = new();
    internal FileCache<CompiledLocalizationTable> CompiledText { get; } = new();

    internal static CatalogBuild? Current => Active.Value;
    internal static IDisposable? BeginIfNeeded() => Current is null ? new Scope(new CatalogBuild()) : null;
    internal IDisposable EnterRead() => new Scope(this);
    internal static IDisposable? Suspend() => Current is null ? null : new Scope(null);

    // Only named catalog operations can use the batch. A caller must not be able
    // to wrap a write guard in a cached manifest read.
    public Task<ProfileCatalogSnapshot> ReadProfileAsync(ProfileCatalogSnapshotReader reader,
        CancellationToken token = default, bool refreshContent = false) =>
        ReadAsync(() => reader.ReadAsync(token, refreshContent));

    public Task<QuantityItemCatalogResult> LoadQuantityItemsAsync(ActiveContentSnapshot content,
        DsonSaveCodec codec, CancellationToken token = default) =>
        ReadAsync(() => QuantityItemCatalog.LoadAsync(content, codec, token));

    public TrinketCatalogResult LoadTrinkets(ActiveContentSnapshot content) =>
        Read(() => TrinketCatalog.Load(content));

    public TownEventCatalogResult LoadTownEvents(ActiveContentSnapshot content) =>
        Read(() => TownEventCatalog.Load(content));

    public HeroClassCatalogResult LoadHeroes(ActiveContentSnapshot content) =>
        Read(() => HeroClassCatalog.Load(content));

    public IReadOnlyDictionary<string, string> ResolveMapArtwork(ActiveContentSnapshot content, List<string> issues) =>
        Read(() => BattleMapArtwork.Resolve(content, issues));

    public BattleEncounterCatalogResult LoadEncounters(ActiveContentSnapshot content, BattleMapSnapshot snapshot) =>
        Read(() => BattleEncounterCatalog.Load(content, snapshot));

    public BattleRoomAttachmentCatalogResult LoadRoomAttachments(ActiveContentSnapshot content, string? dungeonId, int? difficulty) =>
        Read(() => BattleRoomAttachmentCatalog.Load(content, dungeonId, difficulty));

    private T Read<T>(Func<T> load)
    {
        using var scope = new Scope(this);
        return load();
    }

    private async Task<T> ReadAsync<T>(Func<Task<T>> load)
    {
        using var scope = new Scope(this);
        return await load().ConfigureAwait(false);
    }

    public string CaptureFingerprint(IReadOnlyList<ActiveContentSource> sources, CancellationToken token = default) =>
        ProfileCatalogContentFingerprint.Capture(sources, token, StartCheck());

    internal ModManifestBatch StartCheck()
    {
        _lines.Clear();
        XmlText.Clear();
        CompiledText.Clear();
        return _checked = new ModManifestBatch();
    }

    internal ParsedModManifest? CheckedManifest(string path) => _checked?.Find(path);

    // Standalone catalog loads do not run the broad fingerprint check. Keep their
    // original per-query validation, including line numbers for malformed paths.
    internal IEnumerable<string> Lines(string path) =>
        CheckedManifest(path)?.Entries.Select(entry => entry.RawLine)
        ?? _lines.Read(path, File.ReadAllLines);

    internal sealed class FileCache<T>
    {
        private readonly ConcurrentDictionary<string, Lazy<T>> _files = new(StringComparer.OrdinalIgnoreCase);

        internal T Read(string path, Func<string, T> parse) =>
            _files.GetOrAdd(Path.GetFullPath(path), static (file, load) =>
                new Lazy<T>(() => load(file)), parse).Value;

        internal void Clear() => _files.Clear();
    }

    private sealed class Scope : IDisposable
    {
        private readonly CatalogBuild? _previous = Current;
        public Scope(CatalogBuild? build) => Active.Value = build;
        public void Dispose() => Active.Value = _previous;
    }
}
