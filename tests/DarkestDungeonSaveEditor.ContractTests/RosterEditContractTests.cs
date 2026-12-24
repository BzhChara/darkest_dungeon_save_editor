using System.Reflection;
using System.Windows.Controls;
using System.Windows.Threading;
using DarkestDungeonSaveEditor.App;

internal static partial class ContractSuite
{
    public static async Task RunRosterEditsAsync(string repository)
    {
        var root = Path.Combine(repository, "artifacts", "roster-edits-" + Guid.NewGuid().ToString("N"));
        Console.WriteLine($"Artifacts: {root}");
        await VerifyRosterEditsAsync(root);
        await RunWpfContractsAsync(() => VerifyRosterEditUiAsync(Path.Combine(root, "ui")));
    }

    private static async Task VerifyRosterEditsAsync(string root)
    {
        var f = await BuildTownEventFixtureAsync(root);
        var codec = DsonSaveCodec.CreateNative();
        var game = f.Content.Sources[0].Directory;
        AddRosterEquipmentStats(game);
        var profile = f.Content.Profile;
        var live = Path.Combine(profile.ProfileDirectory, "persist.roster.json");
        var rules = WriteMultiMash(game, "shared/roster.rules.json",
            """{"quirks_max_locked_positive":1,"quirks_max_locked_negative":1,"quirks_max_negative":3}""");
        WriteMultiMash(game, "shared/buffs/roster.buffs.json", """
            {"buffs":[
              {"id":"set_damage","stat_type":"combat_stat_add","stat_sub_type":"damage_high","amount":4,"rule_type":"always"},
              {"id":"on_curse","stat_type":"combat_stat_add","stat_sub_type":"speed_rating","amount":4,"rule_type":"is_vampire"},
              {"id":"on_stage","stat_type":"combat_stat_add","stat_sub_type":"speed_rating","amount":7,
               "rule_type":"has_quirk","rule_data":{"string":"curse"}},
              {"id":"on_conflict","stat_type":"combat_stat_multiply","stat_sub_type":"max_hp","amount":-1,
               "rule_type":"has_quirk","rule_data":{"string":"conflict"}},
              {"id":"always_half","stat_type":"combat_stat_multiply","stat_sub_type":"max_hp","amount":-0.5,
               "rule_type":"always","is_false_rule":false},
              {"id":"light_half","stat_type":"combat_stat_multiply","stat_sub_type":"max_hp","amount":-0.5,
               "rule_type":"lightabove","is_false_rule":false,"rule_data":{"float":35}},
              {"id":"light_loss","stat_type":"combat_stat_add","stat_sub_type":"max_hp","amount":-30,
               "rule_type":"lightabove","is_false_rule":false,"rule_data":{"float":35}}]}
            """);
        WriteMultiMash(game, "trinkets/roster.entries.trinkets.json", """
            {"entries":[{"id":"charm","set_id":"kit","buffs":["on_curse","on_stage","on_conflict"]},
                        {"id":"ring","set_id":"kit","buffs":[]}]}
            """);
        WriteMultiMash(game, "trinkets/roster.sets.trinkets.json", """
            {"sets":[{"id":"kit","buffs":["set_damage"]}]}
            """);
        WriteMultiMash(game, "shared/quirk/roster.quirk_library.json", """
            {"quirks":[
              {"id":"ill","is_positive":false,"is_disease":true,"buffs":[]},
              {"id":"curse","is_positive":false,"is_disease":true,"slot_size":3,"tags":["vampire"],
               "evolution_duration_min":61,"evolution_duration_max":61,"evolution_causes_death":true,"buffs":[]},
              {"id":"extra","is_positive":true,"buffs":[]},
              {"id":"half","is_positive":true,"buffs":["always_half"]},
              {"id":"sun","is_positive":true,"buffs":["light_half"]},
              {"id":"sun_flat","is_positive":true,"buffs":["light_loss"]},
              {"id":"limited","is_positive":true,"roster_limit":1,"buffs":[]},
              {"id":"full","is_positive":true,"roster_limit":1,"buffs":[]},
              {"id":"free","is_positive":true,"slot_size":0,"buffs":[]},
              {"id":"conflict","is_positive":true,"buffs":[],"incompatible_quirks":["event_positive"]}]}
            """);
        var seed = f.Saves["persist.roster.json"];
        static JsonObject Hero(JsonObject doc) => JsonSupport.RequireObject(doc, "base_root","heroes","1",
            "hero_file_data","raw_data","base_root");
        var initial = Hero(seed);
        var heroes = JsonSupport.RequireObject(seed, "base_root", "heroes");
        JsonSupport.RequireObject(heroes,"2","hero_file_data","raw_data","base_root","quirks")["limited"] =
            new JsonObject { ["is_locked"] = false };
        heroes["3"] = heroes["1"]!.DeepClone();
        var unknown = JsonSupport.RequireObject(heroes,"3","hero_file_data","raw_data","base_root");
        unknown["armour_rank"] = 99;
        unknown["quirks"]!["full"] = new JsonObject { ["is_locked"] = false };
        heroes["4"] = heroes["1"]!.DeepClone();
        var equipped = JsonSupport.RequireObject(heroes,"4","hero_file_data","raw_data","base_root");
        equipped["quirks"] = JsonNode.Parse("""{"ill":{"is_locked":false}}""");
        equipped["trinkets"] = JsonNode.Parse("""{"items":{"0":{"id":"charm"},"1":{"id":"ring"}}}""");
        equipped["actor"]!["buff_group"]!["1"] = JsonNode.Parse("""
            {"stat_type":2,"stat_sub_type":"damage_low","source":1,"duration":2,"duration_type":"after_turn",
             "rule":31,"ruledata_string":"extra","amount":13.0}
            """);
        equipped["actor"]!["buff_group_next_guid"] = 2;
        initial["quirks"]!["singleton"]!["mission_count"] = 7;
        initial["quirks"]!["singleton"]!["evolution_duration_remaining"] = 3;
        var native = JsonNode.Parse("""
            {"stat_type":11,"stat_sub_type":"bleed","id":"townFlagellationBleedDebuff","source":10,
             "duration":-1,"duration_type":"after_turn","rule":0,"amount":-0.25}
            """)!;
        initial["actor"]!["buff_group"]!["1"] = native.DeepClone();
        var temporary = JsonNode.Parse("""
            {"2":{"stat_type":2,"stat_sub_type":"speed_rating","source":1,"duration":2,"duration_type":"after_turn","rule":0,"amount":100.0},
             "3":{"stat_type":3,"stat_sub_type":"damage_low","source":1,"duration":2,"duration_type":"after_turn","rule":0,"amount":0.5},
             "4":{"stat_type":3,"stat_sub_type":"damage_high","source":1,"duration":2,"duration_type":"after_turn","rule":0,"amount":0.5},
             "5":{"stat_type":2,"stat_sub_type":"max_hp","source":1,"duration":2,"duration_type":"after_turn","rule":0,"amount":-20.0}}
            """)!.AsObject();
        foreach (var (id, buff) in temporary) initial["actor"]!["buff_group"]![id] = buff!.DeepClone();
        initial["actor"]!["buff_group_next_guid"] = 6;
        await codec.EncodeAsync(WriteMultiMash(root, "roster-input.json", seed.ToJsonString()), live, null);
        var build = new CatalogBuild();
        var catalog = build.LoadHeroes(f.Content);
        var trinkets = build.LoadTrinkets(f.Content).Trinkets;
        var guard = ProfileCatalogContentFingerprint.Capture(f.Content.Sources);
        var files = ProfileFilesHash(profile.ProfileDirectory);
        var unchanged = File.ReadAllBytes(live);
        var service = f.Service;
        async Task<JsonObject> ReadAsync()
        {
            var path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".json");
            await codec.DecodeAsync(live, path);
            return JsonSupport.ReadObject(path);
        }

        async Task<PreparedRosterEdit> Preview(RosterEdit edit)
        {
            var doc = await ReadAsync();
            var state = new ProfileCatalogState(f.Content, "", ProfileCatalogSnapshotReader.CaptureHashes(profile), DateTime.UtcNow)
            {
                Roster = RosterEntry.Read(doc["base_root"]!.AsObject()), ContentFingerprint = guard
            };
            var roster = HeroRoster.Load(build, state, catalog, trinkets);
            var before = File.ReadAllBytes(live);
            var result = await service.PrepareRosterEditAsync(state, roster, edit);
            Assert(before.SequenceEqual(File.ReadAllBytes(live)), "Preview modified the live roster.");
            return result;
        }

        async Task Apply(RosterEdit edit)
        {
            var prepared = await Preview(edit);
            var before = File.ReadAllBytes(live);
            var result = await service.CommitAsync(prepared);
            var saved = RosterEntry.Read((await ReadAsync())["base_root"]!.AsObject()).Single(h => h.Id == edit.HeroId);
            Assert(saved.Quirks.SequenceEqual(prepared.Preview.After.Quirks.Select(q => (q.Id, q.Locked, q.EvolutionRemaining))) &&
                saved.Personal.SequenceEqual(prepared.Preview.After.Personal), "Preview order differs from the saved sheet.");
            Assert(File.ReadAllBytes(live).SequenceEqual(File.ReadAllBytes(prepared.File.EncodedPath)) &&
                Directory.EnumerateFiles(result.BackupDirectory, "persist.roster.json", SearchOption.AllDirectories)
                    .Any(p => before.SequenceEqual(File.ReadAllBytes(p))), "Commit must use the verified proposal and back up the displaced roster.");
        }

        async Task Reject(Func<Task> work, string label, string? message = null, params object[] args)
        {
            var before = File.ReadAllBytes(live);
            Exception? failure = null;
            try { await work(); }
            catch (Exception e) when (e is InvalidOperationException or InvalidDataException) { failure = e; }
            Assert(failure != null && (message == null || failure.Message == EditorText.Format(message, args)) &&
                before.SequenceEqual(File.ReadAllBytes(live)), $"Expected refusal or rollback: {label}. {failure?.Message}");
        }

        var add = new RosterEdit("1", RosterAction.Add, Additions: ["event_positive","extra"]);
        var prepared = await Preview(add);
        Assert(unchanged.SequenceEqual(File.ReadAllBytes(live)) && !Directory.Exists(Path.Combine(root, "backups")),
            "A cancelled preview left a backup or changed the save.");
        await Preview(new("1", RosterAction.Add, Additions: ["sun"]));
        await Reject(() => Preview(new("1", RosterAction.Add, Additions: ["half","sun"])), "zero max HP in bright light");
        await Reject(() => Preview(new("3", RosterAction.Personal, Changes: new Dictionary<string,float>
            { ["max_hp"] = -1000 })), "negative HP with missing armour");
        await Preview(new("3", RosterAction.Personal, Changes: new Dictionary<string,float> { ["speed_rating"] = 1 }));
        await Preview(new("1", RosterAction.Add, Additions: ["limited"]));
        await Reject(() => Preview(new("1", RosterAction.Add, Additions: ["full"])), "living holder fills roster limit",
            "Roster_RosterLimit", "full", 1);
        await Reject(() => Preview(new("1", RosterAction.Replace, "singleton", ["full"])), "replacement at roster limit",
            "Roster_RosterLimit", "full", 1);
        var five = new RosterEdit("1", RosterAction.Add, Additions: ["free", "event_positive", "extra", "limited", "sun"]);
        await Preview(five);
        await Reject(() => Preview(five with { Additions = [.. five.Additions!, "sun_flat"] }),
            "six positive records exceed the limit even with a zero-slot quirk");
        await Reject(() => Preview(new("2", RosterAction.Add, Additions: ["extra"])), "dead hero");
        File.AppendAllText(rules," ");
        await Reject(() => service.CommitAsync(prepared), "definition changed");
        File.WriteAllText(rules, File.ReadAllText(rules).TrimEnd());
        service.AfterTargetReplace = _ => throw new InvalidOperationException("Injected failure");
        await Reject(() => service.CommitAsync(prepared), "post-write failure");
        service.AfterTargetReplace = null;
        var stale = await Preview(add);
        await Apply(add);
        await Reject(() => service.CommitAsync(stale), "stale selection");
        await Reject(() => Preview(new("1", RosterAction.Add, Additions: ["conflict"])), "conflict");
        await Reject(() => Preview(new("1", RosterAction.Add, Additions: ["extra"])), "duplicate");
        var savedOrder = Hero(await ReadAsync())["quirks"]!.AsObject().Select(q => q.Key).ToArray();
        var lockExtra = new RosterEdit("1", RosterAction.Lock, "extra");
        Assert((await Preview(lockExtra)).Preview.After.Quirks.First() is { Id: "extra", Locked: true },
            "Preview should move the locked quirk to the front immediately.");
        await Apply(lockExtra);
        Assert(Hero(await ReadAsync())["quirks"]!.AsObject().Select(q => q.Key).SequenceEqual(savedOrder),
            "Changing a lock must not reorder the underlying save fields.");
        await Reject(() => Preview(new("1", RosterAction.Lock, "event_positive")), "positive lock cap");
        await Apply(new("1", RosterAction.Lock, "singleton"));
        await Reject(() => Preview(new("1", RosterAction.Lock, "vampire")), "negative lock cap");
        var locked = Hero(await ReadAsync())["quirks"]!["singleton"]!;
        Assert(locked["mission_count"]!.GetValue<int>() == 7 && locked["is_locked"]!.GetValue<bool>() &&
            locked["evolution_duration_remaining"]!.GetValue<int>() == 3, "Reinforcement must only change is_locked.");
        await Apply(new("1", RosterAction.Unlock, "singleton"));
        await Apply(new("1", RosterAction.Replace, "event_positive", ["conflict"]));
        await Apply(new("1", RosterAction.Add, Additions: ["ill"]));
        await Reject(() => Preview(new("1", RosterAction.Lock, "ill")), "cannot lock disease");
        await Reject(() => Preview(new("1", RosterAction.Add, Additions: ["curse"])), "insufficient slots");
        var curseEdit = new RosterEdit("1", RosterAction.Replace, "ill", ["curse"]);
        var equippedCurse = (await Preview(curseEdit with { HeroId = "4" })).Preview;
        Assert(equippedCurse.Before.Stats.Values["speed_rating"] == 5 &&
               equippedCurse.After.Stats.Values["speed_rating"] == 5 + 4 + 7,
            "Re-evaluate the saved trinket conditions after replacing a disease.");
        await Reject(() => Preview(new("4", RosterAction.Add, Additions: ["conflict"])),
            "a quirk without HP buffs activates a trinket HP penalty", "Roster_InvalidHp");
        var curse = await Preview(curseEdit);
        Assert(curse.Preview.Warnings.Count == 2 && curse.Preview.Warnings.Contains(EditorText.Get("Roster_ExpiryDeath")),
            "An expiring curse should show only its countdown and death warning.");
        var disease = curse.Preview.After.Quirks.Single(q => q.Id == "curse");
        var countdown = EditorText.QuirkCountdown(61, HeroQuirkEvolutionDurationType.Turns);
        Assert(curse.Preview.Warnings.Any(w => w.Contains(countdown)) &&
            RosterPresentation.QuirkTooltip(disease).Contains(EditorText.Format("Roster_EvolutionRemaining", countdown)),
            "The disease tooltip and preview must agree on the actual countdown.");
        await Apply(curseEdit);
        Assert(Hero(await ReadAsync())["quirks"]!["curse"]!["evolution_duration_remaining"]!.GetValue<int>() == 61,
            "Curse countdown was not initialized.");
        var removeCurse = new RosterEdit("1", RosterAction.Remove, "curse");
        Assert((await Preview(removeCurse)).Preview.Warnings.Count == 0,
            "Removing the curse should not add a generic warning.");
        await Apply(removeCurse);
        await Apply(new("1", RosterAction.Remove, "extra"));
        var unique = await Preview(new("1", RosterAction.Replace, "singleton", ["event_unique"]));
        Assert(unique.TownHash != null && unique.Preview.Warnings.Count > 0, "Singleton warning missing.");
        var townPath = Path.Combine(profile.ProfileDirectory, "persist.town.json");
        var town = File.ReadAllBytes(townPath);
        File.AppendAllText(townPath, " ");
        await Reject(() => service.CommitAsync(unique), "recruit pool changed");
        File.WriteAllBytes(townPath, town);

        static RosterEdit Stats(Dictionary<string, float> amounts) => new("1", RosterAction.Personal, Changes: amounts);
        await Apply(new("1", RosterAction.Add, Additions: ["sun_flat"]));
        await Preview(Stats(new() { ["max_hp"] = -9 }));
        await Reject(() => Preview(Stats(new() { ["max_hp"] = -10 })), "dangerous personal HP with conditional loss");
        await Apply(new("1", RosterAction.Remove, "sun_flat"));
        var all = PersonalStat.All.ToDictionary(stat => stat.Key, stat => stat.Scale == 100 ? 0.075f : 2f);
        await Reject(() => Preview(Stats(new() { ["max_hp"] = float.NaN })), "nonfinite");
        await Reject(() => Preview(Stats(new() { ["max_hp"] = -1000 })), "negative max HP");
        await Reject(() => Preview(Stats(new() { ["damage_low"] = 10 })), "reversed damage range");
        // Both normal (17–17) and combat (25–25) displays hide this inversion.
        await Reject(() => Preview(Stats(new() { ["damage_low"] = 8.2f, ["damage_high"] = .1f })),
            "reversed before rounding", "Roster_InvalidDamage");
        var withSet = (await Preview(Stats(new() { ["damage_low"] = 8 }) with { HeroId = "4" })).Preview.After.Stats;
        Assert(withSet.Values["damage_high"] == 20 && withSet.WithoutTrinkets["damage_high"] == 16,
            "Keep equipped set bonuses on the visible sheet only.");
        await Reject(() => Preview(Stats(new() { ["damage_low"] = 9 }) with { HeroId = "4" }),
            "damage range reversed only after taking off a set", "Roster_InvalidDamage");
        await Reject(() => Preview(new("4", RosterAction.Add, Additions: ["extra"])),
            "a new quirk activates a combat-only effect that reverses the damage bounds", "Roster_InvalidDamage");
        await Reject(() => Preview(Stats(new() { ["max_hp"] = -20 })), "zero HP during combat");
        var safe = await Preview(Stats(new() { ["damage_low"] = 8, ["max_hp"] = -19 }));
        Assert(safe.Preview.After.Stats.Values["damage_low"] == 16 && safe.Preview.After.Stats.Values["max_hp"] == 21,
            "Validate combat effects without displaying them in the proposed sheet.");
        await Reject(() => Preview(Stats(new() { ["speed_rating"] = 0 })), "empty changes");
        foreach (var stat in PersonalStat.All)
            foreach (var x in new[] { -0.125f, 0.07f, 12f, float.Epsilon, float.MaxValue })
                Assert(PersonalStatsDialog.TryAmount(RosterPresentation.Input(stat, x), stat, out var y) && x == y,
                    "Display units must round-trip to the original modifier.");
        await Apply(Stats(all));
        var edit = await Preview(Stats(new() { ["speed_rating"] = -3 }));
        Assert(edit.Preview.Before.Personal.Count == 16 && edit.Preview.After.Personal["speed_rating"] == -3 &&
            edit.Preview.Before.Stats.Values["speed_rating"] == 7 && edit.Preview.After.Stats.Values["speed_rating"] == 2,
            "Personal corrections must remain independent of temporary combat bonuses in both preview values.");
        await service.CommitAsync(edit);
        var actor = Hero(await ReadAsync())["actor"]!;
        Assert(actor["buff_group"]!.AsObject().Count == 21 && actor["buff_group_next_guid"]!.GetValue<int>() == 22,
            "A repeated edit must preserve the record number.");
        await Apply(Stats(all.Keys.ToDictionary(k => k, _ => 0f)));
        var final = await ReadAsync();
        var remaining = Hero(final)["actor"]!["buff_group"]!.AsObject();
        Assert(remaining.Count == 5 && JsonNode.DeepEquals(remaining["1"],native) &&
            temporary.All(pair => JsonNode.DeepEquals(remaining[pair.Key],pair.Value)) &&
            JsonNode.DeepEquals(final["base_root"]!["heroes"]!["2"],seed["base_root"]!["heroes"]!["2"]) &&
            JsonNode.DeepEquals(Hero(final)["actor"]!["current_hp"],initial["actor"]!["current_hp"]),
            "Reset changed a native buff, another hero or current HP.");
        var after = ProfileFilesHash(profile.ProfileDirectory);
        Assert(files.Keys.Where(k => files[k] != after[k]).SequenceEqual(["persist.roster.json"]), "Unexpected write target.");
        Console.WriteLine("PASS: independent roster edits, locks, evolving diseases, personal modifiers, backup and rollback.");
    }

    private static void AddRosterEquipmentStats(string game)
    {
        var path = Path.Combine(game, "heroes/progression/progression.info.darkest");
        var body = File.ReadAllText(path)
            .Replace(".name blade0", ".name blade0 .dmg 8 16 .atk 0% .crit 4% .spd 5")
            .Replace(".name blade1", ".name blade1 .dmg 8 16 .atk 0% .crit 4% .spd 5")
            .Replace(".hp 40", ".hp 40 .def 15% .prot 0");
        File.WriteAllText(path, body + "\nresistances: .stun 40% .poison 30% .bleed 30% .disease 30% .death_blow 67% .move 50% .debuff 40% .trap 20%\n");
    }

    private static async Task VerifyRosterEditUiAsync(string root)
    {
        var f = await BuildTownEventFixtureAsync(root);
        var game = f.Content.Sources[0].Directory;
        AddRosterEquipmentStats(game);
        var board = f.Saves["persist.quest.json"];
        board["base_root"]!["quests"]!["0"] = BoardTestQuest("old_event_quest");
        await DsonSaveCodec.CreateNative().EncodeAsync(WriteMultiMash(root, "ui-quest.json", board.ToJsonString()),
            Path.Combine(f.Content.Profile.ProfileDirectory, "persist.quest.json"), null);
        var roster = f.Saves["persist.roster.json"];
        var heroes = JsonSupport.RequireObject(roster, "base_root", "heroes");
        heroes["3"] = heroes["1"]!.DeepClone();
        var holder = JsonSupport.RequireObject(heroes, "3", "hero_file_data", "raw_data", "base_root");
        holder["roster.status"] = 1;
        holder["quirks"] = JsonNode.Parse("""{"held":{"is_locked":false},"held_disease":{"is_locked":false}}""");
        JsonSupport.RequireObject(heroes, "1", "hero_file_data", "raw_data", "base_root", "quirks")["free"] =
            new JsonObject { ["is_locked"] = false };
        JsonSupport.RequireObject(heroes, "2", "hero_file_data", "raw_data", "base_root", "quirks")["available"] =
            new JsonObject { ["is_locked"] = false };
        var actor = JsonSupport.RequireObject(roster, "base_root", "heroes", "1", "hero_file_data", "raw_data", "base_root", "actor");
        actor["buff_group"]!["1"] = JsonNode.Parse("""
            {"stat_type":2,"stat_sub_type":"crit_chance","source":1,"duration":1,"duration_type":"after_turn","rule":0,"amount":0.2}
            """);
        actor["buff_group_next_guid"] = 2;
        await DsonSaveCodec.CreateNative().EncodeAsync(WriteMultiMash(root, "ui-roster.json", roster.ToJsonString()),
            Path.Combine(f.Content.Profile.ProfileDirectory, "persist.roster.json"), null);
        WriteMultiMash(game, "shared/roster.rules.json", """{"quirks_max_positive":2}""");
        WriteMultiMash(game, "shared/quirk/ill.quirk_library.json", """
            {"quirks":[
              {"id":"roster_disease","is_positive":true,"is_disease":true,"buffs":[]},
              {"id":"second_positive_disease","is_positive":true,"is_disease":true,"buffs":[]},
              {"id":"roster_curse","is_positive":false,"is_disease":true,"slot_size":3,"buffs":[]},
              {"id":"held_disease","is_positive":false,"is_disease":true,"roster_limit":1,"buffs":[]},
              {"id":"free","is_positive":true,"slot_size":0,"buffs":[]},
              {"id":"held","is_positive":true,"roster_limit":1,"buffs":[]},
              {"id":"available","is_positive":true,"roster_limit":1,"buffs":[]}]}
            """);
        var locations = new SaveEditorLocations(root, Path.Combine(root, "ui-work"), Path.Combine(root, "ui-backups"));
        bool running = false;
        var window = new MainWindow(Path.Combine(root, "language.json"), locations, () => running)
        {
            ShowActivated = false, ShowInTaskbar = false, Left = -20000, Top = -20000,
            WindowStartupLocation = WindowStartupLocation.Manual
        };
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var view = window.RosterPanel;
        var ticker = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        var seen = new HashSet<Window>();
        int dialogs = 0;
        Exception? failure = null;
        ticker.Tick += (_, _) =>
        {
            var dialog = Application.Current.Windows.Cast<Window>().FirstOrDefault(w => w != window && w.IsVisible);
            if (dialog == null || !seen.Add(dialog)) return;
            try
            {
                ++dialogs;
                if (dialogs is 4 or 6 or 7)
                {
                    var list = view.HeroesList;
                    Assert(!list.IsEnabled, "The roster must remain disabled during confirmation.");
                    list.UpdateLayout();
                    // Sample the empty area below the two living heroes.
                    var bitmap = new RenderTargetBitmap((int)list.ActualWidth, (int)list.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                    bitmap.Render(list);
                    var pixel = new byte[4];
                    bitmap.CopyPixels(new Int32Rect(bitmap.PixelWidth / 2, bitmap.PixelHeight / 2, 1, 1), pixel, 4, 0);
                    var surface = ((SolidColorBrush)list.FindResource("SurfaceInsetBrush")).Color;
                    Assert(Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]) == surface,
                        "Disabling the roster for a preview must preserve its dark background.");
                    if (dialogs == 7) RenderContractWindow(window, window.RenderSize, Path.Combine(root, "roster-confirm.png"));
                }
                if (dialog is PersonalStatsDialog stats && dialogs is 1 or 3 or 5)
                {
                    var hp = stats.Attributes.Children.OfType<TextBox>().First();
                    var speed = stats.Attributes.Children.OfType<TextBox>().ElementAt(3);
                    if (dialogs == 3) Assert(hp.Text == "-500" && speed.Text == "7", "Invalid HP must preserve the draft.");
                    if (dialogs == 5) Assert(speed.Text == "7", "Back must preserve the draft.");
                    hp.Text = dialogs == 1 ? "-500" : "0";
                    speed.Text = dialogs == 5 ? "8" : "7";
                    if (dialogs == 3) RenderContractWindow(stats, new Size(864, 644), Path.Combine(root, "stats.png"));
                    typeof(PersonalStatsDialog).GetMethod("Accept_Click", flags)!.Invoke(stats, [stats, new RoutedEventArgs()]);
                    Assert(!stats.IsVisible, "Valid personal input was refused.");
                }
                else if (dialog is ThemedDialog invalid && dialogs == 2)
                {
                    Assert(invalid.MessageTextBlock.Text == EditorText.Get("Roster_InvalidHp"), "Missing HP validation.");
                    invalid.ConfirmButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                else if (dialog is ThemedDialog confirm && dialogs is 4 or 6)
                {
                    Assert(confirm.MessageTextBlock.Text.Contains(dialogs == 4 ? "+7" : "+8") &&
                        confirm.MessageTextBlock.Text.Contains(dialogs == 4 ? "5 → 12" : "5 → 13") &&
                        !confirm.MessageTextBlock.Text.Contains("未计入临时效果"),
                        "Preview does not match requested speed: " + confirm.MessageTextBlock.Text);
                    if (dialogs == 4) RenderContractWindow(confirm, new Size(640, 460), Path.Combine(root, "preview.png"));
                    (dialogs == 4 ? confirm.CancelButton : confirm.ConfirmButton).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                else if (dialog is ThemedDialog pending && dialogs == 7)
                {
                    Assert(pending.MessageTextBlock.Text.Contains(EditorText.Get("Roster_Lock")),
                        "Expected the lock preview.");
                    running = true;
                    typeof(MainWindow).GetMethod("CheckGameProcess", flags)!.Invoke(window, null);
                    Assert(!pending.IsVisible, "Starting the game must dismiss the roster preview.");
                }
                else throw new InvalidOperationException("Unexpected modal " + dialog.Title +
                    (dialog is ThemedDialog notice ? notice.MessageTextBlock.Text : ""));
            }
            catch (Exception ex)
            {
                failure = ex;
                if (dialog.IsVisible) dialog.Close();
            }
        };
        try
        {
            window.Show();
            window.RosterTab.IsSelected = true;
            await (Task)typeof(MainWindow).GetMethod("StartProfileSyncAsync", flags)!.Invoke(window,
                [f.Content, DsonSaveCodec.CreateNative(), game, null, Path.Combine(game, "mods"), locations])!;
            window.UpdateLayout();
            var hero = view.SelectedHero!;
            var crit = view.Attributes.Children.OfType<Panel>().SelectMany(row => row.Children.OfType<DockPanel>())
                .Select(cell => (string)cell.ToolTip).Single(text => text.StartsWith(EditorText.Get("Roster_Crit")));
            Assert(hero.Stats.ConditionalStats.Contains("crit_chance") &&
                crit == EditorText.Get("Roster_Crit") + "  4.0%" +
                    (hero.Stats.HasMissingData ? "\n" + EditorText.Get("Roster_MissingData") : ""),
                "The critical chance tooltip must exclude temporary effects and the generic notice. " + crit);
            var source = view.Source!;
            var picker = new InitialQuirkSelectionDialog(new(source, hero, true, null), hero.Name, []);
            Assert(picker.QuirkGrid.Items.Count > 0 && picker.QuirkGrid.Items.Cast<object>().All(item =>
                ((HeroInitialQuirkDefinition)item.GetType().GetProperty("Definition")!.GetValue(item)!).IsDisease),
                "Disease picker contains ordinary quirks.");
            RenderContractWindow(picker, new Size(picker.Width, picker.Height), Path.Combine(root, "diseases.png"));
            using (var diseases = new QuirkDialogSession(picker))
            {
                Assert(!diseases.Box("held_disease").IsEnabled &&
                    diseases.Reason("held_disease") == EditorText.Format("Roster_RosterLimit", "held_disease", 1),
                    "A disease already at the roster limit must be disabled.");
                await diseases.ToggleAsync("roster_curse");
                Assert(picker.SelectionSummaryTextBlock.Text == "疾病 1/3（占位 3/3）" &&
                    !diseases.Box("roster_disease").IsEnabled && diseases.Reason("roster_disease") == EditorText.Format("Roster_Slots", 4, 3),
                    "One three-slot disease must fill all slots without consuming three records.");
                await diseases.ToggleAsync("roster_curse");
                await diseases.ToggleAsync("roster_disease");
                Assert(picker.Accept.IsEnabled && diseases.SelectedIds().SequenceEqual(["roster_disease"]) &&
                    picker.SelectionSummaryTextBlock.Text == "疾病 1/3",
                    "Disease selection should enable preview.");
                Assert(!diseases.Box("second_positive_disease").IsEnabled &&
                    diseases.Reason("second_positive_disease") == EditorText.Format("Quirk_PositiveLimit", 2, 3),
                    "A positive disease can reach the positive record limit before filling the disease slots.");
            }
            using (var add = new QuirkDialogSession(new InitialQuirkSelectionDialog(new(source, hero, false, null), hero.Name, [])))
            {
                Assert(add.Window.SelectionSummaryTextBlock.Text == "正面 1/2（占位 0/2）    负面 3/5" &&
                    add.Box("available").IsEnabled && !add.Box("held").IsEnabled &&
                    add.Reason("held") == EditorText.Format("Roster_RosterLimit", "held", 1),
                    "Count deployed holders and ignore dead heroes in the picker.");
                await add.ToggleAsync("event_positive");
                Assert(add.Window.SelectionSummaryTextBlock.Text == "正面 2/2（占位 1/2）    负面 3/5" &&
                    !add.Box("available").IsEnabled && add.Reason("available") == EditorText.Format("Quirk_PositiveLimit", 2, 3) &&
                    !add.Reason("available").Contains("初始") && !add.Reason("free").Contains("初始"),
                    "Reaching the record count must disable additions even when a slot is free.");
                RenderContractWindow(add.Window, new Size(add.Window.Width, add.Window.Height), Path.Combine(root, "quirk-counts.png"));
                await add.ToggleAsync("event_positive");
                Assert(add.Box("available").IsEnabled && !add.Box("held").IsEnabled, "Recheck candidates after deselection.");
            }
            using (var replace = new QuirkDialogSession(new InitialQuirkSelectionDialog(
                new(source, hero, false, hero.Quirks.First(q => q.Id == "singleton")), hero.Name, [])))
            {
                Assert(!replace.Box("singleton").IsEnabled && !replace.Box("held").IsEnabled,
                    "Replacement must differ from the original and respect the roster limit.");
                await replace.ToggleAsync("event_positive");
                Assert(replace.Window.SelectionSummaryTextBlock.Text == "正面 2/2（占位 1/2）    负面 2/5",
                    "A replacement should remove the original from the summary.");
                await replace.ToggleAsync("event_unique");
                Assert(!replace.Box("event_positive").IsChecked!.Value &&
                    replace.SelectedIds().SequenceEqual(["event_unique"]) &&
                    replace.Window.SelectionSummaryTextBlock.Text == "正面 1/2（占位 0/2）    负面 3/5",
                    "A new replacement must supersede the previous selection in both counts.");
            }
            var first = ((Panel)view.NegativeQuirks.Content).Children.OfType<DockPanel>().First();
            Assert(first.ContextMenu.Items.Count == 3 && view.TraitArea.ContextMenu.Items.Count == 1 &&
                view.Diseases.ContextMenu.Items.Count == 1 && view.StatsTitle.ContextMenu.Items.Count == 2,
                "Wrong roster context commands.");
            var before = ProfileFilesHash(f.Content.Profile.ProfileDirectory);
            ticker.Start();
            await (Task)typeof(MainWindow).GetMethod("EditRosterAsync", flags)!.Invoke(window,
                [new RosterCommand(hero, RosterAction.Personal, Focus: "speed_rating")])!;
            if (failure != null) throw failure;
            Assert(dialogs == 6 && view.SelectedHero?.Id == hero.Id && view.SelectedHero.Personal["speed_rating"] == 8,
                $"Expected Back, then one applied preview and a refreshed hero. Dialog count: {dialogs}.");
            var after = ProfileFilesHash(f.Content.Profile.ProfileDirectory);
            Assert(before.Keys.Where(k => before[k] != after[k]).SequenceEqual(["persist.roster.json"]) &&
                Directory.GetFiles(locations.BackupDirectory, "persist.roster.json", SearchOption.AllDirectories).Length == 1,
                "Back should create no backup and Apply should create one.");
            var refreshed = view.SelectedHero!;
            await (Task)typeof(MainWindow).GetMethod("EditRosterAsync", flags)!.Invoke(window,
                [new RosterCommand(refreshed, RosterAction.Lock, refreshed.Quirks.Single(q => q.Id == "singleton"))])!;
            if (failure != null) throw failure;
            Assert(dialogs == 7 && after.OrderBy(p => p.Key).SequenceEqual(
                    ProfileFilesHash(f.Content.Profile.ProfileDirectory).OrderBy(p => p.Key)) &&
                Directory.GetFiles(locations.BackupDirectory, "persist.roster.json", SearchOption.AllDirectories).Length == 1,
                "The dismissed preview must leave no write or additional backup.");
            Console.WriteLine("PASS: roster WPF menus, filtered picker, preview, draft, apply, local refresh and game launch.");
        }
        finally { ticker.Stop(); window.Close(); }
    }
}
