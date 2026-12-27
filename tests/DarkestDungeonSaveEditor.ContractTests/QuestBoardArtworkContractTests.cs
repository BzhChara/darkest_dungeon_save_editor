using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DarkestDungeonSaveEditor.App;

internal static partial class ContractSuite
{
    private const string BoardArtRoot = "campaign/town/quest_select/";

    private static void WriteBoardTestImage(string path, int width, int height, byte red, int opaqueSide = 0)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var offset = (y * width + x) * 4;
                pixels[offset + 2] = red;
                pixels[offset + 3] = (byte)(opaqueSide == 0 || (opaqueSide < 0 ? x < width / 2 : x >= width / 2) ? 255 : 0);
            }
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static async Task RunQuestBoardArtworkRefreshAsync(ContractFixture f, ProfileCatalogSnapshotReader reader)
    {
        // Presentation-only resources in the isolated fixture: no player save,
        // installed Mod or natural quest-generation rule is modified.
        var baseSnapshot = await reader.ReadAsync(refreshContent: true);
        var rewardPath = baseSnapshot.QuestBoard!.Quests[0].Rewards[0].IconPath;
        var framePath = BoardArtRoot + "quest_select_length_generated_1.png";
        var backgroundPath = BoardArtRoot + "quest_select.background.png";
        var paths = new[] { backgroundPath, BoardArtRoot + "quest_select.questverbose_bg.png",
            BoardArtRoot + "quest_select_selected.png", BoardArtRoot + "dungeon_progressionbar.png",
            BoardArtRoot + "quest_select_explore_3.png", framePath, rewardPath };
        foreach (var path in paths) WriteBoardTestImage(Path.Combine(f.ActiveWorkshopRoot, path), 40, 40, 32);
        WriteBoardTestImage(Path.Combine(f.GameRoot, backgroundPath), 1920, 1080, 16);
        var manifest = Path.Combine(f.ActiveWorkshopRoot, "modfiles.txt");
        foreach (var path in paths)
            File.AppendAllText(manifest, $"\n{path} {new FileInfo(Path.Combine(f.ActiveWorkshopRoot, path)).Length}\n");
        var before = await reader.ReadAsync(refreshContent: true);
        foreach (var path in paths)
        {
            var fullPath = Path.Combine(f.ActiveWorkshopRoot, path);
            var time = File.GetLastWriteTimeUtc(fullPath);
            WriteBoardTestImage(fullPath, 40, 40, 64);
            File.SetLastWriteTimeUtc(fullPath, time);
            var after = await reader.ReadAsync(refreshContent: true);
            Assert(after.QuestBoardArtworkFingerprint != before.QuestBoardArtworkFingerprint &&
                   after.ContentFingerprint == before.ContentFingerprint &&
                   ProfileCatalogSnapshotReader.HashesEqual(after.FileHashes, before.FileHashes) &&
                   !ReferenceEquals(after.QuantityItems, before.QuantityItems) && !ReferenceEquals(after.QuestBoard, before.QuestBoard),
                $"Replacing used artwork at {path} must refresh the board and common catalogs without changing saves.");
            Assert(QuestBoardArtwork.Capture(after.Content.Sources, after.QuestBoard, after.QuestBoardCatalog) == after.QuestBoardArtworkFingerprint,
                "The published art fingerprint must describe the same resolved paths used by rendering.");
            var quiet = await reader.ReadAsync(refreshContent: true);
            Assert(ReferenceEquals(after.QuestBoard, quiet.QuestBoard) && ReferenceEquals(after.QuestBoardCatalog, quiet.QuestBoardCatalog),
                "Unchanged artwork must not repeatedly rebuild snapshots.");
            before = after;
        }

        // An unregistered Mod file and an unused reward must not enter the art dependency set.
        WriteBoardTestImage(Path.Combine(f.ActiveWorkshopRoot, BoardArtRoot + "quest_select.icon.png"), 40, 40, 64);
        WriteBoardTestImage(Path.Combine(f.GameRoot, "panels/icons_equip/trinket/inv_trinket+unused_art_fixture.png"), 40, 40, 64);
        Assert(ReferenceEquals(before.QuestBoard, (await reader.ReadAsync(refreshContent: true)).QuestBoard),
            "Unused or unregistered artwork must not trigger a refresh.");
        // An existing lower-priority image is irrelevant while a registered Mod wins.
        WriteBoardTestImage(Path.Combine(f.GameRoot, backgroundPath), 1920, 1080, 48);
        Assert(ReferenceEquals(before.QuestBoard, (await reader.ReadAsync(refreshContent: true)).QuestBoard),
            "Changes to a shadowed image must not replace the effective provider.");

        var winnerPath = Path.Combine(f.ActiveWorkshopRoot, backgroundPath);
        File.Delete(winnerPath);
        var missing = await reader.ReadAsync(refreshContent: true);
        Assert(missing.QuestBoardArtworkFingerprint != before.QuestBoardArtworkFingerprint &&
               missing.QuestBoard!.ImagePaths[backgroundPath] == Path.GetFullPath(winnerPath),
            "A deleted registered winner must refresh its missing state without reviving the base image.");
        WriteBoardTestImage(winnerPath, 1920, 1080, 64);
        var recovered = await reader.ReadAsync(refreshContent: true);
        Assert(recovered.QuestBoardArtworkFingerprint != missing.QuestBoardArtworkFingerprint,
            "Restoring a missing provider at the same path must refresh it.");

        // A plot icon newly added to a physical directory changes the preferred icon.
        var plotIcon = BoardArtRoot + "quest_select_plot_tutorial_crypts.png";
        WriteBoardTestImage(Path.Combine(f.GameRoot, plotIcon), 48, 48, 64);
        var dedicated = await reader.ReadAsync(refreshContent: true);
        Assert(dedicated.QuestBoard!.Quests[1].IconPath == plotIcon,
            "A previously absent dedicated plot image must be discovered without changing the save.");
        File.Delete(Path.Combine(f.GameRoot, plotIcon));
        var fallback = await reader.ReadAsync(refreshContent: true);
        Assert(fallback.QuestBoard!.Quests[1].IconPath == BoardArtRoot + "quest_select_explore_1.png",
            "Deleting a physical plot override must restore the ordinary plot-type image lookup.");

        // Supply the picker with a real type and goal, plus an excluded plot with its own image.
        var goalsPath = WriteMultiMash(f.GameRoot, "campaign/quest/art.quest.types.json", """
            {"types":[{"id":"explore","goal_lists":[]}],
             "goals":[{"id":"explore_all_rooms","type":"explore_room","data":{"percentage":0.9}}]}
            """);
        var pickerDefinition = WriteMultiMash(f.GameRoot, "campaign/quest/art.quest.plot_quests.json", """
        {"plot_quests":[{"id":"art_picker_only","quest":{"type":"explore","dungeon":"crypts",
          "difficulty":1,"length":1,"goal_ids":["explore_all_rooms"]}},
          {"id":"art_excluded","quest":{"type":"explore","dungeon":"crypts",
          "difficulty":1,"length":1,"goal_ids":["missing_goal"]}},
          {"id":"plot_tutorial_crypts","quest":{"type":"explore","dungeon":"crypts",
          "difficulty":1,"length":1,"goal_ids":["explore_all_rooms"]}}]}
        """);
        var pickerPath = Path.Combine(f.GameRoot, BoardArtRoot + "quest_select_art_picker_only.png");
        const string excludedIcon = BoardArtRoot + "quest_select_art_excluded.png";
        var excludedPath = Path.Combine(f.GameRoot, excludedIcon);
        WriteBoardTestImage(excludedPath, 48, 48, 32);
        WriteBoardTestImage(pickerPath, 48, 48, 32);
        var pickerBefore = await reader.ReadAsync(refreshContent: true);
        var choices = pickerBefore.QuestBoardCatalog!;
        Assert(choices.Templates.Any(entry => entry.Quest.Id == "art_picker_only" && entry.UnavailableReason.Length == 0),
            "The refresh contract must include an available choice absent from the saved board.");
        var excluded = choices.Templates.Single(entry => entry.Quest.Id == "art_excluded");
        Assert(excluded.UnavailableReason.Length > 0 && !choices.ImagePaths.ContainsKey(excludedIcon) &&
               !QuestBoardEditCatalog.Load(pickerBefore.Content).ImagePaths.ContainsKey(excludedIcon),
            "Standalone and synchronized pickers must omit images used only by excluded choices.");
        WriteBoardTestImage(excludedPath, 64, 64, 64);
        using (File.Open(excludedPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var unchanged = await reader.ReadAsync(refreshContent: true);
            Assert(ReferenceEquals(unchanged.QuestBoardCatalog, choices) &&
                   unchanged.QuestBoardArtworkFingerprint == pickerBefore.QuestBoardArtworkFingerprint,
                "Checking an excluded choice must not read its image or invalidate the catalog.");
        }
        var saved = pickerBefore.QuestBoard! with { Quests = [excluded.Quest] };
        var visible = QuestBoardArtwork.Refresh(pickerBefore.Content.Sources, saved, choices);
        Assert(visible.Board.Quests.Single().IconPath == excludedIcon &&
               QuestBoardArtwork.CaptureResolved(visible.Board, visible.Catalog).Images.ContainsKey(excludedIcon),
            "A saved plot still needs its own image even if it cannot be created again.");
        WriteBoardTestImage(pickerPath, 64, 64, 64);
        var pickerAfter = await reader.ReadAsync(refreshContent: true);
        Assert(pickerAfter.QuestBoardArtworkFingerprint != pickerBefore.QuestBoardArtworkFingerprint &&
               pickerAfter.ContentFingerprint == pickerBefore.ContentFingerprint &&
               !ReferenceEquals(pickerAfter.QuestBoardCatalog, pickerBefore.QuestBoardCatalog),
            "Picker-only artwork must invalidate the available-choice image cache too.");

        // A local commit adopts the new save and retains the previously checked artwork.
        var questPath = Path.Combine(f.ProfileRoot, "persist.quest.json");
        var artSave = Path.Combine(f.RunRoot, "art-save-refresh.json");
        await f.Codec.DecodeAsync(questPath, artSave);
        var questSave = JsonSupport.ReadObject(artSave);
        questSave["base_root"]!["quests"]!["0"]!["completion_reward"]!["items_definition"]!["items"]!["0"]!["amount"] = 6501;
        File.WriteAllText(artSave, questSave.ToJsonString());
        await f.Codec.EncodeAsync(artSave, questPath, null);
        ProfileCatalogCommit BoardCommit(ProfileCatalogSnapshot prior) => new(f.ProfileRoot,
            [new SaveFileCommitResult("persist.quest.json", questPath, prior.FileHashes["persist.quest.json"]!, ComputeSha256(questPath))]);
        WriteBoardTestImage(pickerPath, 64, 64, 72);
        ProfileCatalogSnapshot local;
        using (File.Open(winnerPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            local = await reader.RefreshCommittedAsync(BoardCommit(pickerAfter), pickerAfter.FileHashes)
                ?? throw new InvalidOperationException("A board edit must not reopen previously checked images.");
            Assert(local.QuestBoard!.Quests[0].Rewards[0].Amount == 6501 &&
                   local.QuestBoardArtworkFingerprint == pickerAfter.QuestBoardArtworkFingerprint &&
                   ReferenceEquals(local.QuestBoardCatalog, pickerAfter.QuestBoardCatalog) &&
                   ReferenceEquals(local.QuantityItems, pickerAfter.QuantityItems),
                "A local edit must publish new rewards without adopting external changes to existing images.");
        }
        var checkedArt = await reader.ReadAsync(refreshContent: true);
        Assert(checkedArt.QuestBoardArtworkFingerprint != local.QuestBoardArtworkFingerprint &&
               !ReferenceEquals(checkedArt.QuestBoardCatalog, local.QuestBoardCatalog),
            "The next explicit check must still detect same-path picker image replacement.");

        // An added reward can request a new icon while previously unresolved
        // paths stay unresolved until the next explicit content check.
        var newReward = "panels/icons_equip/gem/inv_gem+art_fixture.png";
        WriteBoardTestImage(Path.Combine(f.GameRoot, newReward), 24, 24, 40);
        var rewards = questSave["base_root"]!["quests"]!["0"]!["completion_reward"]!["items_definition"]!["items"]!.AsObject();
        var gem = new JsonObject { ["type"] = "gem", ["id"] = "art_fixture", ["amount"] = 1 };
        rewards.Add("99", gem);
        File.WriteAllText(artSave, questSave.ToJsonString());
        await f.Codec.EncodeAsync(artSave, questPath, null);
        WriteBoardTestImage(Path.Combine(f.GameRoot, plotIcon), 48, 48, 96);
        ProfileCatalogSnapshot added;
        using (File.Open(winnerPath, FileMode.Open, FileAccess.Read, FileShare.None))
            added = await reader.RefreshCommittedAsync(BoardCommit(checkedArt), checkedArt.FileHashes)
                ?? throw new InvalidOperationException("An added reward icon should refresh locally.");
        Assert(added.QuestBoard!.ImagePaths.ContainsKey(newReward) && added.QuestBoard.Quests[1].IconPath != plotIcon &&
               ReferenceEquals(added.QuestBoardCatalog!.Templates, checkedArt.QuestBoardCatalog!.Templates) &&
               !added.QuestBoardCatalog!.ImagePaths.ContainsKey(plotIcon),
            "Only newly requested image paths should be resolved during local refresh.");
        rewards.Remove("99");
        File.WriteAllText(artSave, questSave.ToJsonString());
        await f.Codec.EncodeAsync(artSave, questPath, null);
        using (File.Open(winnerPath, FileMode.Open, FileAccess.Read, FileShare.None))
        using (File.Open(Path.Combine(f.GameRoot, newReward), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var removed = await reader.RefreshCommittedAsync(BoardCommit(added), added.FileHashes);
            Assert(removed?.QuestBoardArtworkFingerprint == checkedArt.QuestBoardArtworkFingerprint &&
                   !removed.QuestBoard!.ImagePaths.ContainsKey(newReward) &&
                   !removed.QuestBoardCatalog!.ImagePaths.ContainsKey(newReward),
                "Removing the last request must drop the reward icon and restore the previous image fingerprint.");
        }
        File.Delete(pickerPath);
        // Model a file replacement between the two independent metadata reads.
        var laterCatalog = QuestBoardEditCatalog.Load(pickerAfter.Content);
        Assert(pickerAfter.QuestBoard!.Quests[1].IconPath != plotIcon &&
               laterCatalog.Templates.Single(entry => entry.Quest.Id == "plot_tutorial_crypts").Quest.IconPath == plotIcon,
            "This fixture must represent two real reads on opposite sides of an image addition.");
        var coherent = QuestBoardArtwork.Refresh(pickerAfter.Content.Sources, pickerAfter.QuestBoard, laterCatalog);
        var rebound = QuestBoardArtwork.Refresh(pickerAfter.Content.Sources, pickerAfter.QuestBoard,
            pickerAfter.QuestBoardCatalog! with { Issues = ["obsolete artwork diagnostic"] });
        Assert(rebound.Catalog!.Templates.Single(entry => entry.Quest.Id == "plot_tutorial_crypts").Quest.IconPath == plotIcon &&
               pickerAfter.QuestBoardCatalog!.Templates.Single(entry => entry.Quest.Id == "plot_tutorial_crypts").Quest.IconPath != plotIcon &&
               !rebound.Catalog.Issues.Contains("obsolete artwork diagnostic"),
            "A fresh binding must update changed picker icons and diagnostics without editing an earlier snapshot.");
        Assert(coherent.Board.Quests[1].IconPath == plotIcon &&
               coherent.Catalog!.Templates.Single(entry => entry.Quest.Id == "plot_tutorial_crypts").Quest.IconPath == plotIcon &&
               QuestBoardArtwork.CaptureResolved(coherent.Board, coherent.Catalog).Fingerprint ==
                   QuestBoardArtwork.Capture(pickerAfter.Content.Sources, coherent.Board, coherent.Catalog),
            "Publication must unify both views' bindings before recording a fresh fingerprint.");
        // An external save-only sync still follows the full board refresh policy.
        rewards["0"]!["amount"] = 6502;
        File.WriteAllText(artSave, questSave.ToJsonString());
        await f.Codec.EncodeAsync(artSave, questPath, null);
        var saveOnly = await reader.ReadAsync();
        Assert(saveOnly.ContentFingerprint == checkedArt.ContentFingerprint &&
               !ReferenceEquals(saveOnly.QuantityItems, checkedArt.QuantityItems) &&
               !ReferenceEquals(saveOnly.QuestBoardCatalog!.Templates, checkedArt.QuestBoardCatalog!.Templates) &&
               saveOnly.QuestBoard!.Quests[1].IconPath == plotIcon &&
               saveOnly.QuestBoardCatalog!.Templates.Single(entry => entry.Quest.Id == "plot_tutorial_crypts").Quest.IconPath == plotIcon &&
               saveOnly.QuestBoardCatalog.Templates.Single(entry => entry.Quest.Id == "art_picker_only").Quest.IconPath == BoardArtRoot + "quest_select_explore_1.png",
            "Artwork discovered during a save-only board rebuild must refresh shared bindings and common definition catalogs.");
        var saveOnlyChecked = await reader.ReadAsync(refreshContent: true);
        Assert(ReferenceEquals(saveOnly.QuestBoardCatalog, saveOnlyChecked.QuestBoardCatalog),
            "An explicit check after save-only publication must see a consistent cached picker.");
        WriteBoardTestImage(pickerPath, 48, 48, 96);
        File.Delete(Path.Combine(f.GameRoot, plotIcon));
        var progressionPath = Path.Combine(f.ProfileRoot, "persist.progression.json");
        File.WriteAllText(artSave, """{"base_root":{"dungeon":{"crypts":{"xp":7}}}}""");
        await f.Codec.EncodeAsync(artSave, progressionPath, null);
        var progressionOnly = await reader.ReadAsync();
        Assert(!ReferenceEquals(progressionOnly.QuantityItems, saveOnlyChecked.QuantityItems) &&
               !ReferenceEquals(progressionOnly.QuestBoardCatalog!.Templates, saveOnlyChecked.QuestBoardCatalog!.Templates) &&
               progressionOnly.QuestBoard!.Quests[1].IconPath == BoardArtRoot + "quest_select_explore_1.png" &&
               progressionOnly.QuestBoardCatalog!.Templates.Single(entry => entry.Quest.Id == "plot_tutorial_crypts").Quest.IconPath == BoardArtRoot + "quest_select_explore_1.png" &&
               progressionOnly.QuestBoardCatalog.Templates.Single(entry => entry.Quest.Id == "art_picker_only").Quest.IconPath == BoardArtRoot + "quest_select_art_picker_only.png",
            "Progression-only refreshes must route restored/removed artwork through the common catalog rebuild too.");

        // The game can change the reward list between two town reads, without a local commit.
        rewards.Add("99", gem);
        File.WriteAllText(artSave, questSave.ToJsonString());
        await f.Codec.EncodeAsync(artSave, questPath, null);
        var extra = await reader.ReadAsync(refreshContent: true);
        Assert(extra.CatalogRevision == progressionOnly.CatalogRevision &&
            ReferenceEquals(extra.QuantityItems, progressionOnly.QuantityItems) &&
            ReferenceEquals(extra.QuestBoardCatalog!.Templates, progressionOnly.QuestBoardCatalog!.Templates) &&
            extra.QuestBoardArtworkFingerprint != progressionOnly.QuestBoardArtworkFingerprint &&
            extra.QuestBoard!.Quests[0].Rewards.Any(item => item.IconPath == newReward) &&
            extra.QuestBoard.ImagePaths.ContainsKey(newReward) && extra.QuestBoardCatalog!.ImagePaths.ContainsKey(newReward),
            "An extra reward must update both views without invalidating unrelated catalogs.");
        rewards.Remove("99");
        File.WriteAllText(artSave, questSave.ToJsonString());
        await f.Codec.EncodeAsync(artSave, questPath, null);
        ProfileCatalogSnapshot fewer;
        using (var pending = await reader.BeginReadAsync(default))
        {
            await pending.InspectAsync(new CatalogBuild(), false, default);
            await pending.BuildAsync(default);
            using (File.Open(pickerPath, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert(CaptureSaveFailure(() => pending.Validate(default)) is IOException &&
                       ReferenceEquals(reader.CurrentSnapshot, extra),
                    "A changed reward image set still requires an independent artwork check.");
            using (File.Open(pickerDefinition, FileMode.Open, FileAccess.Read, FileShare.None))
                pending.Validate(default);
            fewer = pending.Commit(default);
        }
        Assert(fewer.CatalogRevision == extra.CatalogRevision && ReferenceEquals(fewer.QuantityItems, extra.QuantityItems) &&
            ReferenceEquals(fewer.QuestBoardCatalog!.Templates, extra.QuestBoardCatalog!.Templates) &&
            fewer.QuestBoardArtworkFingerprint == progressionOnly.QuestBoardArtworkFingerprint &&
            !fewer.QuestBoard!.ImagePaths.ContainsKey(newReward) && !fewer.QuestBoardCatalog!.ImagePaths.ContainsKey(newReward) &&
            ReferenceEquals(fewer.QuestBoard, (await reader.ReadAsync(refreshContent: true)).QuestBoard),
            "Dropping the last reward request must publish a stable image set without rebuilding other catalogs.");
        Console.WriteLine("PASS: Town reward icon additions and removals update both views and reuse picker templates and other catalogs.");

        var layoutPath = WriteMultiMash(f.GameRoot, BoardArtRoot + "art.quest_select.layout.darkest",
            "quest_select_dungeon_layout_crypts: .quest_map_pos 940 220 .quest_number_of_quests_in_row 4 .has_visible_progression 1\n" +
            "quest_select_dungeon_layout_carnival: .quest_map_pos 720 130\n");
        var carnival = WriteMultiMash(f.GameRoot, "dungeons/carnival/carnival.dungeon.json",
            """{"requires_quest_to_display":true}""");
        var stringsPath = WriteMultiMash(f.GameRoot, "localization/art.string_table.xml", """
            <root><language id="english">
            <entry id="town_quest_goal_start_plural_explore_room">Explore %.0f%% of rooms.</entry>
            <entry id="str_inventory_title_trinketnew_prize">New prize</entry>
            <entry id="str_inventory_title_estateprogress_probe">Progress probe</entry>
            </language></root>
            """);
        var trinketsPath = WriteMultiMash(f.GameRoot, "trinkets/art.entries.trinkets.json", """
            {"entries":[{"id":"new_prize","rarity":"rare"}]}
            """);
        var levelsPath = WriteMultiMash(f.GameRoot, "campaign/progression/progression.json",
            """{"dungeon":{"level_threshold_table":[0,10,20]}}""");
        var layoutBefore = await VerifyProgressionRefreshAsync(f, reader, progressionPath, levelsPath, pickerPath, stringsPath);
        Assert(layoutBefore.QuestBoard!.Regions.Any(region => region.Id == "carnival") &&
            layoutBefore.QuestBoard.Quests[0].LocalizedObjective.English == "Explore 90% of rooms.",
            "The checked goal must have a real localized description.");
        File.WriteAllText(layoutPath, "quest_select_dungeon_layout_crypts: .quest_map_pos 980 240 .quest_number_of_quests_in_row 4\n");
        rewards["0"]!["amount"] = 6503;
        File.WriteAllText(artSave, questSave.ToJsonString());
        await f.Codec.EncodeAsync(artSave, questPath, null);
        ProfileCatalogSnapshot rewardOnly;
        using (File.Open(goalsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        using (File.Open(stringsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        using (File.Open(levelsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            rewardOnly = await reader.RefreshCommittedAsync(BoardCommit(layoutBefore), layoutBefore.FileHashes)
                ?? throw new InvalidOperationException("A reward change must be local.");
            Assert(rewardOnly.QuestBoard!.Quests[0].Rewards[0].Amount == 6503 &&
                rewardOnly.QuestBoard.Quests[0].LocalizedObjective == layoutBefore.QuestBoard.Quests[0].LocalizedObjective &&
                rewardOnly.QuestBoard.Regions.Single(region => region.Id == "crypts") is { X: 940, ProgressionFraction: 0.7 },
                "Local changes must keep checked goals, translations, layout and progression rules.");
        }
        rewards.Add("99", new JsonObject { ["type"] = "trinket", ["id"] = "new_prize", ["amount"] = 1 });
        File.WriteAllText(artSave, questSave.ToJsonString());
        await f.Codec.EncodeAsync(artSave, questPath, null);
        using (File.Open(stringsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var unreadable = await reader.RefreshCommittedAsync(BoardCommit(rewardOnly), rewardOnly.FileHashes);
            Assert(unreadable is null, "An unreadable new translation must not be cached as a missing key.");
        }
        ProfileCatalogSnapshot prize;
        using (File.Open(trinketsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            prize = await reader.RefreshCommittedAsync(BoardCommit(rewardOnly), rewardOnly.FileHashes)
                ?? throw new InvalidOperationException("New rewards should not need a full refresh.");
            Assert(prize.QuestBoard!.Quests[0].Rewards.Any(item => item.Id == "new_prize" &&
                item.Rarity == "rare" && item.LocalizedName.English == "New prize"),
                "A first-time reward must use its checked rarity and translated name.");
        }
        questSave["base_root"]!["quests"]!.AsObject().Remove("2");
        File.WriteAllText(artSave, questSave.ToJsonString());
        await f.Codec.EncodeAsync(artSave, questPath, null);
        File.WriteAllText(artSave, """{"base_root":{"dungeon":{"crypts":{"xp":14}}}}""");
        await f.Codec.EncodeAsync(artSave, progressionPath, null);
        var pair = new ProfileCatalogCommit(f.ProfileRoot, [BoardCommit(prize).Files.Single(),
            new SaveFileCommitResult("persist.progression.json", progressionPath, prize.FileHashes["persist.progression.json"]!,
                ComputeSha256(progressionPath))]);
        using (File.Open(levelsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        using (File.Open(carnival, FileMode.Open, FileAccess.Read, FileShare.None))
        using (File.Open(stringsPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var advanced = await reader.RefreshCommittedAsync(pair, prize.FileHashes);
            Assert(advanced?.QuestBoard is { } changed && !changed.Regions.Any(region => region.Id == "carnival") &&
                changed.Regions.Single(region => region.Id == "crypts") is { X: 940, ProgressionLevel: 1, ProgressionFraction: 0.4 } &&
                changed.Quests[0].Rewards.Any(reward => reward.LocalizedName.English == "New prize"),
                "Deleting the final regional quest and advancing XP must use cached region rules and retain new reward names.");
        }
        var layoutAfter = await reader.ReadAsync(refreshContent: true);
        Assert(layoutAfter.QuestBoard!.Regions.Single(region => region.Id == "crypts").X == 980 &&
               layoutAfter.ContentFingerprint != layoutBefore.ContentFingerprint,
            "Layout-only edits must still use definition refresh and replace the displayed coordinates.");

        await VerifyQuestBoardArtworkPublicationAsync(f, layoutAfter);
    }

    private static async Task<ProfileCatalogSnapshot> VerifyProgressionRefreshAsync(ContractFixture f,
        ProfileCatalogSnapshotReader reader, string progressionPath, string levelsPath, string pickerPath, string stringsPath)
    {
        // Start without saved XP. The first visible progress bar needs a new definition
        // even though the picker and every requested image are already available.
        var saved = File.ReadAllBytes(progressionPath);
        File.Delete(progressionPath);
        var empty = await reader.ReadAsync(refreshContent: true);
        var input = Path.Combine(f.RunRoot, "first-progress.json");
        File.WriteAllText(input, """{"base_root":{"dungeon":{"crypts":{"xp":8}}}}""");
        await f.Codec.EncodeAsync(input, progressionPath, null);
        ProfileCatalogSnapshot first;
        using (var pending = await reader.BeginReadAsync(default))
        {
            await pending.InspectAsync(new CatalogBuild(), false, default);
            await pending.BuildAsync(default);
            using (File.Open(levelsPath, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert(CaptureSaveFailure(() => pending.Validate(default)) is IOException &&
                    ReferenceEquals(reader.CurrentSnapshot, empty),
                    "First-time progression thresholds must be verified before publishing the board.");
            pending.Validate(default);
            first = pending.Commit(default);
        }
        Assert(first.QuestBoard!.Regions.Single(r => r.Id == "crypts").ProgressionFraction == 0.8 &&
               ReferenceEquals(first.QuestBoardCatalog, empty.QuestBoardCatalog),
            "New thresholds must not rebuild the unchanged quest picker.");

        File.WriteAllBytes(progressionPath, saved);
        await VerifyInventoryDuringProgressionAsync(f, reader, stringsPath);
        using var next = await reader.BeginReadAsync(default);
        await next.InspectAsync(new CatalogBuild(), true, default);
        await next.BuildAsync(default);
        using (File.Open(pickerPath, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert(CaptureSaveFailure(() => next.Validate(default)) is IOException &&
                   ReferenceEquals(reader.CurrentSnapshot, first),
                "A refreshed board still needs its final independent artwork check.");
        using (File.Open(levelsPath, FileMode.Open, FileAccess.Read, FileShare.None))
            next.Validate(default);
        var result = next.Commit(default);
        Assert(result.QuestBoard!.Regions.Single(r => r.Id == "crypts").ProgressionFraction == 0.7 &&
               ReferenceEquals(result.QuestBoardCatalog, first.QuestBoardCatalog) &&
               ReferenceEquals(result.QuestBoard.ImagePaths, first.QuestBoard.ImagePaths) &&
               ReferenceEquals(result.QuantityItems, first.QuantityItems),
            "A cached XP change must reuse definitions and images without rescanning unrelated resources.");
        Console.WriteLine("PASS: Progression-only refresh reuses the picker and guards new thresholds and published artwork.");
        return result;
    }

    private static async Task VerifyInventoryDuringProgressionAsync(ContractFixture f,
        ProfileCatalogSnapshotReader reader, string stringsPath)
    {
        var original = File.ReadAllBytes(f.EstatePath);
        var prior = reader.CurrentSnapshot;
        try
        {
            var input = Path.Combine(f.RunRoot, "progress-estate.json");
            await f.Codec.DecodeAsync(f.EstatePath, input);
            var estate = JsonSupport.ReadObject(input);
            var root = estate["base_root"]!;
            root["wallet"]!["0"]!["amount"] = 1275;
            foreach (var newItem in new[] { false, true })
            {
                if (newItem)
                    root["estate_items"]!["items"]!["99"] = new JsonObject
                        { ["type"] = "estate", ["id"] = "progress_probe", ["amount"] = 1 };
                File.WriteAllText(input, estate.ToJsonString());
                await f.Codec.EncodeAsync(input, f.EstatePath, null);
                using var pending = await reader.BeginReadAsync(default);
                await pending.InspectAsync(new CatalogBuild(), false, default);
                var items = await pending.BuildAsync(default);
                Assert(items.Items.Single(item => item.DisplayId == "gold").CurrentAmount == 1275 &&
                       (!newItem || items.Items.Any(item => item.IsSaveOnly && item.LocalizedName.English == "Progress probe")),
                    "The mixed read must see the saved amount and localize the new identity when present.");
                using (File.Open(stringsPath, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    if (newItem)
                        Assert(CaptureSaveFailure(() => pending.Validate(default)) is IOException,
                            "A newly translated inventory item must trigger resource verification even when the quest picker is reused.");
                    else
                        pending.Validate(default);
                }
                Assert(ReferenceEquals(prior, reader.CurrentSnapshot), "A tentative mixed read must not publish its caches.");
            }
        }
        finally { File.WriteAllBytes(f.EstatePath, original); }
    }

    private static async Task VerifyQuestBoardArtworkPublicationAsync(ContractFixture f, ProfileCatalogSnapshot initial)
    {
        // Different manifest keys can point at different providers even on Windows.
        const string upper = "panels/icons_equip/gem/inv_gem+Amber.png";
        const string lower = "panels/icons_equip/gem/inv_gem+amber.png";
        var upperPath = Path.Combine(f.GameRoot, upper);
        var lowerPath = Path.Combine(f.ActiveWorkshopRoot, lower);
        WriteBoardTestImage(upperPath, 32, 32, 64);
        WriteBoardTestImage(lowerPath, 48, 48, 96);
        var assets = new QuestBoardPreviewAssets();
        assets.SetResolvedImages(new Dictionary<string, string> { [upper] = upperPath });
        var existing = assets.Image(upper);
        assets.SetResolvedImages(new Dictionary<string, string> { [upper] = upperPath, [lower] = lowerPath });
        Assert(existing is BitmapSource { PixelWidth: 32 } && ReferenceEquals(existing, assets.Image(upper)) &&
               assets.Image(lower) is BitmapSource { PixelWidth: 48 },
            "A case-distinct reward must load its own provider without evicting the original image.");

        var framePath = Path.Combine(f.ActiveWorkshopRoot, BoardArtRoot + "quest_select_length_generated_1.png");
        WriteBoardTestImage(framePath, 40, 40, 64, opaqueSide: 1);
        // Use a completely transparent type layer to observe the frame's alpha hit test alone.
        var typePath = Path.Combine(f.ActiveWorkshopRoot, BoardArtRoot + "quest_select_explore_3.png");
        var bitmap = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = File.Create(typePath)) encoder.Save(stream);
        var locations = new SaveEditorLocations(f.RunRoot, Path.Combine(f.RunRoot, "art-ui-work"), Path.Combine(f.RunRoot, "art-ui-backups"));
        var prize = initial.QuestBoard!.Quests[0].Rewards.Single(item => item.Id == "new_prize").IconPath;
        var prizeFile = Path.Combine(f.GameRoot, prize);
        WriteBoardTestImage(prizeFile, 30, 30, 37);
        Func<bool> running = () => false;
        var window = new MainWindow(Path.Combine(f.RunRoot, "art-refresh-settings.json"), saveLocations: locations, gameRunningProbe: () => running())
        { Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object? Get(string name) => typeof(MainWindow).GetField(name, flags)!.GetValue(window);
        object? Call(string name, params object?[] args)
        {
            var method = typeof(MainWindow).GetMethod(name, flags)!;
            return method.Invoke(window, method.GetParameters().Select((p, i) => i < args.Length ? args[i] : p.DefaultValue).ToArray());
        }
        try
        {
            window.Show();
            ((TabItem)window.FindName("BattleTab")).IsSelected = true;
            await (Task)Call("StartProfileSyncAsync", initial.Content, f.Codec, f.GameRoot, f.WorkshopRoot, f.LocalModDirectory, locations)!;
            ((DispatcherTimer)Get("_gameProcessPoll")!).Stop();
            var board = (QuestBoardPreview)window.FindName("QuestBoardPanel");
            QuestBoardTaskButton Selected() => ((Canvas)board.FindName("MapCanvas")).Children.OfType<Canvas>()
                .SelectMany(region => region.Children.OfType<QuestBoardTaskButton>()).Single(button => Equals(button.Tag, board.SelectedKey));
            var before = Selected();
            Assert(before.Width == 40 && !before.ContainsArtwork(new Point(8, 20)) && before.ContainsArtwork(new Point(32, 20)),
                "Initial task geometry must use the original image size and right-side opaque pixels.");
            var oldBackground = ((Image)board.FindName("MapBackdrop")).Source;
            var tabs = (TabControl)window.FindName("CatalogTabs");
            for (var i = 0; i < 3; i++)
            {
                tabs.SelectedIndex = 0;
                window.UpdateLayout();
                ((TabItem)window.FindName("BattleTab")).IsSelected = true;
                window.UpdateLayout();
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                Call("UpdateEnabledState");
                Assert(ReferenceEquals(before, Selected()) &&
                       ReferenceEquals(oldBackground, ((Image)board.FindName("MapBackdrop")).Source),
                    "Re-entering the board and updating enabled state must reuse its task visuals and decoded artwork.");
            }
            // A save-only board publication may rebuild task controls, but unchanged
            // image providers must retain their decoded pixels and alpha masks.
            board.SynchronizeProfile(initial.QuestBoard! with { }, initial.QuestBoardCatalog, contentChanged: false);
            Assert(ReferenceEquals(oldBackground, ((Image)board.FindName("MapBackdrop")).Source),
                "A save-only board publication must not evict unchanged artwork.");
            var extraImages = new Dictionary<string, string>(initial.QuestBoard.ImagePaths)
            {
                ["panels/icons_equip/gem/inv_gem+art_fixture.png"] =
                    Path.Combine(f.GameRoot, "panels/icons_equip/gem/inv_gem+art_fixture.png")
            };
            board.SynchronizeProfile(initial.QuestBoard with { ImagePaths = extraImages }, initial.QuestBoardCatalog, contentChanged: false);
            Assert(ReferenceEquals(oldBackground, ((Image)board.FindName("MapBackdrop")).Source),
                "Adding a reward provider must keep the decoded background.");
            board.SynchronizeProfile(initial.QuestBoard, initial.QuestBoardCatalog, contentChanged: false);
            Assert(ReferenceEquals(oldBackground, ((Image)board.FindName("MapBackdrop")).Source),
                "Dropping a reward provider must keep the decoded background.");
            before = Selected();
            WriteBoardTestImage(framePath, 80, 80, 96, opaqueSide: -1);
            WriteBoardTestImage(Path.Combine(f.ActiveWorkshopRoot, BoardArtRoot + "quest_select.background.png"), 1920, 1080, 96);
            Call("RequestProfileSync", false, true);
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while ((bool)Get("_syncInProgress")! || (bool)Get("_syncRequested")!)
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("Quest artwork sync did not settle.");
                await Task.Delay(15);
            }
            window.UpdateLayout();
            Assert((bool)Get("_syncReady")! && Get("_lastSyncError") is null, "Artwork refresh must finish through the shared UI workflow.");
            var after = Selected();
            Assert(!ReferenceEquals(before, after) && after.Width == 80 && after.Height == 80 &&
                   after.ContainsArtwork(new Point(8, 20)) && !after.ContainsArtwork(new Point(72, 20)),
                "Shared publication must rebuild image bounds and discard stale alpha masks without reopening the tab.");
            Assert(!ReferenceEquals(oldBackground, ((Image)board.FindName("MapBackdrop")).Source),
                "The visible background must reload after a same-path replacement.");
            var viewport = (Border)board.FindName("MapViewport");
            DependencyObject? Hit(Point local)
            {
                var point = after.TranslatePoint(local, viewport);
                Assert(new Rect(viewport.RenderSize).Contains(point), "The hit-test fixture must be visible in the viewport.");
                var hit = viewport.InputHitTest(point) as DependencyObject;
                while (hit is not null && hit is not Button) hit = VisualTreeHelper.GetParent(hit);
                return hit;
            }
            Assert(ReferenceEquals(Hit(new Point(8, 20)), after) && !ReferenceEquals(Hit(new Point(72, 20)), after),
                "Actual WPF point routing must follow refreshed opaque pixels, not the old image or its bounding rectangle.");

            var beforeCheck = Get("_catalogSyncTask");
            Task? atConfirmation = null;
            var dialogs = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
            dialogs.Tick += (_, _) =>
            {
                foreach (var dialog in window.OwnedWindows.OfType<ThemedDialog>().ToArray())
                {
                    if ((bool)typeof(ThemedDialog).GetField("_isConfirmation", flags)!.GetValue(dialog)!)
                        atConfirmation = (Task?)Get("_catalogSyncTask");
                    dialog.DialogResult = false;
                }
            };
            var source = initial.QuestBoard!.SourceSha256;
            dialogs.Start();
            try
            {
                await (Task)Call("QuestBoardPanel_SaveEditRequested",
                    new QuestBoardEditRequest(QuestBoardEditKind.Delete, source, "0"))!;
            }
            finally { dialogs.Stop(); }
            Assert(atConfirmation is not null && !ReferenceEquals(beforeCheck, atConfirmation) &&
                ReferenceEquals(atConfirmation, Get("_catalogSyncTask")) && (bool)Get("_syncReady")! &&
                source.Equals(ComputeSha256(Path.Combine(f.ProfileRoot, "persist.quest.json")), StringComparison.OrdinalIgnoreCase),
                "Declining a deletion must preserve the preflight, skip the post-write read and leave the board untouched.");

            // Start the game as soon as the reader accepts the deletion, before the panel sees it.
            var reader = (ProfileCatalogSnapshotReader)Get("_catalogSnapshotReader")!;
            var shown = reader.CurrentSnapshot!;
            var images = (QuestBoardPreviewAssets)typeof(QuestBoardPreview).GetField("_assets", flags)!.GetValue(board)!;
            Assert(images.Image(prize) is BitmapSource { PixelWidth: 30 }, "Expected the original reward icon.");
            var file = Path.Combine(f.ProfileRoot, "persist.quest.json");
            var original = File.ReadAllBytes(file);
            var input = Path.Combine(f.RunRoot, "interrupted-board.json");
            await f.Codec.DecodeAsync(file, input);
            var deleted = JsonSupport.ReadObject(input);
            deleted["base_root"]!["quests"]!.AsObject().Remove("0");
            File.WriteAllText(input, deleted.ToJsonString());
            await f.Codec.EncodeAsync(input, file, null);
            var commit = new ProfileCatalogCommit(f.ProfileRoot,
                [new SaveFileCommitResult("persist.quest.json", file, source, ComputeSha256(file))]);
            running = () => !ReferenceEquals(reader.CurrentSnapshot, shown);
            Assert(!await (Task<bool>)Call("TryRefreshCommitAsync", commit)! && (bool)Get("_gameRunning")! &&
                !reader.CurrentSnapshot!.QuestBoard!.ImagePaths.ContainsKey(prize) &&
                images.Image(prize) is BitmapSource { PixelWidth: 30 },
                "Only the reader should have dropped the reward when the game interrupts publication.");

            File.WriteAllBytes(file, original);
            WriteBoardTestImage(prizeFile, 46, 46, 99);
            running = () => false;
            Call("CheckGameProcess");
            await (Task)Get("_catalogSyncTask")!;
            Assert((bool)Get("_syncReady")! && reader.CurrentSnapshot!.CatalogRevision == shown.CatalogRevision &&
                reader.CurrentSnapshot.QuestBoardArtworkFingerprint != shown.QuestBoardArtworkFingerprint &&
                images.Image(prize) is BitmapSource { PixelWidth: 46 },
                "A panel that missed a deletion must reload restored reward pixels without rebuilding other catalogs.");
            Console.WriteLine("PASS: Game exit refreshes a restored reward icon after an interrupted board publication.");
        }
        finally { Call("StopProfileSync"); window.Close(); }
    }
}
