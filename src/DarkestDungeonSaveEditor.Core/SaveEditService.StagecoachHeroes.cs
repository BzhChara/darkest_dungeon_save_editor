using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DarkestDungeonSaveEditor.Core;

public sealed partial class SaveEditService
{
    public Task<PreparedStagecoachHeroEdit> PrepareStagecoachHeroesAsync(
        SaveProfile profile, IReadOnlyList<HeroClassDefinition> heroes, int level,
        IReadOnlyCollection<string> selectedQuirks, HeroClassCatalogResult expectedCatalog,
        ActiveContentSnapshot activeContent, CancellationToken cancellationToken = default)
    {
        if (heroes.Count == 0) throw new InvalidOperationException(EditorText.Get("MainWindow_CatalogInteraction_001"));
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var candidates = new List<GeneratedStagecoachHeroCandidate>(heroes.Count);
        foreach (var hero in heroes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ids.Add(hero.Id)) throw new InvalidOperationException(EditorText.Format("MultiSelection_Duplicate", hero.Id));
            try
            {
                candidates.Add(StagecoachHeroCandidateFactory.Generate(expectedCatalog, hero,
                    RandomNumberGenerator.GetInt32(int.MaxValue), level, selectedQuirks));
            }
            catch (InvalidOperationException error) when (heroes.Count > 1)
            {
                throw new InvalidOperationException($"{hero.Id} · {error.Message}", error);
            }
        }
        return PrepareCandidatesAsync(profile, candidates, expectedCatalog, activeContent, cancellationToken);
    }

    public Task<PreparedStagecoachHeroEdit> PrepareStagecoachHeroEditAsync(
        SaveProfile profile,
        GeneratedStagecoachHeroCandidate generatedCandidate,
        HeroClassCatalogResult expectedCatalog,
        ActiveContentSnapshot activeContent,
        CancellationToken cancellationToken = default) =>
        PrepareCandidatesAsync(profile, [generatedCandidate], expectedCatalog, activeContent, cancellationToken);

    private async Task<PreparedStagecoachHeroEdit> PrepareCandidatesAsync(SaveProfile profile,
        IReadOnlyList<GeneratedStagecoachHeroCandidate> candidates, HeroClassCatalogResult expectedCatalog,
        ActiveContentSnapshot activeContent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(expectedCatalog);
        ArgumentNullException.ThrowIfNull(activeContent);
        ValidateProfile(profile);
        ValidateTownSnapshot(profile, activeContent);
        var expectedCatalogSha256 = ComputeHeroCatalogSha256(expectedCatalog);
        var (currentCatalog, manifestFingerprints) = ReadCatalogInputs(activeContent, HeroClassCatalog.Load);
        ValidateManifestFingerprints(
            manifestFingerprints,
            "while the hero catalog was being checked; reload the content catalog");
        if (!ComputeHeroCatalogSha256(currentCatalog).Equals(
                expectedCatalogSha256,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(EditorText.Get("Stagecoach_CatalogChanged"));
        }

        foreach (var candidate in candidates)
        {
            ArgumentNullException.ThrowIfNull(candidate);
            ValidateGeneratedStagecoachCandidate(currentCatalog, candidate);
        }
        var contentGuard = new PreparedStagecoachContentGuard(
            activeContent.SourceGameSha256,
            activeContent.GameMode,
            activeContent.Sources.ToArray(),
            expectedCatalogSha256,
            manifestFingerprints) { Resolution = activeContent.Resolution };

        var townTargetPath = GetProfileSavePath(profile, "persist.town.json");
        var rosterTargetPath = GetProfileSavePath(profile, "persist.roster.json");
        var upgradesTargetPath = GetProfileSavePath(profile, "persist.upgrades.json");
        ValidateRequiredSaveFile(townTargetPath, "persist.town.json");
        ValidateRequiredSaveFile(rosterTargetPath, "persist.roster.json");
        ValidateRequiredSaveFile(upgradesTargetPath, "persist.upgrades.json");

        var townOriginalHash = ComputeSha256(townTargetPath);
        var rosterOriginalHash = ComputeSha256(rosterTargetPath);
        var upgradesOriginalHash = ComputeSha256(upgradesTargetPath);
        var sessionId = $"{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}";
        var workspace = Path.Combine(_locations.WorkspaceDirectory, sessionId);
        var sourceDirectory = Path.Combine(workspace, "source");
        var decodedDirectory = Path.Combine(workspace, "decoded");
        var encodedDirectory = Path.Combine(workspace, "encoded");
        var roundTripDirectory = Path.Combine(workspace, "roundtrip");
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(decodedDirectory);
        Directory.CreateDirectory(encodedDirectory);
        Directory.CreateDirectory(roundTripDirectory);

        var townSourceCopy = Path.Combine(sourceDirectory, "persist.town.json");
        var rosterSourceCopy = Path.Combine(sourceDirectory, "persist.roster.json");
        var upgradesSourceCopy = Path.Combine(sourceDirectory, "persist.upgrades.json");
        var townDecodedPath = Path.Combine(decodedDirectory, "persist.town.json");
        var rosterDecodedPath = Path.Combine(decodedDirectory, "persist.roster.json");
        var upgradesDecodedPath = Path.Combine(decodedDirectory, "persist.upgrades.json");
        var townProposedPath = Path.Combine(decodedDirectory, "persist.town.proposed.json");
        var rosterProposedPath = Path.Combine(decodedDirectory, "persist.roster.proposed.json");
        var upgradesProposedPath = Path.Combine(decodedDirectory, "persist.upgrades.proposed.json");
        var townEncodedPath = Path.Combine(encodedDirectory, "persist.town.json");
        var rosterEncodedPath = Path.Combine(encodedDirectory, "persist.roster.json");
        var upgradesEncodedPath = Path.Combine(encodedDirectory, "persist.upgrades.json");
        var townRoundTripPath = Path.Combine(roundTripDirectory, "persist.town.json");
        var rosterRoundTripPath = Path.Combine(roundTripDirectory, "persist.roster.json");
        var upgradesRoundTripPath = Path.Combine(roundTripDirectory, "persist.upgrades.json");

        File.Copy(townTargetPath, townSourceCopy, overwrite: false);
        File.Copy(rosterTargetPath, rosterSourceCopy, overwrite: false);
        File.Copy(upgradesTargetPath, upgradesSourceCopy, overwrite: false);
        ValidateUnchangedDuringCopy(townTargetPath, townSourceCopy, townOriginalHash, "town");
        ValidateUnchangedDuringCopy(rosterTargetPath, rosterSourceCopy, rosterOriginalHash, "roster");
        ValidateUnchangedDuringCopy(
            upgradesTargetPath,
            upgradesSourceCopy,
            upgradesOriginalHash,
            "upgrades");

        await _codec.DecodeAsync(townSourceCopy, townDecodedPath, cancellationToken).ConfigureAwait(false);
        await _codec.DecodeAsync(rosterSourceCopy, rosterDecodedPath, cancellationToken).ConfigureAwait(false);
        await _codec.DecodeAsync(upgradesSourceCopy, upgradesDecodedPath, cancellationToken).ConfigureAwait(false);
        var updatedTown = JsonSupport.ReadObject(townDecodedPath);
        var updatedRoster = JsonSupport.ReadObject(rosterDecodedPath);
        var updatedUpgrades = JsonSupport.ReadObject(upgradesDecodedPath);
        // Manual candidates share the exact selected quirks. Count the batch against the original roster once.
        var quirkLimits = StagecoachHeroSaveEditor.AnalyzeQuirkLimits(
                updatedTown, updatedRoster, candidates[0].Candidate, currentCatalog.InitialQuirks)
            .Select(limit => limit with { ResultingHeroes = limit.ExistingHeroes + candidates.Count }).ToArray();
        var changes = new List<StagecoachHeroChange>(candidates.Count);
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pool = StagecoachHeroSaveEditor.RecruitPool(candidate.Candidate);
            var mutation = StagecoachHeroSaveEditor.AddCandidateInPlace(updatedTown, updatedRoster, updatedUpgrades,
                candidate.Candidate, candidate.UpgradePurchases, pool);
            changes.Add(new(candidate.Preview, mutation with { QuirkLimits = quirkLimits }));
        }
        JsonSupport.WriteObject(townProposedPath, updatedTown);
        JsonSupport.WriteObject(rosterProposedPath, updatedRoster);
        JsonSupport.WriteObject(upgradesProposedPath, updatedUpgrades);

        await _codec.EncodeAsync(
            upgradesProposedPath,
            upgradesEncodedPath,
            upgradesSourceCopy,
            cancellationToken).ConfigureAwait(false);
        await _codec.EncodeAsync(
            rosterProposedPath,
            rosterEncodedPath,
            rosterSourceCopy,
            cancellationToken).ConfigureAwait(false);
        await _codec.EncodeAsync(
            townProposedPath,
            townEncodedPath,
            townSourceCopy,
            cancellationToken).ConfigureAwait(false);
        await _codec.DecodeAsync(
            upgradesEncodedPath,
            upgradesRoundTripPath,
            cancellationToken).ConfigureAwait(false);
        await _codec.DecodeAsync(rosterEncodedPath, rosterRoundTripPath, cancellationToken).ConfigureAwait(false);
        await _codec.DecodeAsync(townEncodedPath, townRoundTripPath, cancellationToken).ConfigureAwait(false);

        var upgradesRoundTripRoot = JsonSupport.ReadObject(upgradesRoundTripPath);
        var rosterRoundTripRoot = JsonSupport.ReadObject(rosterRoundTripPath);
        var townRoundTripRoot = JsonSupport.ReadObject(townRoundTripPath);
        var townWasDson = DsonSaveCodec.IsDson(townSourceCopy);
        var rosterWasDson = DsonSaveCodec.IsDson(rosterSourceCopy);
        var upgradesWasDson = DsonSaveCodec.IsDson(upgradesSourceCopy);
        if (!JsonNode.DeepEquals(updatedUpgrades, upgradesRoundTripRoot) ||
            !JsonNode.DeepEquals(updatedRoster, rosterRoundTripRoot) ||
            !JsonNode.DeepEquals(updatedTown, townRoundTripRoot))
        {
            throw new InvalidDataException(
                "DSON roundtrip validation failed for the prepared stagecoach town/roster/upgrades edit.");
        }

        if ((townWasDson && !RevisionMatches(townSourceCopy, townEncodedPath)) ||
            (rosterWasDson && !RevisionMatches(rosterSourceCopy, rosterEncodedPath)) ||
            (upgradesWasDson && !RevisionMatches(upgradesSourceCopy, upgradesEncodedPath)))
        {
            throw new InvalidDataException(
                "An encoded stagecoach save did not preserve its original DSON revision bytes.");
        }

        ValidateStagecoachContentGuard(profile, contentGuard, checkContent: true);

        var prepared = new PreparedStagecoachHeroEdit(
            sessionId,
            profile,
            changes,
            contentGuard,
            workspace,
            new PreparedSaveFile(
                "persist.town.json",
                townTargetPath,
                townSourceCopy,
                townProposedPath,
                townEncodedPath,
                townRoundTripPath,
                townOriginalHash,
                ComputeSha256(townEncodedPath),
                townWasDson),
            new PreparedSaveFile(
                "persist.roster.json",
                rosterTargetPath,
                rosterSourceCopy,
                rosterProposedPath,
                rosterEncodedPath,
                rosterRoundTripPath,
                rosterOriginalHash,
                ComputeSha256(rosterEncodedPath),
                rosterWasDson),
            new PreparedSaveFile(
                "persist.upgrades.json",
                upgradesTargetPath,
                upgradesSourceCopy,
                upgradesProposedPath,
                upgradesEncodedPath,
                upgradesRoundTripPath,
                upgradesOriginalHash,
                ComputeSha256(upgradesEncodedPath),
                upgradesWasDson),
            DateTime.UtcNow);
        WriteJson(Path.Combine(workspace, "session.json"), prepared);
        return prepared;
    }

    private static void ValidateStagecoachContentGuard(
        SaveProfile profile,
        PreparedStagecoachContentGuard contentGuard,
        bool checkContent)
    {
        ActiveContentResolver.ValidateSourceBindings(contentGuard.Resolution, contentGuard.Sources);
        var gameSavePath = Path.Combine(profile.ProfileDirectory, "persist.game.json");
        if (!File.Exists(gameSavePath) ||
            !ComputeSha256(gameSavePath).Equals(
                contentGuard.SourceGameSha256,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The active Mod/DLC configuration changed after the hero preview; prepare a new preview.");
        }

        // Keep source bindings and the game save current between replacements.
        // A failed closing catalog check still rolls back all three files.
        if (!checkContent) return;
        var currentSnapshot = new ActiveContentSnapshot(
            profile,
            contentGuard.GameMode,
            contentGuard.Sources,
            [],
            string.Empty,
            string.Empty,
            0,
            contentGuard.SourceGameSha256) { Resolution = contentGuard.Resolution };
        var (currentCatalog, _) = ReadCatalogInputs(currentSnapshot, HeroClassCatalog.Load,
            contentGuard.ManifestFingerprints, "after the hero preview; prepare a new preview");
        ValidateManifestFingerprints(
            contentGuard.ManifestFingerprints,
            "while the hero preview was being revalidated; prepare a new preview");
        if (!ComputeHeroCatalogSha256(currentCatalog).Equals(
                contentGuard.HeroCatalogSha256,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(EditorText.Get("Stagecoach_PreviewChanged"));
        }
    }

    private static void ValidateGeneratedStagecoachCandidate(
        HeroClassCatalogResult catalog,
        GeneratedStagecoachHeroCandidate generatedCandidate)
    {
        var heroClassId = JsonSupport.ReadString(generatedCandidate.Candidate, "heroClass");
        var heroClass = catalog.HeroClasses.SingleOrDefault(item =>
            item.Id.Equals(heroClassId, StringComparison.Ordinal));
        if (heroClass is null ||
            !generatedCandidate.Preview.HeroClass.Equals(heroClassId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The generated stagecoach candidate does not match an exact active hero class definition.");
        }

        var levelProfile = heroClass.LevelProfiles.SingleOrDefault(profile =>
            profile.ResolveLevel == generatedCandidate.Preview.ResolveLevel);
        if (levelProfile is null ||
            levelProfile.ResolveXp != generatedCandidate.Preview.ResolveXp ||
            levelProfile.WeaponRank != generatedCandidate.Preview.WeaponRank ||
            levelProfile.ArmourRank != generatedCandidate.Preview.ArmourRank)
        {
            throw new InvalidOperationException(
                "The generated stagecoach candidate no longer matches the active hero level template.");
        }

        var expectedPurchases = StagecoachHeroCandidateFactory.BuildUpgradePurchases(
            heroClass,
            levelProfile.ResolveLevel);
        if (!expectedPurchases.SequenceEqual(generatedCandidate.UpgradePurchases))
        {
            throw new InvalidOperationException(
                "The generated stagecoach candidate no longer matches the active all-skill upgrade plan.");
        }
        HeroEquipmentProgression.Validate(heroClass, levelProfile, expectedPurchases);
        var quirks = JsonSupport.RequireObject(generatedCandidate.Candidate, "quirks");
        StagecoachHeroCandidateFactory.ValidateInitialQuirkSelection(
            catalog, heroClass, levelProfile.ResolveLevel,
            quirks.Select(quirk => quirk.Key).ToArray());
        foreach (var (id, state) in quirks)
        {
            var evolution = catalog.InitialQuirks.Single(quirk => quirk.Id.Equals(id, StringComparison.Ordinal)).Evolution;
            var minimum = evolution?.DurationMin ?? 0;
            var maximum = evolution?.DurationMax ?? 0;
            if (state is not JsonObject quirkState ||
                quirkState["evolution_duration_remaining"] is not JsonValue duration ||
                !duration.TryGetValue<int>(out var remaining) || remaining < minimum || remaining > maximum)
                throw new InvalidOperationException(
                    EditorText.Format("SaveEditService_StagecoachHeroes_001", id, minimum, maximum));
        }
    }

    private static string ComputeHeroCatalogSha256(HeroClassCatalogResult catalog)
    {
        // Source labels and restriction messages may be translated at load time
        // or on display. Compare their underlying sources, rules and outcomes.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            catalog.GameMode,
            catalog.ResolveLevelThresholds,
            HeroClasses = catalog.HeroClasses.Select(hero => new
            {
                hero.Id, hero.Source, hero.SourcePath, hero.AllSources, hero.HasProviderConflict, hero.LocalizedName,
                hero.CanSelectCombatSkills, hero.SelectedCombatSkillsMax, hero.Generation, hero.BaseHp,
                hero.LevelProfiles, hero.Equipment, hero.ColourVariationCount,
                hero.CombatSkillIds, hero.SingleLevelCombatSkillIds, hero.GuaranteedCombatSkillIds,
                hero.CombatSkillSelection, hero.CombatSkillLevels, hero.ClassCampingSkillIds,
                hero.SharedCampingSkillIds, hero.CampingSkillsComplete, hero.IncompatibleInitialQuirkIds,
                hero.RecruitEvents, hero.RuntimeQuirkSignals,
                ProgressionSupported = string.IsNullOrWhiteSpace(hero.ProgressionUnsupportedReason),
                UpgradeTrees = hero.UpgradeTrees.Select(tree => new
                {
                    tree.Id, tree.Kind, tree.Source, tree.SourcePath, tree.Requirements,
                    Supported = string.IsNullOrWhiteSpace(tree.UnsupportedReason)
                }),
                GenerationAvailability = hero.GenerationAvailability.Select(level => new { level.ResolveLevel, level.CanGenerate })
            }),
            catalog.RecruitEvents,
            InitialQuirks = catalog.InitialQuirks.Select(quirk => new
            {
                quirk.Id, quirk.Source, quirk.SourcePath, quirk.AllSources, quirk.LocalizedName,
                quirk.Kind, quirk.IsPositive, quirk.RandomChance, quirk.IsDisease, quirk.Evolution,
                quirk.IncompatibleQuirkIds, quirk.MaxHpModifiers, quirk.IsNaturalRandomEligible,
                quirk.WriteStatus, quirk.DefinitionLimit, quirk.ValidationErrors, quirk.UnverifiedMaxHp
            }),
            catalog.InitialQuirkLimits,
            catalog.HeroNames
        }, JsonSupport.SerializerOptions);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

}
