namespace DarkestDungeonSaveEditor.Core;

public sealed partial class SaveEditService
{
    public Task<MultiFileSaveCommitResult> CommitAsync(
        PreparedStagecoachHeroEdit prepared,
        CancellationToken cancellationToken = default) => CommitAsTask(() =>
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
        var details = prepared.Changes.Select(c => new
        {
            c.Preview.CandidateGuid,
            c.Preview.HeroClass,
            targetPool = c.Preview.TargetPool.ToString(),
            resolveXp = c.Preview.ResolveXp,
            weaponRank = c.Preview.WeaponRank,
            armourRank = c.Preview.ArmourRank,
            upgradePurchaseCount = c.Preview.UpgradePurchaseCount
        }).ToArray();
        return CommitFiles(prepared.Profile, prepared.SessionId, "add-stagecoach-hero", files,
            details.Length == 1 ? details[0] : new { heroes = details }, (replaced, checkContent) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateStagecoachContentGuard(prepared.Profile, prepared.ContentGuard, checkContent);
            if (replaced.Count != 0) return;
            foreach (var file in files)
            {
                if (!ComputeSha256(file.TargetPath).Equals(file.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"The live {file.FileName} save changed after preview. Prepare a new preview.");
                if (checkContent && !ComputeSha256(file.EncodedPath).Equals(file.EncodedSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"The prepared encoded {file.FileName} save changed after validation.");
            }
        }, stateDetails: details.Length == 1
            ? new { details[0].CandidateGuid, details[0].targetPool }
            : new { heroes = details.Select(hero => new { hero.CandidateGuid, hero.targetPool }) },
           resultOrder: [prepared.TownFile, prepared.RosterFile, prepared.UpgradesFile]);
    });
}
