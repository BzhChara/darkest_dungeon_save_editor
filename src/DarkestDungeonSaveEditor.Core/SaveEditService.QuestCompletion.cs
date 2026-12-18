using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public sealed partial class SaveEditService
{
    private static readonly string[] QuestCompletionSaveNames = ["persist.game.json", "persist.map.json", "persist.raid.json"];

    public async Task<PreparedQuestCompletionEdit> PrepareQuestCompletionAsync(SaveProfile profile,
        BattleMapSnapshot snapshot, ActiveContentSnapshot content, CancellationToken cancellationToken = default)
    {
        RequireGameStopped();
        _codec.ValidateAvailability();
        ValidateProfile(profile);
        ValidateActiveContentSnapshot(profile, content);
        var build = new CatalogBuild();
        var fingerprint = ProfileCatalogContentFingerprint.Capture(content.Sources, cancellationToken, build.StartCheck());
        var session = $"{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}";
        var workspace = Path.Combine(_locations.WorkspaceDirectory, session);
        using var guard = await BattleMapWriteGuard.LoadAsync(profile, snapshot, _codec, workspace, cancellationToken).ConfigureAwait(false);
        var location = guard.Location;
        profile = location.Bind(profile);
        if (!guard.GameSha256.Equals(content.SourceGameSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(EditorText.Get("QuestCompletion_Changed"));
        var hashes = new Dictionary<string, string>
        {
            ["persist.game.json"] = guard.GameSha256,
            ["persist.map.json"] = guard.Snapshot.MapSha256,
            ["persist.raid.json"] = guard.Snapshot.RaidSha256
        };
        var changed = build.Read(() => QuestCompletionSaveEditor.Complete(guard.MapDocument, guard.RaidDocument,
            guard.Snapshot, QuestBoardSnapshotReader.ReadGoalDefinitions(content), raid => QuantityItemCatalog.LoadRaid(content, raid)));
        var documents = new[]
        {
            (Name: "persist.map.json", Before: guard.MapDocument, After: changed.Map),
            (Name: "persist.raid.json", Before: guard.RaidDocument, After: changed.Raid)
        };
        var files = new List<PreparedSaveFile>();
        foreach (var directory in new[] { "proposed", "encoded", "roundtrip" })
            Directory.CreateDirectory(Path.Combine(workspace, directory));
        foreach (var (name, before, after) in documents)
        {
            if (JsonNode.DeepEquals(before, after)) continue;
            var source = Path.Combine(workspace, "source", name);
            var proposed = Path.Combine(workspace, "proposed", name);
            var encoded = Path.Combine(workspace, "encoded", name);
            var roundtrip = Path.Combine(workspace, "roundtrip", name);
            JsonSupport.WriteObject(proposed, after);
            await _codec.EncodeAsync(proposed, encoded, source, cancellationToken).ConfigureAwait(false);
            await _codec.DecodeAsync(encoded, roundtrip, cancellationToken).ConfigureAwait(false);
            if (!JsonNode.DeepEquals(after, JsonSupport.ReadObject(roundtrip)))
                throw new InvalidDataException("Quest completion DSON roundtrip failed: " + name);
            var dson = DsonSaveCodec.IsDson(source);
            if (dson && !RevisionMatches(source, encoded))
                throw new InvalidDataException("Quest completion DSON revision changed: " + name);
            files.Add(new(name, location.GetPath(name), source, proposed, encoded, roundtrip,
                hashes[name], ComputeSha256(encoded), dson));
        }
        if (files.Count == 0) throw new InvalidOperationException(EditorText.Get("QuestCompletion_Already"));
        var prepared = new PreparedQuestCompletionEdit(session, profile, changed.Preview, content, fingerprint,
            hashes, workspace, files, DateTime.UtcNow);
        ValidateQuestCompletionGuard(prepared, [], cancellationToken, checkContent: true);
        WriteJson(Path.Combine(workspace, "session.json"), prepared);
        return prepared;
    }

    public async Task<MultiFileSaveCommitResult> CommitAsync(PreparedQuestCompletionEdit prepared,
        CancellationToken cancellationToken = default)
    {
        ValidateProfile(prepared.Profile);
        if (prepared.Files.Count == 0 || prepared.Files.Count > 2 ||
            prepared.Files.Select(file => file.FileName).Distinct().Count() != prepared.Files.Count)
            throw new InvalidDataException("Invalid quest completion transaction.");
        var location = new RaidSaveLocation(prepared.Profile.ProfileDirectory, prepared.Profile.RaidSaveRelativeDirectory);
        foreach (var file in prepared.Files)
        {
            if (file.FileName is not ("persist.map.json" or "persist.raid.json") ||
                !prepared.SourceHashes.TryGetValue(file.FileName, out var original) || original != file.OriginalSha256 ||
                !Path.GetFullPath(file.TargetPath).Equals(location.GetPath(file.FileName), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid quest completion target.");
            if (ComputeSha256(file.EncodedPath) != file.EncodedSha256)
                throw new InvalidDataException(EditorText.Get("QuestCompletion_Changed"));
        }
        // Decode the active path again rather than trusting a caller-supplied record.
        var liveLocation = await RaidSaveLocation.ReadAsync(prepared.Profile.ProfileDirectory, _codec, cancellationToken).ConfigureAwait(false);
        if (!liveLocation.RaidPath.Equals(location.RaidPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(EditorText.Get("QuestCompletion_Changed"));
        return CommitFiles(prepared.Profile, prepared.SessionId, "complete-quest-objectives", prepared.Files,
            new { prepared.Preview }, (replaced, checkContent) =>
                ValidateQuestCompletionGuard(prepared, replaced, cancellationToken, checkContent));
    }

    private void ValidateQuestCompletionGuard(PreparedQuestCompletionEdit prepared, IReadOnlyList<PreparedSaveFile> replaced,
        CancellationToken token, bool checkContent)
    {
        token.ThrowIfCancellationRequested();
        RequireGameStopped();
        var gameHash = ValidateActiveContentSnapshot(prepared.Profile, prepared.Content);
        var location = new RaidSaveLocation(prepared.Profile.ProfileDirectory, prepared.Profile.RaidSaveRelativeDirectory);
        foreach (var name in QuestCompletionSaveNames)
        {
            if (!prepared.SourceHashes.TryGetValue(name, out var original))
                throw new InvalidDataException("Incomplete quest completion save guard.");
            var expected = replaced.SingleOrDefault(file => file.FileName == name)?.EncodedSha256 ?? original;
            var path = location.GetPath(name);
            var actual = name == "persist.game.json" ? gameHash : ComputeSha256(path);
            if (actual != expected)
                throw new InvalidOperationException(EditorText.Get("QuestCompletion_Changed"));
        }
        if (checkContent && ProfileCatalogContentFingerprint.Capture(prepared.Content.Sources, token) != prepared.ContentFingerprint)
            throw new InvalidOperationException(EditorText.Get("QuestBoard_DefinitionChanged"));
    }
}
