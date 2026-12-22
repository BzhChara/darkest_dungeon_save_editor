using System.Security.Cryptography;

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
            var quantityFile = ProfileQuantityItems.FileName(prior.QuantityItems.SaveContext);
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

            var files = Files(prior.Content, hashes, prior.QuantityItems.SaveContext, cancellationToken,
                Path.Combine(_workspace, "commit"));
            var quantities = targets.Contains(quantityFile)
                ? await ProfileQuantityItems.RefreshCommittedAsync(files, prior.QuantityItems, commit).ConfigureAwait(false)
                : prior.QuantityItems;
            if (quantities is null) return null;
            var board = boardChanged
                ? await _questBoard.RefreshCommittedAsync(files, prior, cancellationToken).ConfigureAwait(false)
                : _questBoard.Reuse(prior);
            if (board is null) return null;
            var roster = targets.Contains("persist.roster.json")
                ? RosterEntry.Read(JsonSupport.RequireObject(
                    await files.ReadAsync("persist.roster.json").ConfigureAwait(false), "base_root"))
                : prior.Roster;

            cancellationToken.ThrowIfCancellationRequested();
            _quantityItems.Publish(quantities);
            _questBoard.Publish(board, quantities.SaveContext);
            return _lastSnapshot = prior with
            {
                FileHashes = hashes, ReadAtUtc = DateTime.UtcNow, QuantityItems = quantities,
                Roster = roster,
                QuestBoard = board.Board, QuestBoardCatalog = board.Catalog, QuestBoardArtworkFingerprint = board.Artwork.Fingerprint
            };
        }
        finally
        {
            foreach (var guard in guards) guard.Dispose();
            _gate.Release();
        }
    }
}
