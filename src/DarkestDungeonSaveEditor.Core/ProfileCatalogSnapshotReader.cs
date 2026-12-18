using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public sealed record ProfileCatalogSnapshot(
    ActiveContentSnapshot Content,
    string ConfigurationKey,
    QuantityItemCatalogResult QuantityItems,
    IReadOnlyDictionary<string, string?> FileHashes,
    DateTime ReadAtUtc)
{
    public string ContentFingerprint { get; init; } = string.Empty;
    public string QuestBoardArtworkFingerprint { get; init; } = string.Empty;
    public string BattleMapArtworkFingerprint { get; init; } = string.Empty;
    public IReadOnlyDictionary<string, string> BattleMapImagePaths { get; init; } = new Dictionary<string, string>();
    public QuestBoardSnapshot? QuestBoard { get; init; }
    public QuestBoardEditCatalog? QuestBoardCatalog { get; init; }

    // Both the reader and the UI recheck independently before publishing, even
    // if only one artwork group needs verification during a catalog build.
    public bool ResourcesMatch(bool checkDefinitions, bool checkBoard, bool checkMap, CancellationToken token)
    {
        using var independent = CatalogBuild.Suspend();
        var sources = Content.Sources;
        var manifests = checkDefinitions || (checkBoard && checkMap) ? new ModManifestBatch() : null;
        if (checkDefinitions && ContentFingerprint != ProfileCatalogContentFingerprint.Capture(sources, token, manifests!))
            return false;
        if (checkBoard && QuestBoardArtworkFingerprint != QuestBoardArtwork.Capture(sources, QuestBoard, QuestBoardCatalog, token, manifests))
            return false;
        return !checkMap || BattleMapArtworkFingerprint == BattleMapArtwork.CaptureResolved(
            BattleMapArtwork.Resolve(sources, [], manifests), token);
    }
}

/// <summary>One read-only, stable disk snapshot shared by the catalog pages.</summary>
public sealed partial class ProfileCatalogSnapshotReader
{
    public static IReadOnlyList<string> WatchedFileNames { get; } = Array.AsReadOnly(new[]
    {
        "persist.game.json", "persist.estate.json", "persist.roster.json", "persist.town.json",
        "persist.upgrades.json", "persist.raid.json", "persist.map.json",
        "persist.town_event.json", "persist.campaign_log.json", "persist.quest.json", "persist.progression.json"
    });

    private readonly SaveProfile _profile;
    private readonly DsonSaveCodec _codec;
    private readonly string _gameDirectory;
    private readonly string? _workshopDirectory;
    private readonly string? _localModDirectory;
    private readonly string _workspace;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ActiveContentSnapshot _content;
    private string _configurationKey;
    private string _contentFingerprint;
    private Dictionary<QuantityItemSaveContext, QuantityItemCatalogResult> _quantityCache;
    private QuestBoardArtwork.State _questBoardArtwork = QuestBoardArtwork.State.Empty;
    private QuestBoardSnapshotReader.ResourceCache? _questBoardResources;
    private ProfileCatalogSnapshot? _lastSnapshot;
    private int _slot;

    public ProfileCatalogSnapshotReader(
        ActiveContentSnapshot initialContent,
        QuantityItemCatalogResult initialItems,
        DsonSaveCodec codec,
        string gameDirectory,
        string? workshopDirectory,
        string? localModDirectory,
        string? workspaceRoot = null,
        string? initialContentFingerprint = null)
    {
        ActiveContentResolver.RequireResolvedModSources(initialContent);
        _content = initialContent;
        _profile = initialContent.Profile;
        _codec = codec;
        _gameDirectory = gameDirectory;
        _workshopDirectory = workshopDirectory;
        _localModDirectory = localModDirectory;
        _configurationKey = ProfileContentConfiguration.GetKey(JsonSupport.ReadObject(initialContent.DecodedGamePath));
        _contentFingerprint = initialContentFingerprint ?? ProfileCatalogContentFingerprint.Capture(initialContent.Sources);
        _quantityCache = new() { [initialItems.SaveContext] = initialItems };
        _workspace = Path.Combine(workspaceRoot ?? SaveEditorLocations.CreateDefault().WorkspaceDirectory,
            "profile_sync", Guid.NewGuid().ToString("N"));
    }

    public async Task<ProfileCatalogSnapshot> ReadAsync(CancellationToken cancellationToken = default, bool refreshContent = false)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var before = CaptureHashes(_content.Profile);
            if (!refreshContent && _lastSnapshot is not null && HashesEqual(before, _lastSnapshot.FileHashes))
            {
                return _lastSnapshot with { ReadAtUtc = DateTime.UtcNow };
            }

            RequireHash(before, "persist.game.json");
            RequireHash(before, "persist.estate.json");
            RequireHash(before, "persist.roster.json");
            RequireHash(before, "persist.town.json");
            RequireHash(before, "persist.upgrades.json");
            // Reuse two private scratch slots, not a new archive for every movement/save event.
            var nextSlot = 1 - _slot;
            var workspace = Path.Combine(_workspace, nextSlot.ToString());
            // Non-game refreshes can rotate the data slot while retaining the previous
            // decoded game file. Never delete that published cache for a speculative decode.
            var gameWorkspace = Path.GetFullPath(Path.Combine(workspace, "decoded", "persist.game.json"))
                .Equals(Path.GetFullPath(_content.DecodedGamePath), StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(_workspace, _slot.ToString()) : workspace;
            var gamePath = string.Equals(before["persist.game.json"], _content.SourceGameSha256,
                StringComparison.OrdinalIgnoreCase)
                ? _content.DecodedGamePath
                : await DecodeCopyAsync(gameWorkspace, "persist.game.json", before, cancellationToken).ConfigureAwait(false);
            var key = ProfileContentConfiguration.GetKey(JsonSupport.ReadObject(gamePath));
            var profile = RaidSaveLocation.FromGame(_profile.ProfileDirectory, JsonSupport.ReadObject(gamePath)).Bind(_profile);
            var routedHashes = CaptureHashes(profile);
            if (routedHashes["persist.game.json"] != before["persist.game.json"])
                throw new IOException(EditorText.Get("ProfileCatalogSnapshotReader_001"));
            before = routedHashes;
            var content = _content with
            {
                Profile = profile,
                WorkspaceDirectory = workspace,
                DecodedGamePath = gamePath,
                SourceGameSha256 = before["persist.game.json"]!
            };
            var scene = QuantityItemSaveScene.Read(content).Context;
            // Save-only quantity refreshes retain their definitions. Rebuilding a
            // town board also opens artwork, so check content before accepting any
            // newly discovered resource changes into that shared snapshot.
            var boardSaveChanged = scene == QuantityItemSaveContext.Town && _lastSnapshot is not null &&
                new[] { "persist.quest.json", "persist.progression.json" }
                    .Any(name => before[name] != _lastSnapshot.FileHashes[name]);
            var checkContent = refreshContent || _lastSnapshot is null ||
                key != _configurationKey || !_quantityCache.ContainsKey(scene) || boardSaveChanged;
            content = checkContent
                ? ActiveContentResolver.ResolveDecoded(profile, _gameDirectory, _workshopDirectory,
                    _localModDirectory, workspace, gamePath, before["persist.game.json"]!, cancellationToken)
                : content;
            ActiveContentResolver.RequireResolvedModSources(content);
            using var buildScope = CatalogBuild.BeginIfNeeded();
            var manifests = checkContent ? CatalogBuild.Current!.StartCheck() : null;
            var contentFingerprint = manifests is not null
                ? ProfileCatalogContentFingerprint.Capture(content.Sources, cancellationToken, manifests)
                : _contentFingerprint;
            var definitionsChanged = _lastSnapshot is null || key != _configurationKey || contentFingerprint != _contentFingerprint;
            var artworkChanged = checkContent && !definitionsChanged && _lastSnapshot is not null &&
                QuestBoardArtwork.Capture(content.Sources, _lastSnapshot.QuestBoard, _lastSnapshot.QuestBoardCatalog, cancellationToken, manifests)
                    != _lastSnapshot.QuestBoardArtworkFingerprint;
            var mapImages = checkContent ? BattleMapArtwork.Resolve(content.Sources, [], manifests) : _lastSnapshot!.BattleMapImagePaths;
            var mapArtworkFingerprint = checkContent ? BattleMapArtwork.CaptureResolved(mapImages, cancellationToken)
                : _lastSnapshot!.BattleMapArtworkFingerprint;
            var mapArtworkChanged = _lastSnapshot is null || mapArtworkFingerprint != _lastSnapshot.BattleMapArtworkFingerprint;
            // Artwork-only refresh experiment (2026-11-03), intentionally disabled.
            // Preserve these alternatives for future performance work; the shipped
            // policy treats every detected resource change as a full content refresh.
            // var contentChanged = definitionsChanged;
            // if (!contentChanged && !artworkChanged && !mapArtworkChanged && _lastSnapshot is not null && HashesEqual(before, _lastSnapshot.FileHashes))
            var contentChanged = definitionsChanged || artworkChanged || mapArtworkChanged;
            if (!contentChanged && _lastSnapshot is not null && HashesEqual(before, _lastSnapshot.FileHashes))
            {
                if (!HashesEqual(before, CaptureHashes(profile)))
                    throw new IOException(EditorText.Get("MainWindow_ProfileSync_006"));
                return _lastSnapshot with { ReadAtUtc = DateTime.UtcNow };
            }
            if (scene == QuantityItemSaveContext.Raid)
            {
                RequireHash(before, "persist.raid.json");
                RequireHash(before, "persist.map.json");
            }
            var quantityFile = scene == QuantityItemSaveContext.Raid ? "persist.raid.json" : "persist.estate.json";
            // Hero/quirk context and the trinket warehouse have no live rows to rebuild, but
            // changed files must still decode successfully before calling the whole profile synced.
            foreach (var name in new[] { "persist.estate.json", "persist.roster.json", "persist.town.json", "persist.upgrades.json" })
            {
                if (name == quantityFile || (_lastSnapshot is not null && _lastSnapshot.FileHashes[name] == before[name]))
                    continue;
                var decodedContext = await DecodeCopyAsync(workspace, name, before, cancellationToken).ConfigureAwait(false);
                _ = JsonSupport.RequireObject(JsonSupport.ReadObject(decodedContext), "base_root");
            }
            QuestBoardSnapshot? questBoard = null;
            QuestBoardEditCatalog? questBoardCatalog = null;
            QuestBoardSnapshotReader.ResourceCache? boardResources = null;
            if (scene == QuantityItemSaveContext.Town && before["persist.quest.json"] is { } questHash)
            {
                boardResources = !contentChanged && _questBoardResources is { } previousResources
                    ? previousResources with { } : new();
                // Disabled experiment: also exclude artworkChanged here while
                // retaining unrelated definitions through definitionsChanged only.
                // questBoard = !contentChanged && !artworkChanged && _lastSnapshot?.QuestBoard is { } previousBoard &&
                questBoard = !contentChanged && _lastSnapshot?.QuestBoard is { } previousBoard &&
                    previousBoard.SourceSha256 == questHash && _lastSnapshot.FileHashes["persist.progression.json"] == before["persist.progression.json"] ? previousBoard :
                    QuestBoardSnapshotReader.ReadData(content, JsonSupport.ReadObject(await DecodeCopyAsync(workspace,
                        "persist.quest.json", before, cancellationToken, profile).ConfigureAwait(false)), questHash,
                        before["persist.progression.json"] is null ? null : JsonSupport.ReadObject(await DecodeCopyAsync(workspace,
                            "persist.progression.json", before, cancellationToken, profile).ConfigureAwait(false)), boardResources);
                questBoardCatalog = !contentChanged && _lastSnapshot?.QuestBoardCatalog is { } cachedBoardCatalog
                    ? cachedBoardCatalog : QuestBoardEditCatalog.Load(content, boardResources);
            }
            var artworkRebuilt = _lastSnapshot is null || !ReferenceEquals(questBoard, _lastSnapshot.QuestBoard) ||
                !ReferenceEquals(questBoardCatalog, _lastSnapshot.QuestBoardCatalog);
            if (artworkRebuilt && questBoard is not null)
                (questBoard, questBoardCatalog) = QuestBoardArtwork.Refresh(content.Sources, questBoard, questBoardCatalog);
            var artwork = artworkRebuilt
                ? QuestBoardArtwork.CaptureResolved(questBoard, questBoardCatalog, cancellationToken)
                : _questBoardArtwork;
            // A board rebuild can discover new image requests or a replacement
            // after the initial check. Do not publish that stamp while retaining
            // quantity/picker definitions under the disabled artwork-only policy.
            if (!contentChanged && artworkRebuilt && artwork.Fingerprint != _lastSnapshot!.QuestBoardArtworkFingerprint)
            {
                contentChanged = true;
                if (questBoard is not null)
                {
                    questBoardCatalog = QuestBoardEditCatalog.Load(content, boardResources);
                    (questBoard, questBoardCatalog) = QuestBoardArtwork.Refresh(content.Sources, questBoard, questBoardCatalog);
                    artwork = QuestBoardArtwork.CaptureResolved(questBoard, questBoardCatalog, cancellationToken);
                }
            }
            var cache = contentChanged ? new Dictionary<QuantityItemSaveContext, QuantityItemCatalogResult>()
                : new Dictionary<QuantityItemSaveContext, QuantityItemCatalogResult>(_quantityCache);
            QuantityItemCatalogResult quantities;
            if (cache.TryGetValue(scene, out var cached) && cached.SourceSaveSha256 == before[quantityFile])
            {
                quantities = cached;
            }
            else
            {
                var decoded = await DecodeCopyAsync(workspace, quantityFile, before, cancellationToken, profile).ConfigureAwait(false);
                var root = JsonSupport.ReadObject(decoded);
                quantities = cached is not null
                    ? QuantityItemCatalog.RefreshSavedAmounts(content, cached, root, before[quantityFile]!)
                    : scene == QuantityItemSaveContext.Raid
                        ? QuantityItemCatalog.LoadRaid(content, root, before[quantityFile]!)
                        : QuantityItemCatalog.Load(content, root, before[quantityFile]!);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!HashesEqual(before, CaptureHashes(profile)))
            {
                throw new IOException(EditorText.Get("MainWindow_ProfileSync_006"));
            }
            var candidate = new ProfileCatalogSnapshot(content, key, quantities, before, DateTime.UtcNow)
            {
                ContentFingerprint = contentFingerprint,
                QuestBoardArtworkFingerprint = artwork.Fingerprint,
                BattleMapArtworkFingerprint = mapArtworkFingerprint,
                BattleMapImagePaths = mapImages,
                QuestBoard = questBoard,
                QuestBoardCatalog = questBoardCatalog
            };
            if (!candidate.ResourcesMatch(contentChanged, artworkRebuilt, checkContent, cancellationToken))
                throw new IOException(EditorText.Get("MainWindow_ProfileSync_007"));
            if (checkContent)
                ActiveContentResolver.ValidateSourceBindings(content.Resolution, content.Sources, cancellationToken);
            cache[scene] = quantities;
            _quantityCache = cache;
            _questBoardArtwork = artwork;
            _questBoardResources = boardResources;
            _content = content;
            _configurationKey = key;
            _contentFingerprint = contentFingerprint;
            _slot = nextSlot;
            return _lastSnapshot = candidate with { ReadAtUtc = DateTime.UtcNow };
        }
        finally
        {
            _gate.Release();
        }
    }

    public static IReadOnlyDictionary<string, string?> CaptureHashes(SaveProfile profile) =>
        CaptureHashes(profile.ProfileDirectory, profile.RaidSaveRelativeDirectory);

    public static IReadOnlyDictionary<string, string?> CaptureHashes(string profileDirectory, string raidSaveRelativeDirectory = "")
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var location = new RaidSaveLocation(profileDirectory, raidSaveRelativeDirectory);
        result["raid_save"] = RaidSaveLocation.NormalizeRelative(raidSaveRelativeDirectory);
        foreach (var name in WatchedFileNames)
        {
            var path = location.GetPath(name);
            if (!File.Exists(path))
            {
                result[name] = null;
                continue;
            }
            using var stream = File.OpenRead(path);
            result[name] = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        // Changes to an inactive expedition must also invalidate an unchanged town snapshot.
        var retained = new List<string>();
        foreach (var other in ProfileSaveFiles.PersistentMaps(profileDirectory))
        {
            if (other.RelativeDirectory.Equals(result["raid_save"], StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var path in new[] { other.MapPath, other.RaidPath })
            {
                using var input = File.Exists(path) ? File.OpenRead(path) : null;
                retained.Add(Path.GetRelativePath(profileDirectory, path) + "|" +
                    (input is null ? "missing" : Convert.ToHexString(SHA256.HashData(input))));
            }
        }
        if (retained.Count != 0) result["retained_raids"] = string.Join('|', retained);
        return result;
    }

    public static bool HashesEqual(IReadOnlyDictionary<string, string?> left, IReadOnlyDictionary<string, string?> right) =>
        WatchedFileNames.All(name => string.Equals(left.GetValueOrDefault(name), right.GetValueOrDefault(name),
            StringComparison.OrdinalIgnoreCase)) &&
        left.GetValueOrDefault("retained_raids") == right.GetValueOrDefault("retained_raids") &&
        string.Equals(left.GetValueOrDefault("raid_save") ?? string.Empty, right.GetValueOrDefault("raid_save") ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);

    private static void RequireHash(IReadOnlyDictionary<string, string?> hashes, string name)
    {
        if (hashes.GetValueOrDefault(name) is null)
        {
            throw new IOException(EditorText.Format("ProfileCatalogSnapshotReader_002", name));
        }
    }

    private async Task<string> DecodeCopyAsync(string workspace, string name,
        IReadOnlyDictionary<string, string?> expected, CancellationToken cancellationToken, SaveProfile? profile = null)
    {
        var sourceDirectory = Path.Combine(workspace, "source");
        var decodedDirectory = Path.Combine(workspace, "decoded");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(decodedDirectory);
        var source = Path.Combine(sourceDirectory, name);
        var decoded = Path.Combine(decodedDirectory, name);
        File.Copy((profile ?? _profile).RaidLocation.GetPath(name), source, overwrite: true);
        using (var stream = File.OpenRead(source))
        {
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(expected[name], StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException(EditorText.Get("ProfileCatalogSnapshotReader_003"));
            }
        }
        File.Delete(decoded); // Only this reader's inactive, generated scratch file.
        await _codec.DecodeAsync(source, decoded, cancellationToken).ConfigureAwait(false);
        return decoded;
    }
}
