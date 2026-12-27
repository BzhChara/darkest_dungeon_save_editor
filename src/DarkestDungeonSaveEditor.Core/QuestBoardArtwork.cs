using System.Security.Cryptography;
using System.Text;

namespace DarkestDungeonSaveEditor.Core;

/// <summary>Artwork opened by the saved quest board and its available quest choices.</summary>
public static class QuestBoardArtwork
{
    private const string QuestArt = "campaign/town/quest_select/";

    // An unresolved request is also a cached result. A later explicit check
    // can discover a new provider or a replacement at an existing path.
    internal readonly record struct ImageState(string? Path, string? Sha256);
    internal sealed record State(string Fingerprint, IReadOnlyDictionary<string, ImageState> Images)
    {
        internal static readonly State Empty = new(string.Empty, new Dictionary<string, ImageState>());
    }

    private static string[] Requests(QuestBoardSnapshot? board, QuestBoardEditCatalog? catalog)
    {
        var requests = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in new[] { "quest_select.background.png", "quest_select.questverbose_bg.png", "quest_select.icon.png",
                     "dungeon_no_progressionbar.png", "dungeon_progressionbar.png", "quest_select_selected.png",
                     "quest_select_length_generated_1.png" }) requests.Add(QuestArt + file);
        foreach (var file in new[] { "marker_battle.png", "room_boss.png", "marker_curio.png", "room_treasure.png",
                     "marker_trap.png", "marker_obstacle.png", "indicator.png" }) requests.Add("panels/icons_map/" + file);
        // A saved quest stays visible even if it is no longer a valid choice.
        var choices = catalog?.AvailableTemplates.Select(entry => entry.Quest) ?? [];
        foreach (var quest in (board?.Quests ?? []).Concat(choices))
        {
            // Include both possible plot icons, even when the dedicated image was
            // previously absent or has since disappeared from a directory provider.
            requests.Add(QuestArt + $"quest_select_{quest.Type}_{quest.Difficulty}.png");
            requests.Add(quest.LengthIconPath);
            if (quest.IsPlotQuest) requests.Add(QuestArt + $"quest_select_{quest.Id}.png");
            foreach (var reward in quest.Rewards)
            {
                requests.Add(reward.IconPath);
                if (reward.Rarity.Length > 0) requests.Add($"panels/icons_equip/trinket/rarity_{reward.Rarity}.png");
            }
        }
        return requests.Where(path => path.Length > 0 && !Path.IsPathRooted(path) &&
            !path.Replace('\\', '/').Split('/').Any(part => part is ".." or ".")).Order(StringComparer.Ordinal).ToArray();
    }

    private static IReadOnlyDictionary<string, string> Resolve(IReadOnlyList<ActiveContentSource> sources,
        IEnumerable<string> requests, List<string> issues, ModManifestBatch? manifests = null) =>
        NativeContentFileResolver.ResolveOpenRequests(sources, requests, "Quest board artwork", issues, manifests)
            .ToDictionary(pair => pair.Key, pair => pair.Value.Path, StringComparer.Ordinal);

    private static string IconPath(QuestBoardQuest quest, IReadOnlyDictionary<string, string> images) =>
        quest.IsPlotQuest && images.ContainsKey(QuestArt + $"quest_select_{quest.Id}.png")
            ? QuestArt + $"quest_select_{quest.Id}.png" : QuestArt + $"quest_select_{quest.Type}_{quest.Difficulty}.png";

    private static IReadOnlyList<QuestBoardTemplate> BindTemplates(
        IReadOnlyList<QuestBoardTemplate> templates, IReadOnlyDictionary<string, string> images)
    {
        QuestBoardTemplate[]? updated = null;
        for (var i = 0; i < templates.Count; i++)
        {
            var entry = templates[i];
            var icon = IconPath(entry.Quest, images);
            if (icon == entry.Quest.IconPath) continue;
            updated ??= templates.ToArray();
            updated[i] = entry with { Quest = entry.Quest with { IconPath = icon } };
        }
        return updated ?? templates;
    }

    private static QuestBoardEditCatalog BindCatalog(QuestBoardEditCatalog catalog,
        IReadOnlyDictionary<string, string> images, List<string> issues) =>
        catalog with
        {
            Templates = BindTemplates(catalog.Templates, images),
            ImagePaths = images,
            Issues = catalog.DefinitionIssues.Concat(issues).Distinct(StringComparer.Ordinal).ToArray()
        };

    internal static QuestBoardEditCatalog RefreshCatalog(IReadOnlyList<ActiveContentSource> sources, QuestBoardEditCatalog catalog)
    {
        var issues = new List<string>();
        var images = Resolve(sources, Requests(null, catalog), issues);
        return BindCatalog(catalog, images, issues);
    }

    internal static (QuestBoardSnapshot Board, QuestBoardEditCatalog? Catalog) Refresh(
        IReadOnlyList<ActiveContentSource> sources, QuestBoardSnapshot board, QuestBoardEditCatalog? catalog)
    {
        // Bind both views from ONE resolution. Independent lookups can straddle
        // an image being added/removed and leave one view's chosen icon stale.
        // A cached picker retains its definitions; only its artwork is rebound.
        var issues = new List<string>();
        var images = Resolve(sources, Requests(board, catalog), issues);
        return (BindBoard(board, images, issues), catalog is null ? null : BindCatalog(catalog, images, issues));
    }

    internal static QuestBoardSnapshot? TryBindExisting(QuestBoardSnapshot board, QuestBoardEditCatalog catalog,
        State prior, out string[] requests)
    {
        requests = Requests(board, catalog);
        return requests.Length == prior.Images.Count && requests.All(prior.Images.ContainsKey)
            ? BindBoard(board, catalog.ImagePaths, []) : null;
    }

    internal static (QuestBoardSnapshot Board, QuestBoardEditCatalog Catalog, State Artwork) RefreshCommitted(
        IReadOnlyList<ActiveContentSource> sources, QuestBoardSnapshot board, QuestBoardEditCatalog catalog,
        State prior, CancellationToken cancellationToken)
    {
        if (TryBindExisting(board, catalog, prior, out var requests) is { } bound)
            return (bound, catalog, prior);
        var added = requests.Where(request => !prior.Images.ContainsKey(request)).ToArray();

        var issues = new List<string>();
        var paths = added.Length == 0 ? new Dictionary<string, string>() : Resolve(sources, added, issues);
        var artwork = Capture(requests, paths, cancellationToken, prior);
        var images = artwork.Images.Where(pair => pair.Value.Path is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value.Path!, StringComparer.Ordinal);
        return (BindBoard(board, images, issues), catalog with { ImagePaths = images }, artwork);
    }

    private static QuestBoardSnapshot BindBoard(QuestBoardSnapshot board,
        IReadOnlyDictionary<string, string> images, List<string> issues) =>
        board with
        {
            Quests = board.Quests.Select(quest => quest with { IconPath = IconPath(quest, images) }).ToArray(),
            ImagePaths = images,
            Issues = board.Issues.Concat(issues).Distinct(StringComparer.Ordinal).ToArray()
        };

    // Keep the requested-image fingerprint as an input to shared content checks.
    public static string Capture(IReadOnlyList<ActiveContentSource> sources, QuestBoardSnapshot? board,
        QuestBoardEditCatalog? catalog, CancellationToken cancellationToken = default) =>
        Capture(sources, board, catalog, cancellationToken, null);

    internal static string Capture(IReadOnlyList<ActiveContentSource> sources, QuestBoardSnapshot? board,
        QuestBoardEditCatalog? catalog, CancellationToken cancellationToken, ModManifestBatch? manifests)
    {
        if (board is null) return string.Empty;
        var requests = Requests(board, catalog);
        return Capture(requests, Resolve(sources, requests, [], manifests), cancellationToken).Fingerprint;
    }

    internal static State CaptureResolved(QuestBoardSnapshot? board, QuestBoardEditCatalog? catalog,
        CancellationToken cancellationToken = default)
    {
        if (board is null) return State.Empty;
        var images = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in catalog?.ImagePaths ?? new Dictionary<string, string>()) images[pair.Key] = pair.Value;
        foreach (var pair in board.ImagePaths) images[pair.Key] = pair.Value;
        return Capture(Requests(board, catalog), images, cancellationToken);
    }

    private static State Capture(IEnumerable<string> requests, IReadOnlyDictionary<string, string> images,
        CancellationToken cancellationToken, State? prior = null)
    {
        var entries = new Dictionary<string, ImageState>(StringComparer.Ordinal);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value) => hash.AppendData(Encoding.UTF8.GetBytes(value + "\n"));
        foreach (var request in requests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (prior is null || !prior.Images.TryGetValue(request, out var image))
                image = ReadImage(images.GetValueOrDefault(request));
            entries.Add(request, image);
            Add(request);
            if (image.Path is null) { Add("unresolved"); continue; }
            Add(image.Path);
            Add(image.Sha256 ?? "missing");
        }
        return new(Convert.ToHexString(hash.GetHashAndReset()), entries);
    }

    private static ImageState ReadImage(string? path)
    {
        if (path is null) return default;
        path = Path.GetFullPath(path);
        if (!File.Exists(path)) return new(path, null);
        using var stream = File.OpenRead(path);
        return new(path, Convert.ToHexString(SHA256.HashData(stream)));
    }
}
