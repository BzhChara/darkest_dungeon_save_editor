using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public sealed partial class SaveEditService
{
    private const string RosterFile = "persist.roster.json";

    public async Task<PreparedRosterEdit> PrepareRosterEditAsync(ProfileCatalogState snapshot, HeroRoster roster,
        RosterEdit request, CancellationToken token = default)
    {
        RequireGameStopped();
        var content = snapshot.Content;
        var profile = content.Profile;
        ValidateProfile(profile);
        ValidateActiveContentSnapshot(profile, content);
        if (!roster.Matches(snapshot) || snapshot.FileHashes.GetValueOrDefault(RosterFile) is not { } original)
            throw new InvalidOperationException(EditorText.Get("Roster_Changed"));

        var session = $"{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}";
        var workspace = Path.Combine(_locations.WorkspaceDirectory, session);
        foreach (var folder in new[] { "source", "decoded", "proposed", "encoded", "roundtrip" })
            Directory.CreateDirectory(Path.Combine(workspace, folder));

        async Task<JsonObject> CopyAndReadAsync(string name, string hash)
        {
            var live = GetProfileSavePath(profile, name);
            var copy = Path.Combine(workspace, "source", name);
            var decoded = Path.Combine(workspace, "decoded", name);
            File.Copy(live, copy);
            ValidateUnchangedDuringCopy(live, copy, hash, name);
            await _codec.DecodeAsync(copy, decoded, token).ConfigureAwait(false);
            return JsonSupport.ReadObject(decoded);
        }

        var document = await CopyAndReadAsync(RosterFile, original).ConfigureAwait(false);
        string? townHash = null;
        JsonObject? town = null;
        if (request.Additions is { Count: > 0 } ids &&
            roster.Catalog.InitialQuirks.Any(q => q.DefinitionLimit > 0 && ids.Contains(q.Id)))
        {
            townHash = snapshot.FileHashes.GetValueOrDefault("persist.town.json")
                ?? throw new InvalidOperationException(EditorText.Get("Roster_Changed"));
            town = await CopyAndReadAsync("persist.town.json", townHash).ConfigureAwait(false);
        }
        var warnings = RosterMutation.Apply(document, roster, request, town);
        var source = Path.Combine(workspace, "source", RosterFile);
        var proposed = Path.Combine(workspace, "proposed", RosterFile);
        var encoded = Path.Combine(workspace, "encoded", RosterFile);
        var roundTrip = Path.Combine(workspace, "roundtrip", RosterFile);
        JsonSupport.WriteObject(proposed, document);
        await _codec.EncodeAsync(proposed, encoded, source, token).ConfigureAwait(false);
        await _codec.DecodeAsync(encoded, roundTrip, token).ConfigureAwait(false);
        var isDson = DsonSaveCodec.IsDson(source);
        var verified = JsonSupport.ReadObject(roundTrip);
        if ((isDson && !RevisionMatches(source, encoded)) || !JsonNode.DeepEquals(document, verified))
            throw new InvalidDataException(EditorText.Get("Roster_RoundTrip"));

        var preview = RosterMutation.Preview(verified, snapshot, roster, request, warnings);
        var file = new PreparedSaveFile(RosterFile, GetProfileSavePath(profile, RosterFile), source,
            proposed, encoded, roundTrip, original, ComputeSha256(encoded), isDson);
        var prepared = new PreparedRosterEdit(session, profile, preview, content, snapshot.ContentFingerprint, townHash, file);
        ValidateRosterInputs(prepared, token);
        if (!string.Equals(ComputeSha256(file.TargetPath), original, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(EditorText.Get("Roster_Changed"));
        WriteJson(Path.Combine(workspace, "session.json"), prepared);
        return prepared;
    }

    public Task<SaveCommitResult> CommitAsync(PreparedRosterEdit prepared, CancellationToken token = default) =>
        CommitAsTask(() =>
        {
            var file = prepared.File;
            ValidatePreparedFile(prepared.Profile, file, RosterFile);
            return CommitSingleFile(prepared.Profile, prepared.SessionId, "edit-roster", prepared.Preview,
                file.TargetPath, file.EncodedPath, file.OriginalSha256, file.EncodedSha256, [],
                prepared.TownHash is null ? [] : [GetProfileSavePath(prepared.Profile, "persist.town.json")],
                () => ValidateRosterInputs(prepared, token));
        });

    private void ValidateRosterInputs(PreparedRosterEdit prepared, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RequireGameStopped();
        ValidateActiveContentSnapshot(prepared.Profile, prepared.Content);
        if (prepared.TownHash is { } town && !string.Equals(
                ComputeSha256(GetProfileSavePath(prepared.Profile, "persist.town.json")), town, StringComparison.OrdinalIgnoreCase) ||
            ProfileCatalogContentFingerprint.Capture(prepared.Content.Sources, token) != prepared.ContentFingerprint)
            throw new InvalidOperationException(EditorText.Get("Roster_Changed"));
    }
}
