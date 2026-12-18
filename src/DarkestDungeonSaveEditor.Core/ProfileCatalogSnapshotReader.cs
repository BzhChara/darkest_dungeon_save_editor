using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public record ProfileCatalogState(
    ActiveContentSnapshot Content,
    string ConfigurationKey,
    IReadOnlyDictionary<string, string?> FileHashes,
    DateTime ReadAtUtc)
{
    public string ContentFingerprint { get; init; } = string.Empty;
    public string QuestBoardArtworkFingerprint { get; init; } = string.Empty;
    public string BattleMapArtworkFingerprint { get; init; } = string.Empty;
    public IReadOnlyDictionary<string, string> BattleMapImagePaths { get; init; } = new Dictionary<string, string>();
}

public sealed record ProfileCatalogSnapshot(
    ActiveContentSnapshot Content,
    string ConfigurationKey,
    QuantityItemCatalogResult QuantityItems,
    IReadOnlyDictionary<string, string?> FileHashes,
    DateTime ReadAtUtc) : ProfileCatalogState(Content, ConfigurationKey, FileHashes, ReadAtUtc)
{
    public QuestBoardSnapshot? QuestBoard { get; init; }
    public QuestBoardEditCatalog? QuestBoardCatalog { get; init; }

    // The publication check must always read fresh manifests, even when the
    // catalog builders shared the first pass.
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

// A module reads only its own documents, through the same routed and hash-checked decoder.
internal sealed record ProfileCatalogFiles(ActiveContentSnapshot Content, IReadOnlyDictionary<string, string?> Hashes,
    QuantityItemSaveContext Scene, Func<string, Task<JsonObject>> ReadAsync);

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
    private readonly ProfileQuantityItems _quantityItems = new();
    private readonly ProfileQuestBoard _questBoard = new();
    private ProfileCatalogSnapshot? _lastSnapshot;
    private int _slot;

    public ProfileCatalogSnapshotReader(
        ActiveContentSnapshot initialContent,
        QuantityItemCatalogResult? initialItems,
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
        _contentFingerprint = initialContentFingerprint ?? (initialItems is null
            ? string.Empty : ProfileCatalogContentFingerprint.Capture(initialContent.Sources));
        if (initialItems is not null) _quantityItems.Publish(initialItems);
        _workspace = Path.Combine(workspaceRoot ?? SaveEditorLocations.CreateDefault().WorkspaceDirectory,
            "profile_sync", Guid.NewGuid().ToString("N"));
    }

    public async Task<ProfileCatalogSnapshot> ReadAsync(CancellationToken cancellationToken = default, bool refreshContent = false)
    {
        using var read = await BeginReadAsync(cancellationToken).ConfigureAwait(false);
        var state = await read.InspectAsync(CatalogBuild.Current ?? new CatalogBuild(), refreshContent, cancellationToken)
            .ConfigureAwait(false);
        if (state is ProfileCatalogSnapshot unchanged) return unchanged;
        await read.BuildAsync(cancellationToken).ConfigureAwait(false);
        read.Validate(cancellationToken);
        return read.Commit(cancellationToken);
    }

    private sealed record Inspection(ProfileCatalogState State, QuantityItemSaveContext Scene,
        bool CheckContent = false, bool ContentChanged = false, ProfileQuestBoard.Result? Board = null);

    private ProfileCatalogFiles Files(ActiveContentSnapshot content, IReadOnlyDictionary<string, string?> hashes,
        QuantityItemSaveContext scene, CancellationToken token, string? workspace = null) =>
        new(content, hashes, scene, async name => JsonSupport.ReadObject(await DecodeCopyAsync(
            workspace ?? content.WorkspaceDirectory, name, hashes, token, content.Profile).ConfigureAwait(false)));

    private async Task<Inspection> InspectAsync(CatalogBuild build, bool refreshContent, CancellationToken cancellationToken)
    {
        var before = CaptureHashes(_content.Profile);
        if (!refreshContent && _lastSnapshot is not null && HashesEqual(before, _lastSnapshot.FileHashes))
        {
            return new Inspection(_lastSnapshot with { ReadAtUtc = DateTime.UtcNow }, _lastSnapshot.QuantityItems.SaveContext);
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
        var game = JsonSupport.ReadObject(gamePath);
        var configuration = ProfileContentConfiguration.Capture(game);
        var key = ProfileContentConfiguration.GetCapturedKey(configuration);
        var gameState = ProfileGameState.FromGame(_profile.ProfileDirectory, game);
        var profile = gameState.Location.Bind(_profile);
        // Only a different raid_save changes which files the first pass captured.
        // Recheck the routing document here and the full snapshot before publication.
        var routedHashes = before["raid_save"] == profile.RaidSaveRelativeDirectory ? null : CaptureHashes(profile);
        var gameHash = routedHashes is null
            ? ReadHash(gameState.Location.GetPath("persist.game.json")) : routedHashes["persist.game.json"];
        if (gameHash != before["persist.game.json"])
            throw new IOException(EditorText.Get("ProfileCatalogSnapshotReader_001"));
        before = routedHashes ?? before;
        var content = _content with
        {
            Profile = profile,
            WorkspaceDirectory = workspace,
            DecodedGamePath = gamePath,
            SourceGameSha256 = before["persist.game.json"]!
        };
        var scene = gameState.Context;
        // Save-only quantity refreshes retain their definitions. Rebuilding a
        // town board also opens artwork, so check content before accepting any
        // newly discovered resource changes into that shared snapshot.
        var boardSaveChanged = scene == QuantityItemSaveContext.Town && _lastSnapshot is not null &&
            new[] { "persist.quest.json", "persist.progression.json" }
                .Any(name => before[name] != _lastSnapshot.FileHashes[name]);
        var checkContent = refreshContent || _lastSnapshot is null ||
            key != _configurationKey || !_quantityItems.HasScene(scene) || boardSaveChanged;
        content = checkContent
            ? ActiveContentResolver.ResolveConfigured(profile, _gameDirectory, _workshopDirectory,
                _localModDirectory, workspace, gamePath, before["persist.game.json"]!, configuration, cancellationToken)
            : content;
        ActiveContentResolver.RequireResolvedModSources(content);
        using var buildScope = build.EnterRead();
        var manifests = checkContent ? build.StartCheck() : null;
        var contentFingerprint = manifests is not null
            ? ProfileCatalogContentFingerprint.Capture(content.Sources, cancellationToken, manifests)
            : _contentFingerprint;
        var definitionsChanged = _lastSnapshot is null || key != _configurationKey || contentFingerprint != _contentFingerprint;
        var boardFingerprint = checkContent && !definitionsChanged && _lastSnapshot is not null
            ? QuestBoardArtwork.Capture(content.Sources, _lastSnapshot.QuestBoard, _lastSnapshot.QuestBoardCatalog, cancellationToken, manifests)
            : _questBoard.Artwork.Fingerprint;
        var artworkChanged = boardFingerprint != _questBoard.Artwork.Fingerprint;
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
            return new Inspection(_lastSnapshot with { ReadAtUtc = DateTime.UtcNow }, _lastSnapshot.QuantityItems.SaveContext);
        }
        if (scene == QuantityItemSaveContext.Raid)
        {
            RequireHash(before, "persist.raid.json");
            RequireHash(before, "persist.map.json");
        }
        var quantityFile = ProfileQuantityItems.FileName(scene);
        // Hero/quirk context and the trinket warehouse have no live rows to rebuild, but
        // changed files must still decode successfully before calling the whole profile synced.
        foreach (var name in new[] { "persist.estate.json", "persist.roster.json", "persist.town.json", "persist.upgrades.json" })
        {
            if (name == quantityFile || (_lastSnapshot is not null && _lastSnapshot.FileHashes[name] == before[name]))
                continue;
            var decodedContext = await DecodeCopyAsync(workspace, name, before, cancellationToken).ConfigureAwait(false);
            _ = JsonSupport.RequireObject(JsonSupport.ReadObject(decodedContext), "base_root");
        }
        // A changed board can introduce new artwork requests even if the old
        // requests still match. Resolve those before deciding which pages to reuse.
        ProfileQuestBoard.Result? board = null;
        if (!contentChanged && (boardSaveChanged || _lastSnapshot!.QuantityItems.SaveContext != scene))
        {
            board = await _questBoard.LoadAsync(Files(content, before, scene, cancellationToken),
                _lastSnapshot, false, cancellationToken).ConfigureAwait(false);
            contentChanged = board.ContentChanged;
        }
        var state = new ProfileCatalogState(content, key, before, DateTime.UtcNow)
        {
            ContentFingerprint = contentFingerprint,
            QuestBoardArtworkFingerprint = board?.Artwork.Fingerprint ?? boardFingerprint,
            BattleMapArtworkFingerprint = mapArtworkFingerprint,
            BattleMapImagePaths = mapImages
        };
        return new Inspection(state, scene, checkContent, contentChanged, board);
    }

    private static string? ReadHash(string path)
    {
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    public static IReadOnlyDictionary<string, string?> CaptureHashes(SaveProfile profile) =>
        CaptureHashes(profile.ProfileDirectory, profile.RaidSaveRelativeDirectory);

    public static IReadOnlyDictionary<string, string?> CaptureHashes(string profileDirectory, string raidSaveRelativeDirectory = "")
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var location = new RaidSaveLocation(profileDirectory, raidSaveRelativeDirectory);
        result["raid_save"] = RaidSaveLocation.NormalizeRelative(raidSaveRelativeDirectory);
        foreach (var name in WatchedFileNames)
            result[name] = ReadHash(location.GetPath(name));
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
