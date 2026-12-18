namespace DarkestDungeonSaveEditor.Core;

public sealed partial class SaveEditService
{
    public async Task<MultiFileSaveCommitResult> CommitAsync(
        PreparedStagecoachHeroEdit prepared,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        cancellationToken.ThrowIfCancellationRequested();
        RequireGameStopped();
        ValidateProfile(prepared.Profile);
        ValidatePreparedFile(prepared.Profile, prepared.TownFile, "persist.town.json");
        ValidatePreparedFile(prepared.Profile, prepared.RosterFile, "persist.roster.json");
        ValidatePreparedFile(prepared.Profile, prepared.UpgradesFile, "persist.upgrades.json");

        // Publish the candidate in town last, after the upgrades and the roster GUID.
        var files = new[] { prepared.UpgradesFile, prepared.RosterFile, prepared.TownFile };
        var pool = prepared.Preview.TargetPool.ToString();
        await Task.CompletedTask.ConfigureAwait(false);
        return CommitFiles(prepared.Profile, prepared.SessionId, "add-stagecoach-hero", files, new
        {
            prepared.Preview.CandidateGuid,
            prepared.Preview.HeroClass,
            targetPool = pool,
            resolveXp = prepared.Preview.ResolveXp,
            weaponRank = prepared.Preview.WeaponRank,
            armourRank = prepared.Preview.ArmourRank,
            upgradePurchaseCount = prepared.Preview.UpgradePurchaseCount
        }, (replaced, checkContent) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateStagecoachContentGuard(prepared.Profile, prepared.ContentGuard);
            if (replaced.Count != 0) return;
            foreach (var file in files)
            {
                if (!ComputeSha256(file.TargetPath).Equals(file.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"The live {file.FileName} save changed after preview. Prepare a new preview.");
                if (checkContent && !ComputeSha256(file.EncodedPath).Equals(file.EncodedSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"The prepared encoded {file.FileName} save changed after validation.");
            }
        }, stateDetails: new { prepared.Preview.CandidateGuid, targetPool = pool },
           resultOrder: [prepared.TownFile, prepared.RosterFile, prepared.UpgradesFile]);
    }
}
