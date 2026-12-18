using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public sealed partial class SaveEditService
{
    private static readonly string[] QuestBoardSaveNames =
        ["persist.game.json", "persist.quest.json", "persist.estate.json", "persist.roster.json", "persist.town.json"];

    public async Task<PreparedQuestBoardEdit> PrepareQuestBoardEditAsync(SaveProfile profile, QuestBoardEditRequest request,
        ActiveContentSnapshot content, CancellationToken cancellationToken = default)
    {
        RequireGameStopped();
        _codec.ValidateAvailability();
        ValidateProfile(profile);
        var gameHash = ValidateTownSnapshot(profile, content);
        if (!Enum.IsDefined(request.Kind) ||
            (request.Kind == QuestBoardEditKind.Create) != (request.SaveKey is null) ||
            (request.Kind == QuestBoardEditKind.Delete) != (request.TemplateKey is null))
            throw new ArgumentException("Invalid quest board operation.");
        var build = new CatalogBuild();
        var fingerprint = ProfileCatalogContentFingerprint.Capture(content.Sources, cancellationToken, build.StartCheck());
        var hashes = QuestBoardSaveNames.ToDictionary(name => name, name => ReadTownSaveHash(profile, name, gameHash));
        if (!string.Equals(hashes["persist.quest.json"], request.SourceSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(EditorText.Get("QuestBoard_SaveChanged"));
        var session = $"{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}";
        var workspace = Path.Combine(_locations.WorkspaceDirectory, session);
        foreach (var directory in new[] { "source", "decoded", "proposed", "encoded", "roundtrip" })
            Directory.CreateDirectory(Path.Combine(workspace, directory));
        var saves = new Dictionary<string, JsonObject>();
        foreach (var name in QuestBoardSaveNames)
        {
            if (hashes[name] is null) throw new FileNotFoundException($"Required quest board save is missing: {name}.");
            // Deletion keeps all five source guards but never computes trinket ownership.
            if (request.Kind == QuestBoardEditKind.Delete && name is not ("persist.game.json" or "persist.quest.json"))
                continue;
            var sourcePath = Path.Combine(workspace, "source", name);
            var decodedPath = Path.Combine(workspace, "decoded", name);
            File.Copy(GetProfileSavePath(profile, name), sourcePath);
            ValidateUnchangedDuringCopy(GetProfileSavePath(profile, name), sourcePath, hashes[name]!, name);
            await _codec.DecodeAsync(sourcePath, decodedPath, cancellationToken).ConfigureAwait(false);
            saves[name] = JsonSupport.ReadObject(decodedPath);
        }
        TownSceneGuard.RequireTown(saves["persist.game.json"]);
        var preview = BuildQuestBoardPreview(content, request, saves, build);
        const string fileName = "persist.quest.json";
        var document = saves[fileName];
        var source = Path.Combine(workspace, "source", fileName);
        var proposed = Path.Combine(workspace, "proposed", fileName);
        var encoded = Path.Combine(workspace, "encoded", fileName);
        var roundTrip = Path.Combine(workspace, "roundtrip", fileName);
        JsonSupport.WriteObject(proposed, document);
        await _codec.EncodeAsync(proposed, encoded, source, cancellationToken).ConfigureAwait(false);
        await _codec.DecodeAsync(encoded, roundTrip, cancellationToken).ConfigureAwait(false);
        if (!JsonNode.DeepEquals(document, JsonSupport.ReadObject(roundTrip)))
            throw new InvalidDataException("Quest board DSON roundtrip failed.");
        var isDson = DsonSaveCodec.IsDson(source);
        if (isDson && !RevisionMatches(source, encoded)) throw new InvalidDataException("Quest board DSON revision changed.");
        var file = new PreparedSaveFile(fileName, GetProfileSavePath(profile, fileName), source, proposed,
            encoded, roundTrip, hashes[fileName]!, ComputeSha256(encoded), isDson);
        var prepared = new PreparedQuestBoardEdit(session, profile, preview, content, fingerprint, hashes, workspace, file, DateTime.UtcNow);
        ValidateQuestBoardGuard(prepared, false, cancellationToken, checkContent: true);
        WriteJson(Path.Combine(workspace, "session.json"), prepared);
        return prepared;
    }

    internal static QuestBoardMutationPreview BuildQuestBoardPreview(ActiveContentSnapshot content,
        QuestBoardEditRequest request, IReadOnlyDictionary<string, JsonObject> saves, CatalogBuild build)
    {
        // Only the preview uses the initial manifest batch. Guards always capture fresh content.
        using var scope = build.EnterRead();
        var document = saves["persist.quest.json"];
        var root = JsonSupport.RequireObject(document, "base_root");
        var board = JsonSupport.RequireObject(root, "quests");
        // The confirmation dialog uses text only. A replacement reads two versions
        // of this board against one set of definitions and never publishes the cache.
        var resources = request.Kind == QuestBoardEditKind.Replace ? new QuestBoardSnapshotReader.ResourceCache() : null;
        var rewards = new QuestTrinketDefinitions(content);
        QuestBoardSnapshot ReadBoard(string hash) =>
            QuestBoardSnapshotReader.ReadData(content, document, hash, null, resources, rewards);
        // Creation validates the entire board after appending. Deletion validates it before removal.
        QuestBoardQuest? previous = null;
        string[]? originalOrder = null;
        if (request.SaveKey is not null)
        {
            var before = ReadBoard(request.SourceSha256);
            previous = before.Quests.SingleOrDefault(item => item.SaveKey == request.SaveKey)
                ?? throw new InvalidOperationException(EditorText.Get("QuestBoard_SaveChanged"));
            if (request.Kind == QuestBoardEditKind.Replace) originalOrder = board.Select(pair => pair.Key).ToArray();
            board.Remove(request.SaveKey);
            if (request.Kind == QuestBoardEditKind.Delete) return new(request.Kind, previous, null, []);
        }

        var warnings = new List<string>();
        var created = new TownEventInitializer(content, RandomNumberGenerator.GetInt32(int.MaxValue), rewards)
            .CreateBoardQuest(saves, request.TemplateKey!, warnings);
        if (originalOrder is not null)
        {
            // Replace in place as one mutation. No ignored/failed-quest callback,
            // retained-item removal, progression edit or persistent-map cleanup.
            var ordered = new JsonObject();
            foreach (var key in originalOrder)
                ordered[key] = (key == request.SaveKey ? created : board[key])?.DeepClone();
            root["quests"] = ordered;
        }
        var after = ReadBoard("");
        var result = request.Kind == QuestBoardEditKind.Replace
            ? after.Quests.Single(item => item.SaveKey == request.SaveKey) : after.Quests.Last();
        return new(request.Kind, previous, result, warnings);
    }

    public Task<SaveCommitResult> CommitAsync(PreparedQuestBoardEdit prepared,
        CancellationToken cancellationToken = default) => CommitAsTask(() =>
    {
        ValidateProfile(prepared.Profile);
        var file = prepared.File;
        if (file.FileName != "persist.quest.json" ||
            !prepared.SourceHashes.TryGetValue(file.FileName, out var hash) || hash != file.OriginalSha256)
            throw new InvalidDataException("Invalid quest board transaction target.");
        ValidatePreparedFile(prepared.Profile, file, "persist.quest.json");
        if (ComputeSha256(file.EncodedPath) != file.EncodedSha256)
            throw new InvalidDataException("The prepared quest board changed after validation.");
        ValidateQuestBoardGuard(prepared, false, cancellationToken, checkContent: true);
        var backup = ProfileSaveFiles.CreateBackup(_locations, prepared.Profile, prepared.SessionId, "edit-quest-board",
            new { prepared.Preview }, (file.TargetPath, file.OriginalSha256));
        ValidateQuestBoardGuard(prepared, false, cancellationToken, checkContent: false);
        using var replacement = CreateReplacement(file.TargetPath, file.EncodedPath,
            file.OriginalSha256, file.EncodedSha256);
        return CommitSingle(backup, replacement,
            () => ValidateQuestBoardGuard(prepared, true, cancellationToken, checkContent: true));
    });

    private void ValidateQuestBoardGuard(PreparedQuestBoardEdit prepared, bool replaced, CancellationToken token,
        bool checkContent)
    {
        token.ThrowIfCancellationRequested();
        RequireGameStopped();
        var gameHash = ValidateTownSnapshot(prepared.Profile, prepared.Content);
        foreach (var name in QuestBoardSaveNames)
        {
            if (!prepared.SourceHashes.TryGetValue(name, out var original)) throw new InvalidDataException("Incomplete quest board save guard.");
            var expected = replaced && name == prepared.File.FileName ? prepared.File.EncodedSha256 : original;
            if (ReadTownSaveHash(prepared.Profile, name, gameHash) != expected)
                throw new InvalidOperationException(EditorText.Get("QuestBoard_SaveChanged"));
        }
        if (checkContent && ProfileCatalogContentFingerprint.Capture(prepared.Content.Sources, token) != prepared.ContentFingerprint)
            throw new InvalidOperationException(EditorText.Get("QuestBoard_DefinitionChanged"));
    }
}
