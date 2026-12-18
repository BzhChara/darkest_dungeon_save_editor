using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

/// <summary>A successful writer's verified changes to the currently published profile.</summary>
public sealed record ProfileCatalogCommit(string ProfileDirectory, IReadOnlyList<SaveFileCommitResult> Files)
{
    public ProfileCatalogCommit(SaveCommitResult result) : this(result.ProfileDirectory,
        [new SaveFileCommitResult(Path.GetFileName(result.TargetPath), result.TargetPath,
            result.OriginalSha256, result.FinalSha256)]) { }

    public ProfileCatalogCommit(MultiFileSaveCommitResult result) : this(result.ProfileDirectory, result.Files) { }

    public PreparedQuantityItemEdit? QuantityEdit { get; init; }
    public bool TrinketOnly { get; init; }
}

public sealed partial class ProfileCatalogSnapshotReader
{
    // A null result requires the normal synchronization path. Never adopt new
    // hashes for files outside the commit: the next explicit check must see them.
    public async Task<ProfileCatalogSnapshot?> RefreshCommittedAsync(ProfileCatalogCommit commit,
        IReadOnlyDictionary<string, string?> published, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var guards = new List<FileStream>();
        try
        {
            if (_lastSnapshot is not { } prior || !HashesEqual(published, prior.FileHashes) ||
                !ProfileBackupPaths.SameDirectory(commit.ProfileDirectory, prior.Content.Profile.ProfileDirectory) ||
                commit.Files.Count == 0) return null;
            var profile = prior.Content.Profile;
            var location = profile.RaidLocation;
            var hashes = new Dictionary<string, string?>(prior.FileHashes, StringComparer.OrdinalIgnoreCase);
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in commit.Files)
            {
                if (file.FileName == "persist.game.json" || !WatchedFileNames.Contains(file.FileName) ||
                    !targets.Add(file.FileName) || !string.Equals(hashes[file.FileName], file.OriginalSha256, StringComparison.OrdinalIgnoreCase) ||
                    !Path.GetFullPath(file.TargetPath).Equals(location.GetPath(file.FileName), StringComparison.OrdinalIgnoreCase))
                    return null;
                hashes[file.FileName] = file.FinalSha256.ToLowerInvariant();
            }

            var raid = prior.QuantityItems.SaveContext == QuantityItemSaveContext.Raid;
            var quantityFile = raid ? "persist.raid.json" : "persist.estate.json";
            if (commit.QuantityEdit is not null && (targets.Count != 1 || !targets.Contains(quantityFile))) return null;
            if (commit.TrinketOnly && (commit.QuantityEdit is not null ||
                targets.Count != 1 || !targets.Contains("persist.estate.json"))) return null;
            var boardChanged = targets.Contains("persist.quest.json") || targets.Contains("persist.progression.json");
            var expeditionChanged = targets.Contains("persist.map.json") || targets.Contains("persist.raid.json");
            if ((boardChanged && raid) || (expeditionChanged && !raid)) return null;

            // Pin the routing save, the committed files and only the companion
            // documents needed to interpret a changed board or expedition.
            var inputs = new HashSet<string>(targets) { "persist.game.json" };
            if (boardChanged) inputs.UnionWith(["persist.quest.json", "persist.progression.json"]);
            if (expeditionChanged) inputs.UnionWith(["persist.map.json", "persist.raid.json"]);
            foreach (var name in inputs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = location.GetPath(name);
                if (hashes[name] is null && !File.Exists(path)) continue;
                var stream = File.OpenRead(path);
                guards.Add(stream);
                if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(hashes[name], StringComparison.OrdinalIgnoreCase))
                    return null;
            }

            var workspace = Path.Combine(_workspace, "commit");
            async Task<JsonObject> ReadAsync(string name) => JsonSupport.ReadObject(await DecodeCopyAsync(
                workspace, name, hashes, cancellationToken, profile).ConfigureAwait(false));

            var quantities = prior.QuantityItems;
            if (targets.Contains(quantityFile))
            {
                var finalHash = hashes[quantityFile]!;
                if (commit.QuantityEdit is { } edit)
                {
                    if (edit.ContentGuard.SaveContext != quantities.SaveContext ||
                        !edit.ContentGuard.SourceGameSha256.Equals(prior.Content.SourceGameSha256, StringComparison.OrdinalIgnoreCase) ||
                        !edit.EncodedSha256.Equals(finalHash, StringComparison.OrdinalIgnoreCase) ||
                        !edit.OriginalSha256.Equals(quantities.SourceSaveSha256, StringComparison.OrdinalIgnoreCase)) return null;
                    var identity = NativeQuantityItemIdentity.FromDefinition(edit.Item);
                    var count = edit.Preview.ResultingMatchingEntries;
                    var matched = false;
                    var items = new List<QuantityItemDefinition>(quantities.Items.Count);
                    foreach (var item in quantities.Items)
                    {
                        if (NativeQuantityItemIdentity.FromDefinition(item) != identity)
                        {
                            items.Add(item);
                            continue;
                        }
                        matched = true;
                        if (count == 0 && item.IsSaveOnly) continue;
                        items.Add(item with { CurrentAmount = edit.Preview.TargetAmount, IsPresentInSave = count > 0, SavedEntryCount = count });
                    }
                    if (!matched) return null;
                    quantities = quantities with { Items = items.ToArray(), SourceSaveSha256 = finalHash,
                        RaidOccupiedSlots = raid ? edit.Preview.ResultingInventoryEntries : quantities.RaidOccupiedSlots };
                }
                else if (commit.TrinketOnly)
                    quantities = quantities with { SourceSaveSha256 = finalHash };
                else
                    quantities = QuantityItemCatalog.RefreshSavedAmounts(prior.Content, quantities,
                        await ReadAsync(quantityFile).ConfigureAwait(false), finalHash);
            }

            var board = prior.QuestBoard;
            var catalog = prior.QuestBoardCatalog;
            var artwork = _questBoardArtwork;
            var boardResources = _questBoardResources;
            if (boardChanged)
            {
                if (hashes["persist.quest.json"] is not { } questHash || catalog is not { } picker || boardResources is null)
                    return null;
                boardResources = boardResources with { };
                board = QuestBoardSnapshotReader.ReadData(prior.Content, await ReadAsync("persist.quest.json").ConfigureAwait(false),
                    questHash, hashes["persist.progression.json"] is null ? null : await ReadAsync("persist.progression.json").ConfigureAwait(false),
                    boardResources);
                // A locked provider cannot establish that a newly requested key is absent.
                // Discard the tentative cache so normal sync can retry the changed board.
                if (boardResources.ReadBlocked) return null;
                (board, catalog, artwork) = QuestBoardArtwork.RefreshCommitted(
                    prior.Content.Sources, board, picker, artwork, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            _quantityCache[quantities.SaveContext] = quantities;
            _questBoardArtwork = artwork;
            _questBoardResources = boardResources;
            return _lastSnapshot = prior with
            {
                FileHashes = hashes, ReadAtUtc = DateTime.UtcNow, QuantityItems = quantities,
                QuestBoard = board, QuestBoardCatalog = catalog, QuestBoardArtworkFingerprint = artwork.Fingerprint
            };
        }
        finally
        {
            foreach (var guard in guards) guard.Dispose();
            _gate.Release();
        }
    }
}
