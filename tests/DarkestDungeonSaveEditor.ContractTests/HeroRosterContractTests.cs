using System.Reflection;
using System.Windows.Controls;
using System.Windows.Threading;
using DarkestDungeonSaveEditor.App;
using Vector2 = System.Numerics.Vector2;

internal static partial class ContractSuite
{
    private static void VerifyRosterHeaderAlignment(HeroRosterPanel view)
    {
        var left = view.GuildHeader.TranslatePoint(default, view).X;
        var right = left + view.GuildHeader.ActualWidth;
        var bandLeft = view.StatColumn.TranslatePoint(default, view).X;
        var rosterLeft = view.HeroesList.TranslatePoint(default, view).X;
        Assert(Math.Abs(left - bandLeft) < 1 && Math.Abs(view.GuildHeader.ActualWidth - view.StatColumn.ActualWidth) < 1 &&
               Math.Abs(right - rosterLeft) < 2,
            $"The hero banner ({left}–{right}) must cover the panel from {bandLeft} to the roster ({rosterLeft}).");
    }

    private static void VerifyRosterArch(HeroRosterPanel view)
    {
        var area = view.PortraitArea;
        Rect Bounds(Image image) => image.TransformToAncestor(area).TransformBounds(new Rect(image.RenderSize));
        var arch = Bounds(view.Arch);
        var status = Bounds(view.StatusFrame);
        var inset = area.ActualWidth * .1;
        Assert(inset > 0 && Math.Abs(arch.Left - inset) < 1 && Math.Abs(arch.Right - (area.ActualWidth - inset)) < 1,
            $"The arch must be centered at 80% of the portrait column: {arch} in {area.RenderSize}.");
        Assert(Math.Abs(status.Width - status.Height * 193 / 149) < 1 && Math.Abs(arch.Top - status.Bottom) < 1,
            "Widening the arch must preserve the status frame proportions and vertical join.");
    }

    private static void VerifyRosterOverflow(MainWindow window, string root)
    {
        window.RosterTab.IsSelected = true;
        FlushLanguageBindings();
        var game = Path.Combine(root, "roster-counts");
        WriteBoardTestImage(Path.Combine(game, "campaign/town/roster/rosterelement.background.png"), 400, 60, 68);
        WriteBoardTestImage(Path.Combine(game, "shared/character/characterpanel_frames.png"), 1400, 800, 68);
        var content = QueryContent(game, [new("base", "base", "base", game, 0)]);
        var view = window.RosterPanel;
        var build = new CatalogBuild();
        VerifyRosterTooltips(view, build, content);
        foreach (var (pos, neg) in new[] { (5, 5), (6, 6), (12, 5), (5, 9) })
        {
            var definitions = Enumerable.Range(0, pos + neg + 1).Select(i =>
                new HeroInitialQuirkDefinition("trait_" + i, i < pos, 0, i == pos + neg, null, [], [],
                    HeroInitialQuirkKind.Natural, false, HeroInitialQuirkWriteStatus.Direct, "", "", "", [])).ToArray();
            var catalog = new HeroClassCatalogResult("", [0], [], [], definitions, [], []);
            var entry = new RosterEntry("1", "Name", "test", 0, 130, 0, 0, 0, null, "",
                definitions.Select(d => (d.Id, false, (int?)null)).ToArray(), [], []);
            var state = new ProfileCatalogState(content, "", new Dictionary<string, string?>(), DateTime.UtcNow)
                { Roster = [entry] };
            view.SetRoster(HeroRoster.Load(build, state, catalog, []));
            window.UpdateLayout();
            FlushLanguageBindings();
            VerifyRosterHeaderAlignment(view);
            var top = view.PositiveQuirks;
            var bottom = view.NegativeQuirks;
            var diseases = view.Diseases;
            Assert(view.StressPips.Children.Count == 10 &&
                view.StressPips.TranslatePoint(default, view).X < view.StatColumn.TranslatePoint(default, view).X,
                "The ten stress pips belong on the portrait side only.");
            Assert(top.ActualHeight == bottom.ActualHeight && Math.Abs(top.ActualWidth - bottom.ActualWidth) <= 1 &&
                top.ActualHeight > 0 && view.QuirkBand.ActualWidth == view.DiseaseBand.ActualWidth &&
                top.TranslatePoint(new Point(top.ActualWidth, 0), view).X < bottom.TranslatePoint(default, view).X &&
                (top.ComputedVerticalScrollBarVisibility == Visibility.Visible) == (pos > 5) &&
                (bottom.ComputedVerticalScrollBarVisibility == Visibility.Visible) == (neg > 5) &&
                bottom.TranslatePoint(new Point(0, bottom.ActualHeight), view).Y < diseases.TranslatePoint(default, view).Y &&
                Math.Abs(top.ScrollableHeight - (pos - 5) * top.ActualHeight / 5) < 1 &&
                Math.Abs(bottom.ScrollableHeight - (neg - 5) * bottom.ActualHeight / 5) < 1,
                $"The two lists each fit five entries. Only excess entries scroll ({pos} + {neg}).");
            var longer = pos > 5 ? top : bottom;
            longer.ScrollToBottom();
            FlushLanguageBindings();
            Assert(longer.VerticalOffset == longer.ScrollableHeight &&
                (longer == top ? bottom : top).VerticalOffset == 0 && diseases.VerticalOffset == 0,
                "Scrolling one list must not displace the other traits or the diseases.");
            if (pos == 5 && neg == 5)
            {
                var many = state with { Roster = Enumerable.Range(1, 32).Select(i => entry with { Id = i.ToString() }).ToArray() };
                view.SetRoster(HeroRoster.Load(build, many, catalog, []));
                VerifyRosterResize(window, root);
            }
        }
        view.SetRoster(null);
    }

    private static void VerifyRosterTooltips(HeroRosterPanel view, CatalogBuild build, ActiveContentSnapshot content)
    {
        var sameName = new BilingualContentName("黯夜", "Night");
        var turns = new HeroQuirkEvolutionDefinition(20, 30, null, "stage2", false, null);
        HeroInitialQuirkDefinition Trait(string id, HeroQuirkEvolutionDefinition? timer, bool positive = true, bool disease = false) =>
            new(id, positive, 0, disease, timer, [], [], HeroInitialQuirkKind.Natural, false,
                HeroInitialQuirkWriteStatus.Direct, "", "", "", []) { LocalizedName = sameName };
        var catalog = new HeroClassCatalogResult("", [0], [], [], [
            Trait("stage1", turns), Trait("stage2", null), Trait("no_timer", turns),
            Trait("negative", turns with { DurationType = HeroQuirkEvolutionDurationType.CombatEnd }, false),
            Trait("disease", turns with { DurationType = HeroQuirkEvolutionDurationType.QuestEnd }, false, true)
        ], [], []);
        var root = JsonNode.Parse("""
            {"heroes":{"1":{"hero_file_data":{"raw_data":{"base_root":{"actor":{},"quirks":{
              "stage1":{"is_locked":true,"evolution_duration_remaining":7},
              "stage2":{"evolution_duration_remaining":0},"no_timer":{},
              "untranslated":{"evolution_duration_remaining":99},
              "negative":{"is_locked":true,"evolution_duration_remaining":1},
              "disease":{"evolution_duration_remaining":0}
            }}}}}}}
            """)!.AsObject();
        var state = new ProfileCatalogState(content, "", new Dictionary<string, string?>(), DateTime.UtcNow)
            { Roster = RosterEntry.Read(root) };
        var roster = HeroRoster.Load(build, state, catalog, []);
        view.SetRoster(roster);
        static DockPanel Row(ScrollViewer list, string id) => ((Panel)list.Content).Children.OfType<DockPanel>()
            .Single(r => ((string)r.ToolTip).Contains(EditorText.Format("Content_Id", id)));
        var pos = Row(view.PositiveQuirks, "stage1");
        var neg = Row(view.NegativeQuirks, "negative");
        var name = EditorText.IsChinese ? "黯夜" : "Night";
        Assert(pos.Children.OfType<TextBlock>().Single().Text == name && (string)pos.ToolTip == (EditorText.IsChinese
                ? "黯夜 · 已锁定\nID：stage1\n进化倒计时剩余 7 回合"
                : "Night · Locked\nID: stage1\nEvolution countdown · 7 turns remaining") &&
            (string)neg.ToolTip == (EditorText.IsChinese
                ? "黯夜 · 已锁定（严重）\nID：negative\n进化倒计时剩余 1 场战斗"
                : "Night · Locked (severe)\nID: negative\nEvolution countdown · 1 battle remaining") &&
            (string)Row(view.Diseases, "disease").ToolTip == (EditorText.IsChinese
                ? "黯夜\nID：disease\n进化倒计时剩余 0 次任务"
                : "Night\nID: disease\nEvolution countdown · 0 quests remaining"),
            "The roster must show saved counters in the correct units and keep names and lock states.");
        foreach (var id in new[] { "stage2", "no_timer" })
            Assert((string)Row(view.PositiveQuirks, id).ToolTip == name + "\n" + EditorText.Format("Content_Id", id),
                "Do not invent a countdown for a final stage or a missing counter.");
        Assert((string)Row(view.PositiveQuirks, "untranslated").ToolTip ==
            EditorText.Format("Content_Id", "untranslated") + "\n⚠ " + EditorText.Get("QuirkCheck_Missing") &&
            new[] { pos, neg }.All(row => (string)((MenuItem)row.ContextMenu.Items[2]).Header == EditorText.Get("Roster_Unlock")),
            "Show the unknown ID once with its warning and keep the unlock action for both polarities.");
        VerifyRosterQuirkLabels(roster, name);
        var labels = new[] { view.Attributes, view.Resistances }.SelectMany(grid => grid.Children.OfType<Panel>())
            .SelectMany(row => row.Children.OfType<DockPanel>()).Select(cell => cell.Children.OfType<TextBlock>().Last().Text);
        Assert(labels.SequenceEqual(new[] { "Hp", "Acc", "Dodge", "Crit", "Prot", "Damage", "Speed", "Stun", "Move",
            "Poison", "Bleed", "Disease", "Debuff", "Death", "Trap" }.Select(key => EditorText.Get("Roster_" + key))),
            "Each stat must remain in its game sheet row, with a single damage range.");
    }

    private static void VerifyRosterQuirkLabels(HeroRoster roster, string name)
    {
        var hero = roster.Heroes.Single();
        RosterQuirk Trait(string id) => hero.Quirks.Single(q => q.Id == id);
        var first = Trait("stage1");
        var second = Trait("stage2");
        string Summary(RosterAction action, RosterQuirk? before, RosterQuirk? after) =>
            RosterPresentation.Describe(new(hero with { Quirks = before == null ? [] : [before] },
                hero with { Quirks = after == null ? [] : [after] }, action, []));

        var replacement = Summary(RosterAction.Replace, first, second);
        Assert(replacement.Contains($"−  {name} (stage1)  ·  " + EditorText.Get("Roster_Locked")) &&
               replacement.Contains($"+  {name} (stage2)"), "The preview and log must distinguish both stages.");
        Assert(Summary(RosterAction.Lock, second, second with { Locked = true }).Contains($"{name} (stage2)") &&
               Summary(RosterAction.Unlock, first, first with { Locked = false }).Contains($"{name} (stage1)") &&
               Summary(RosterAction.Remove, Trait("disease"), null).Contains($"{name} (disease)"),
            "Lock, unlock and removal must identify the affected saved trait.");
        var added = Summary(RosterAction.Add, null, Trait("untranslated"));
        Assert(added.Contains("+  untranslated") && added.IndexOf("untranslated", StringComparison.Ordinal) ==
            added.LastIndexOf("untranslated", StringComparison.Ordinal), "A missing name must show the ID once.");
        using var picker = new QuirkDialogSession(new InitialQuirkSelectionDialog(
            new(roster, hero with { Quirks = [first] }, false, first), "Test", []));
        Assert(picker.Window.Subtitle.Text.EndsWith($"{name} (stage1)", StringComparison.Ordinal),
            "The replacement dialog must identify the original stage.");
    }

    private static void VerifyRosterResize(MainWindow window, string root)
    {
        var list = window.RosterPanel.HeroesList;
        var log = window.StatusTextBox;
        var append = typeof(MainWindow).GetMethod("AppendStatus", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var message = EditorText.IsChinese ? "无法读取存档文件" : "Could not read the save file";
        log.Text = string.Join(Environment.NewLine, Enumerable.Repeat("Status", 20));
        // The row's wide background can keep a virtualized row at its previous width until a scroll.
        foreach (var size in new[] { new Size(1460, 920), new Size(1920, 1080), new Size(1460, 920), new Size(1120, 720) })
        {
            window.Width = size.Width;
            window.Height = size.Height;
            FlushLanguageBindings();
            window.UpdateLayout();
            VerifyRosterArch(window.RosterPanel);
            append.Invoke(window, [message, false, DiagnosticLogLevel.Error]);
            FlushLanguageBindings();
            var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
            var viewport = FindViewport(row);
            var bounds = row.TransformToAncestor(viewport).TransformBounds(new Rect(row.RenderSize));
            Assert(viewport.ActualWidth > 0 && Math.Abs(bounds.Right - viewport.ActualWidth) <= 1,
                $"The level and XP column must stay inside the roster after resizing to {size}: {bounds} vs {viewport.RenderSize}.");
            var error = log.GetRectFromCharacterIndex(log.Text.LastIndexOf(message, StringComparison.Ordinal));
            Assert(log.Text.EndsWith(message, StringComparison.Ordinal) && error.Height > 0 &&
                   error.Top >= 0 && error.Bottom <= log.ActualHeight && Math.Abs(log.ViewportHeight - 3 * error.Height) <= 1,
                $"The newest error must remain readable without scrolling at {size}: {error}, viewport {log.ViewportHeight}.");
        }
        RenderContractWindow(window, new Size(1120, 720), Path.Combine(root, $"roster-resized-{EditorText.Culture.Name}.png"));
    }

    private static void VerifyRosterReading(string root)
    {
        VerifyStandingPose(Path.Combine(root, "standing-pose"));
        int[] levels = [0, 2, 8, 14, 24, 36, 48];
        Assert(HeroResolve.Read(0, levels) is { Level: 0, Progress: 0 } &&
               HeroResolve.Read(31, levels) is { Level: 4, Next: 36 } current &&
               Math.Abs(current.Progress - 7d / 12) < 1e-8 &&
               HeroResolve.Read(36, levels) is { Level: 5, Progress: 0 } &&
               HeroResolve.Read(48, levels) is { Level: 6, Next: null, Progress: 1 } &&
               HeroResolve.Read(52, levels) is { Level: 6, Next: null, Progress: 1 } &&
               HeroResolve.Read(10, [0, 5, 15]) is { Level: 1, Progress: .5 } &&
               HeroResolve.Read(null, levels) is null && HeroResolve.Read(1, []) is null,
            "Resolve bars use the active level interval and remain full at the highest level.");
        var fixture = HeroSelectionContent(Path.Combine(root, "roster-read"), "local");
        var overlay = fixture.Source;
        var game = fixture.Content.Sources.Single(source => source.Kind == "base").Directory;
        const string portrait = "heroes/selection/selection_C/selection_portrait_roster.png";
        const string header = "heroes/selection/selection_guild_header.png";
        WriteMultiMash(game, header, "base guild header");
        SelectionResource(fixture, header, "class artwork");
        WriteMultiMash(game, "heroes/selection/selection_A/selection_portrait_roster.png", "base A");
        WriteMultiMash(game, portrait, "base C");
        SelectionResource(fixture, portrait, "mod C");
        SelectionResource(fixture, "shared/character/characterpanel_frames.png", "incompatible character sheet");
        SelectionResource(fixture, "shared/character/character.layout.darkest", "character_layout: .hero_pos 10000 10000");
        SelectionResource(fixture, "heroes/selection/selection.override.darkest",
            "weapon: .name blade .dmg 8 16 .atk 0% .crit 4% .spd 5\narmour: .name coat .hp 25 .def 15% .prot 0\n" +
            "resistances: .stun 40% .disease 30% .death_blow 67%\n");
        SelectionResource(fixture, "shared/buffs/roster.buffs.json", """
            {"buffs":[{"id":"pair_hp","stat_type":"combat_stat_multiply","stat_sub_type":"max_hp","amount":0.2,"rule_type":"always"},
                      {"id":"slow","stat_type":"combat_stat_add","stat_sub_type":"speed_rating","amount":-3,"rule_type":"always"},
                      {"id":"outside_panel","stat_type":"stress_dmg_received_percent","amount":0.1,"rule_type":"always"},
                      {"id":"fasting","stat_type":"combat_stat_add","stat_sub_type":"speed_rating","amount":7,
                       "rule_type":"has_quirk","rule_data":{"string":"wasting"}},
                      {"id":"baron","stat_type":"combat_stat_add","stat_sub_type":"speed_rating","amount":4,"rule_type":"is_vampire"},
                      {"id":"vice","stat_type":"combat_stat_add","stat_sub_type":"speed_rating","amount":2,
                       "rule_type":"negative_quirk_above","rule_data":{"float":1}},
                      {"id":"calm","stat_type":"combat_stat_add","stat_sub_type":"crit_chance","amount":0.05,
                       "rule_type":"stress_below","rule_data":{"float":35}},
                      {"id":"tense","stat_type":"combat_stat_add","stat_sub_type":"speed_rating","amount":1,
                       "rule_type":"stress_above","rule_data":{"float":35}},
                      {"id":"virtue","stat_type":"combat_stat_add","stat_sub_type":"speed_rating","amount":8,"rule_type":"virtued"},
                      {"id":"unarmed","stat_type":"combat_stat_add","stat_sub_type":"damage_low","amount":1,"rule_type":"no_trinkets"}]}
            """);
        WriteMultiMash(game, "shared/trait/trait_library.json", """
            {"traits":[{"id":"depressed","buff_ids":["absent"]}]}
            """);
        var traitFile = SelectionResource(fixture, "shared/trait/trait_library.json", """
            {"traits":[{"id":"depressed","is_generated":false,"buff_ids":["slow"]},
                       {"id":"stalwart","buff_ids":["virtue"]}]}
            """);
        SelectionResource(fixture, "shared/quirk/roster.quirk_library.json", """
            {"quirks":[{"id":"known","is_positive":true,"buffs":["outside_panel"]},
                       {"id":"partial","is_positive":true,"buffs":["absent"]},
                       {"id":"wasting","is_positive":false,"is_disease":true,"tags":["vampire"],"buffs":[]},
                       {"id":"custom_stage","is_positive":false,"is_disease":true,"tags":["vampire"],"buffs":[]},
                       {"id":"vice_quirk","is_positive":false,"buffs":["unarmed"]}]}
            """);
        SelectionResource(fixture, "trinkets/roster.entries.trinkets.json", """
            {"entries":[{"id":"piece_a","set_id":"pair","buffs":[]},{"id":"piece_b","set_id":"pair","buffs":[]},
                        {"id":"conditions","buffs":["fasting","baron","vice","calm","tense"]},
                        {"id":"invalid_set","set_id":"\uD800","buffs":["pair_hp"]}]}
            """);
        var setFile = SelectionResource(fixture, "trinkets/roster.sets.trinkets.json", """
            {"sets":[{"id":"pair","buffs":["absent"]},{"id":"pair","buffs":["pair_hp"]}]}
            """);
        var raw = JsonNode.Parse("""
            {"heroes":{"71":{"hero_file_data":{"raw_data":{"base_root":{
              "actor":{"name":"Same","colour_variation":1,"current_mode_id":1781460143,"buff_group":{
                 "9":{"stat_type":2,"stat_sub_type":"damage_low","amount":4,"rule":0,"source":22,"duration":-1,"duration_type":"till_removed"},
                 "10":{"stat_type":11,"stat_sub_type":"death_blow","amount":0.3,"rule":0,"source":10,"duration":-1,"duration_type":"after_turn"}}},
              "roster.status":1,"heroClass":"selection","resolveXp":0,"m_Stress":12.5,"weapon_rank":0,"armour_rank":0,
              "quirks":{"missing":{"is_locked":true}}}}}},
              "72":{"hero_file_data":{"raw_data":{"base_root":{"actor":{"name":"Same","colour_variation":0},
              "heroClass":"selection","roster.status":0,"resolveXp":0}}}},
              "73":{"hero_file_data":{"raw_data":{"base_root":{"actor":{"name":"Dead"},"roster.status":3}}}}}}
            """)!.AsObject();
        var before = raw.ToJsonString();
        var state = new ProfileCatalogState(fixture.Content, "", new Dictionary<string, string?>(), DateTime.UtcNow)
            { Roster = RosterEntry.Read(raw) };
        var build = new CatalogBuild();
        var catalog = build.LoadHeroes(fixture.Content);
        var roster = HeroRoster.Load(build, state, catalog, []);
        Assert(roster.GameDirectory == game && roster.Heroes.Select(h => h.Id).SequenceEqual(["71","72"]),
            "Load active and deployed heroes by ID, exclude the dead and use the base UI root.");
        var first = roster.Heroes[0];
        var trinkets = build.LoadTrinkets(state.Content).Trinkets;
        VerifyRosterSheet(roster, state, raw);
        VerifyRosterConditions(HeroRoster.Load(build, state, catalog, trinkets, roster), state, raw);
        RosterStats Equipped(string quirk, params string[] ids)
        {
            var entry = state.Roster[0] with { Trinkets = ids, Quirks = [(quirk, false, null)] };
            return HeroRoster.Load(build, state with { Roster = [entry] }, catalog, trinkets, roster).Heroes.Single().Stats;
        }
        Assert(first.Stress == 12.5 && roster.Heroes[1].Stress is null, "Read the hero's saved stress without rounding.");
        var invalid = Equipped("known", "invalid_set");
        Assert(invalid.HasMissingData && Math.Abs(invalid.Values["max_hp"] - 30) < 1e-5,
            "A broken set name must not hide any ordinary trinkets or drop the equipped item's own Buffs.");
        var pair = Equipped("known", "piece_a", "piece_b");
        Assert(!pair.HasMissingData && Math.Abs(pair.Values["max_hp"] - 30) < 1e-5 &&
               Equipped("known", "piece_a", "piece_a").Values["max_hp"] == 25 &&
               Equipped("known", "piece_a", "piece_b", "piece_b").Values["max_hp"] == pair.Values["max_hp"],
            "Only distinct equipped items activate the winning set bonus, once per set.");
        Assert(Equipped("partial").HasMissingData && !Equipped("known").HasMissingData,
            "A missing modifier must be distinguished from a verified non-sheet Buff.");
        Assert(first.Appearance?.Portrait == Path.GetFullPath(Path.Combine(overlay, portrait)) &&
               first.Appearance.GuildHeader == Path.GetFullPath(Path.Combine(overlay, header)) &&
               roster.Heroes[1].Appearance?.GuildHeader == first.Appearance.GuildHeader &&
               roster.Heroes[1].Appearance?.Portrait?.StartsWith(game, StringComparison.OrdinalIgnoreCase) == true &&
               first.Quirks.Single() is { Locked: true, Id: "missing" } && first.Stats.HasMissingData &&
               first.Stats.ConditionalStats.Count == 0,
            "Skin C occupies slot one, including a replacement. Unknown locked quirks keep their ID.");
        Assert(first.Stats.Values["damage_low"] == 12 && first.Stats.Values["damage_high"] == 16 &&
            first.Stats.Values["death_blow"] == .87 && Math.Abs(first.Stats.Values["defense_rating"] - .15) < .001,
            "Use saved weapon and armour ranks, overrides, individual buffs and the death-blow cap.");
        var stats = RosterStats.Calculate(state.Roster[0], catalog.HeroClasses.Single(h => h.Id == first.ClassId),
            0, [], [
                new("combat_stat_add", "attack_rating", -.10, "always", false, ""),
                new("combat_stat_add", "max_hp", 3, "in_mode", false, "styleB"),
                new("combat_stat_add", "max_hp", 7, "in_mode", false, "styleA"),
                new("combat_stat_add", "attack_rating", .20, "lightabove", false, ""),
                new("combat_stat_add", "defense_rating", -.35, "always", false, ""),
                new("combat_stat_add", "protection_rating", .99, "always", false, ""),
                new("combat_stat_add", "speed_rating", -40, "always", false, ""),
                new("combat_stat_multiply", "damage_low", -.05, "always", false, ""),
                new("combat_stat_add", "damage_low", 4, "always", false, ""),
                new("resistance", "stun", 6, "always", false, "")
            ], [], false);
        Assert(!stats.HasMissingData && stats.ConditionalStats.SequenceEqual(["attack_rating"]) &&
            stats.Values["max_hp"] == 28 &&
            stats.Values["attack_rating"] == -.10 && stats.Values["defense_rating"] == 0 &&
            stats.Values["protection_rating"] == .80 && stats.Values["speed_rating"] == -20 &&
            stats.Values["stun"] == 5 && Math.Abs(stats.Values["damage_low"] - 11.4) < .001,
            "Keep sheet ACC separate from skill ACC, distinguish situational effects and apply bounds after modifiers.");
        var change = state with { Roster = state.Roster.Select(e => e with { Skin = 20 }).ToArray() };
        Assert(HeroRoster.Load(build, change, catalog, [], roster).Heroes.All(h =>
            h.Appearance is { Portrait: null, Idle: null, GuildHeader: not null }) &&
               before == raw.ToJsonString(), "A missing skin cannot silently select the first palette or alter the save.");
        var equipped = state.Roster[0] with { AfflictionId = "depressed", Trinkets = ["piece_a", "piece_b"], Quirks = [] };
        var assigned = state with { Roster = [equipped] };
        var loaded = HeroRoster.Load(build, assigned, catalog, trinkets, roster);
        File.WriteAllText(traitFile, """{"traits":[{"id":"depressed","buff_ids":[]}]}""");
        File.WriteAllText(setFile, """{"sets":[{"id":"pair","buffs":[]}]}""");
        var updated = state with { Roster = [equipped with { Stress = 35 }] };
        var retained = HeroRoster.Load(new CatalogBuild(), updated, catalog, trinkets, loaded).Heroes.Single().Stats;
        var next = new CatalogBuild();
        var reloaded = HeroRoster.Load(next, updated, next.LoadHeroes(fixture.Content), trinkets, loaded).Heroes.Single().Stats;
        Assert(retained.Values["speed_rating"] == 2 && Math.Abs(retained.Values["max_hp"] - 30) < 1e-5 &&
               reloaded.Values["speed_rating"] == 5 && reloaded.Values["max_hp"] == 25 &&
               !retained.HasMissingData && !reloaded.HasMissingData,
            "Roster refresh reuses assigned traits and sets only until content is rebuilt.");
        Console.WriteLine("PASS: read-only roster, skin slots, base layout, equipped stats and identity.");
    }

    private static void VerifyRosterConditions(HeroRoster roster, ProfileCatalogState state, JsonObject source)
    {
        var root = source.DeepClone().AsObject();
        var hero = JsonSupport.RequireObject(root, "heroes", "71", "hero_file_data", "raw_data", "base_root");
        var actor = JsonSupport.RequireObject(hero, "actor");
        var traits = new JsonObject();
        hero["quirks"] = traits;
        hero["trinkets"] = JsonNode.Parse("""{"items":{"0":{"id":"conditions"}}}""");
        actor["buff_group"] = new JsonObject();
        RosterStats Read() => roster.Recalculate(state, root, "71").Stats;
        double Speed() => Read().Values["speed_rating"];
        foreach (var (stress, speed, crit) in new[] { (34.99, 5, .09), (35, 6, .09), (35.01, 6, .04) })
        {
            hero["m_Stress"] = stress;
            var stats = Read();
            Assert(!stats.HasMissingData && stats.Values["speed_rating"] == speed &&
                Math.Abs(stats.Values["crit_chance"] - crit) < .00001,
                "Stress gates compare the unrounded value inclusively in both directions.");
        }
        hero["m_Stress"] = 0.0;
        traits["wasting"] = new JsonObject();
        Assert(Speed() == 5 + 7 + 4, "A disease can satisfy both a specific ID and the vampire tag.");
        traits.Remove("wasting");
        traits["custom_stage"] = new JsonObject();
        Assert(Speed() == 5 + 4, "A Mod's vampire tag is independent of its ID and does not count as a negative quirk.");
        traits["vice_quirk"] = new JsonObject { ["is_locked"] = true };
        var equipped = Read();
        Assert(equipped.Values["speed_rating"] == 5 + 4 + 2 && equipped.WithoutTrinkets["speed_rating"] == 5 &&
               equipped.Values["damage_low"] == 8 && equipped.WithoutTrinkets["damage_low"] == 9,
            "Count negative quirks at the threshold and re-evaluate no_trinkets after removing the item.");
        hero["virtue_type_id"] = "stalwart";
        Assert(Speed() == 5 + 4 + 2 + 8, "Apply a saved virtue's own effect once.");

        hero.Remove("trinkets");
        hero["m_Stress"] = 12.5;
        var group = JsonSupport.RequireObject(actor, "buff_group");
        void Add(int rule, double amount, double number = 0, string text = "", bool inverse = false)
        {
            group.Add($"test{group.Count}", new JsonObject
            {
                ["stat_type"] = 2, ["stat_sub_type"] = "speed_rating", ["amount"] = amount,
                ["source"] = 22, ["duration"] = -1, ["duration_type"] = "till_removed",
                ["rule"] = rule, ["is_false_rule"] = inverse, ["ruledata_string"] = text, ["ruledata_number"] = number
            });
        }
        Add(6, 1, 12.5);
        Add(7, 2, 12.5);
        Add(29, 4);
        Add(31, 16, text: "wasting", inverse: true);
        Add(30, 32, inverse: true); // target_is_vampire requires a target, even when inverted.
        Add(50, 64, 1);
        Add(9, 128, inverse: true);
        Assert(Speed() == 5 + 8 + 1 + 2 + 4 + 16 + 64, "Saved rule IDs must agree with the definition rules, excluding target checks.");
        hero.Remove("m_Stress");
        hero.Remove("virtue_type_id");
        traits.Clear();
        traits["wasting"] = new JsonObject();
        var noStress = Read();
        Assert(noStress.HasMissingData && noStress.Values["speed_rating"] == 5 + 4 + 128,
            "Missing stress leaves persistent stress effects unknown while inverted conditions still follow trait changes.");
        group.Clear();
        Add(7, 8, 10);
        group["test0"]!["duration"] = 1;
        Assert(!Read().HasMissingData, "A temporary effect alone does not require a saved stress value.");

        group.Clear();
        traits.Clear();
        traits["vice_quirk"] = new JsonObject();
        traits["missing"] = new JsonObject();
        Add(31, 1, text: "missing");
        Add(31, 2, text: "wasting", inverse: true);
        Add(50, 4, 1);
        Add(50, 8, 2, inverse: true);
        Add(50, 16, 3, inverse: true);
        Add(29, 32, inverse: true);
        var partial = Read();
        Assert(partial.HasMissingData && partial.Values["speed_rating"] == 5 + 1 + 2 + 4 + 16,
            "Saved IDs remain known. One or two negative quirks are possible and the missing tag is unknown.");
    }

    private static void VerifyRosterSheet(HeroRoster roster, ProfileCatalogState state, JsonObject source)
    {
        var root = source.DeepClone().AsObject();
        var hero = JsonSupport.RequireObject(root, "heroes", "71", "hero_file_data", "raw_data", "base_root");
        var prefix = new string('z', 63);
        var quirks = new JsonObject();
        foreach (var id in new[] { "bloodthirsty", "off_guard", "Z", "alpha", "𐀀", "\uE000", prefix + "乙", prefix + "一" })
            quirks[id] = new JsonObject { ["is_locked"] = id is "off_guard" or "alpha" };
        hero["quirks"] = quirks;
        var before = root.ToJsonString();
        RecruitedHero Read() => roster.Recalculate(state, root, "71");
        Assert(Read().Quirks.Select(q => q.Id).SequenceEqual(
            ["alpha", "off_guard", "Z", "bloodthirsty", prefix + "乙", prefix + "一", "\uE000", "𐀀"]) &&
            root.ToJsonString() == before, "Sort locked traits first, then compare 64 UTF-8 bytes without reordering the save.");

        hero["quirks"] = new JsonObject { ["known"] = new JsonObject() };
        hero["affliction_type_id"] = "depressed";
        var group = JsonSupport.RequireObject(hero, "actor", "buff_group");
        void Add(int amount, int sourceId = 22, int duration = -1, string type = "after_turn",
            int rule = 0, bool inverse = false, bool battleOnly = false)
        {
            group.Add($"test{group.Count}", new JsonObject
            {
                ["stat_type"] = 2, ["stat_sub_type"] = "speed_rating", ["amount"] = (double)amount,
                ["source"] = sourceId, ["duration"] = duration, ["duration_type"] = type,
                ["rule"] = rule, ["is_false_rule"] = inverse, ["ruledata_string"] = "styleB",
                ["remove_on_battle_complete"] = battleOnly
            });
        }
        Add(1, rule: 8);   // afflicted
        Add(2, rule: 27);  // in_mode
        Add(4, rule: 46);  // no_trinkets
        Add(8, rule: 8, inverse: true);
        var town = Read().Stats;
        Assert(!town.HasMissingData && town.Values["speed_rating"] == 5 - 3 + 1 + 2 + 4 && town.ConditionalStats.Count == 0,
            "Apply the active Mod's assigned affliction once, independently of conditional Buffs and the random pool.");
        Add(100, sourceId: 1);
        Add(100, sourceId: 8, type: "till_removed");
        Add(100, sourceId: 15);
        Add(100, sourceId: 30, duration: 1);
        Add(100, duration: 2);
        Add(100, type: "quest_end");
        Add(100, battleOnly: true);
        Add(100, rule: 20, inverse: true);
        var raid = Read().Stats;
        Assert(!raid.HasMissingData && raid.Values["speed_rating"] == town.Values["speed_rating"] &&
            raid.ConditionalStats.SequenceEqual(["speed_rating"]), "Combat, camping and quest effects leaked into the sheet.");
        hero["affliction_type_id"] = "";
        Assert(Read().Stats.Values["speed_rating"] == 5 + 2 + 4 + 8, "Removing an affliction must also reverse its rule.");
        hero["affliction_type_id"] = "absent";
        Assert(Read().Stats.HasMissingData, "An unresolved affliction must mark the sheet as incomplete.");
    }

    private static void VerifyStandingPose(string folder)
    {
        var pose = new HeroPoseFiles(Path.Combine(folder, "idle.skel"), Path.Combine(folder, "idle.atlas"),
            Path.Combine(folder, "skin.png"));
        // Only the left half is opaque. Sampling raw atlas pixels would miss the entire attachment.
        WriteBoardTestImage(pose.Texture, 50, 20, 190, opaqueSide: -1);
        using (var data = new BinaryWriter(File.Create(pose.Skeleton)))
        {
            void Text(string value)
            {
                var bytes = Encoding.UTF8.GetBytes(value);
                data.Write7BitEncodedInt(bytes.Length + 1);
                data.Write(bytes);
            }
            void Numbers(params float[] values)
            {
                foreach (var f in values) data.Write(BinaryPrimitives.ReverseEndianness(BitConverter.SingleToInt32Bits(f)));
            }
            data.Write((byte)0); Text("2.1.27"); Numbers(0, 0); data.Write(false);
            data.Write((byte)1); Text("root"); data.Write((byte)0); Numbers(15, 24, 1, 1, 0, 0);
            data.Write(new byte[] { 0, 0, 1, 1, 0 }); // bone flags, no IK
            data.Write((byte)1); Text("slot"); data.Write((byte)0); data.Write(uint.MaxValue); Text("body"); data.Write((byte)0);
            data.Write(new byte[] { 1, 0, 1 }); Text("body"); // default skin, slot zero, one region
            data.Write(new byte[] { 0, 0, 0 }); Numbers(0, 0, 1, 1, 0, 12, 18); data.Write(uint.MaxValue);
            data.Write(new byte[] { 0, 0, 0 }); // no additional skins, events or animations
        }
        foreach (bool rotated in new[] { false, true })
        {
            File.WriteAllText(pose.Atlas, $"""
                idle.png
                size: 100,80
                format: RGBA8888
                filter: Linear,Linear
                repeat: none
                body
                  rotate: {rotated.ToString().ToLowerInvariant()}
                  xy: 28,16
                  size: 12,18
                  orig: 12,18
                  offset: 0,0
                  index: -1
                """);
            var part = HeroPoseReader.Load(pose.Skeleton, pose.Atlas, new(50, 20)).Single();
            Assert(part.Texels[0] == (rotated ? new Vector2(23, 7) : new Vector2(14, 8.5f)),
                "Convert both atlas axes to skin pixels after rotation.");
            var image = HeroArtwork.Render(pose, default);
            Assert(image is not null && Math.Abs(image.Bounds.X - 9) < .02 && Math.Abs(image.Bounds.Y + 33) < .02 &&
                Math.Abs(image.Bounds.Width - 12) < .02 && Math.Abs(image.Bounds.Height - 18) < .02,
                "A resized skin must preserve the attachment's size and position relative to the skeleton.");
        }
    }

    // Optional real-asset check. Only the caller's isolated copy is decoded. No game process,
    // manifest preparation, automatic maintenance or write operation is started here.
    public static async Task RunRosterReadOnlyAsync(string repository, string game, string workshop, string copy)
    {
        var root = Path.Combine(repository, "artifacts", "roster-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Console.WriteLine($"Artifacts: {root}");
        VerifyRosterReading(root);
        var codec = DsonSaveCodec.CreateNative();
        var before = ProfileFilesHash(copy);
        var local = Path.Combine(game, "mods");
        var content = await ActiveContentResolver.ResolveAsync(SteamDiscovery.OpenProfile(copy), game, workshop, local, codec, root);
        var reader = new ProfileCatalogSnapshotReader(content, codec, game, workshop, local, root);
        var build = new CatalogBuild();
        using var pending = await reader.BeginReadAsync(default);
        var state = await pending.InspectAsync(build, true, default);
        var catalog = build.LoadHeroes(state.Content);
        var trinkets = build.LoadTrinkets(state.Content);
        var roster = HeroRoster.Load(build, state, catalog, trinkets.Trinkets);
        await pending.BuildAsync(default);
        pending.Validate(default);
        var snapshot = pending.Commit(default);
        Assert(roster.Heroes.Count > 0 && ReferenceEquals(snapshot.Roster, state.Roster),
            "The isolated profile must have recruited heroes in its verified snapshot.");
        Console.WriteLine($"Recruited: {roster.Heroes.Count}. Active Mods: {state.Content.AppliedModCount}.");
        var placements = new Dictionary<HeroPoseFiles, Rect?>();
        // WPF's arranged size can differ from the requested size by floating-point roundoff.
        static bool SamePlacement(Rect? a, Rect? b) => a is { } x && b is { } y
            ? (x.TopLeft - y.TopLeft).Length < .001 && (x.BottomRight - y.BottomRight).Length < .001
            : a == b;
        foreach (var h in roster.Heroes.Take(4))
            Console.WriteLine($"{h.ClassId} {h.Id} skin {h.Skin} XP {h.Resolve}: {h.Appearance?.Portrait}\n" +
                string.Join(" ", h.Stats.Values.Select(pair => $"{pair.Key}={pair.Value:0.###}")));
        await RunWpfContractsAsync(async () =>
        {
            var window = new MainWindow(Path.Combine(root, "language.json"), gameRunningProbe: () => false)
            {
                ShowActivated = false, ShowInTaskbar = false, Left = -20000, Top = -20000,
                WindowStartupLocation = WindowStartupLocation.Manual
            };
            try
            {
                window.Show();
                window.RosterTab.IsSelected = true;
                var view = window.RosterPanel;
                view.SetRoster(roster);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var list = view.HeroesList;
                Assert(list.Items.Count == roster.Heroes.Count, "Every recruited hero must be selectable.");
                list.SelectedIndex = Math.Min(3, list.Items.Count - 1);
                await view.ArtworkReady;
                var selected = list.SelectedValue;
                Assert(new[] { view.QuirkBand, view.DiseaseBand, view.StatBand, view.ResistanceBand, view.RosterHeader,
                    view.TraitBackdrop, view.DiseaseEmblem, view.StatBackdrop, view.ResistBackdrop, view.StatusFrame, view.Arch }
                    .All(image => image.Source != null),
                    "The original installed textures must be present on the sheet and roster.");
                RenderContractWindow(window, new Size(1460, 920), Path.Combine(root, "window.png"));
                void VerifyStandingPlacement()
                {
                    var art = view.Standing;
                    if (view.SelectedHero?.Appearance?.Idle is { } pose)
                    {
                        Rect? shown = art.Source is null ? null :
                            new Rect(Canvas.GetLeft(art), Canvas.GetTop(art), art.ActualWidth, art.ActualHeight);
                        Assert(!placements.TryGetValue(pose, out var previous) || SamePlacement(previous, shown),
                            "Resizing the window must scale the frame without changing the pose's local bounds.");
                        placements[pose] = shown;
                    }
                    if (art.Source == null) return;
                    var origin = new Point(-Canvas.GetLeft(art), -Canvas.GetTop(art));
                    var anchor = view.PortraitFrame.TranslatePoint(new Point(109, 567), view.Sheet);
                    var scale = view.PortraitFrame.TranslatePoint(new Point(0, 100), view.Sheet) -
                                view.PortraitFrame.TranslatePoint(default, view.Sheet);
                    Assert((art.TranslatePoint(origin, view.Sheet) - anchor).Length < 1 &&
                           (art.TranslatePoint(origin + new Vector(0, 100), view.Sheet) - anchor - scale).Length < 1,
                        "Standing art must follow the same origin and scale as the original character frame.");
                }
                void CaptureSheet(string filename)
                {
                    VerifyRosterHeaderAlignment(view);
                    VerifyRosterArch(view);
                    VerifyStandingPlacement();
                    Assert(view.HeroName.FontWeight == FontWeights.Bold, "The selected hero's name must be bold.");
                    Assert(view.Sheet.RenderSize == view.RenderSize,
                        $"The sheet {view.Sheet.RenderSize} must fit the panel {view.RenderSize}.");
                    Assert((view.PositiveQuirks.ComputedVerticalScrollBarVisibility == Visibility.Visible) ==
                            (roster.Heroes[list.SelectedIndex].Quirks.Count(q => !q.Disease && q.Positive != false) > 5),
                        "Only positive traits beyond the first five need scrolling.");
                    var right = list.TranslatePoint(new Point(list.ActualWidth, list.ActualHeight), view).X;
                    var bottom = view.Diseases.TranslatePoint(new Point(0, view.Diseases.ActualHeight), view).Y;
                    Assert(Math.Abs(right - view.ActualWidth) < 2 && Math.Abs(bottom - view.ActualHeight) < 2,
                        $"The roster and diseases end at ({right}, {bottom}) in the panel {view.RenderSize}.");
                    double ValueEdge(Panel section, int column)
                    {
                        var line = (Panel)section.Children[0];
                        var cell = (Panel)line.Children[column];
                        var texts = cell.Children.OfType<TextBlock>().ToArray();
                        Assert(texts[0].FontWeight == FontWeights.Normal && texts[1].FontWeight == FontWeights.Normal,
                            "Attribute and resistance names and values should use regular text.");
                        return texts[0].TranslatePoint(new Point(texts[0].ActualWidth, 0), view).X;
                    }
                    for (int column = 0; column < 2; column++)
                        Assert(Math.Abs(ValueEdge(view.Attributes, column) - ValueEdge(view.Resistances, column)) < 1,
                            "Attribute and resistance values must share the same right edge.");
                    Console.WriteLine($"Sheet {view.ActualWidth}x{view.ActualHeight}.");
                    RenderContractElement(view.Sheet, view.RenderSize, Path.Combine(root, filename));
                }
                CaptureSheet("sheet.png");
                var stressed = roster.Heroes.FirstOrDefault(h => h.Stress == 90);
                if (stressed != null)
                {
                    list.SelectedValue = stressed.Id;
                    await view.ArtworkReady;
                    var pips = view.StressPips.Children.Cast<Image>().ToArray();
                    Assert(pips.Length == 10 && pips[0].Source != null && pips[9].Source != null &&
                           pips.Take(9).All(p => p.Source == pips[0].Source) && pips[9].Source != pips[0].Source,
                        "Ninety stress must show nine filled pips and one empty pip.");
                    CaptureSheet("stress-sheet.png");
                    list.SelectedValue = selected;
                    await view.ArtworkReady;
                }
                RenderContractWindow(window, new Size(1920, 1080), Path.Combine(root, "wide.png"));
                CaptureSheet("wide-sheet.png");
                // Use each class's effective artwork, including overrides, at the same aspect ratio as the live banner.
                var headers = new StackPanel { Background = Brushes.Black };
                int loaded = 0;
                foreach (var hero in roster.Heroes.DistinctBy(h => h.ClassId))
                {
                    list.SelectedValue = hero.Id;
                    await view.ArtworkReady;
                    view.UpdateLayout();
                    VerifyStandingPlacement();
                    VerifyRosterHeaderAlignment(view);
                    var band = view.GuildHeader;
                    if (band.Background is ImageBrush) loaded++;
                    else Console.WriteLine($"No header for {hero.ClassId}: {hero.Appearance?.GuildHeader}");
                    var row = new DockPanel { Margin = new Thickness(0, 0, 0, 2) };
                    row.Children.Add(new TextBlock { Text = hero.ClassId, Foreground = Brushes.White,
                        Width = 130, VerticalAlignment = VerticalAlignment.Center });
                    row.Children.Add(new Border { Background = band.Background, Width = band.ActualWidth / 2,
                        Height = band.ActualHeight / 2 });
                    headers.Children.Add(row);
                }
                headers.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                RenderContractElement(headers, headers.DesiredSize, Path.Combine(root, "class-headers.png"));
                Console.WriteLine($"Resolved class banners: {loaded}/{headers.Children.Count}.");
                list.SelectedValue = selected;
                EditorText.Initialize("en", EditorText.SystemCulture);
                view.RefreshLanguage();
                await view.ArtworkReady;
                Assert(Equals(selected, list.SelectedValue), "Keep the selected ID when switching languages.");
                RenderContractWindow(window, new Size(1120, 720), Path.Combine(root, "small-en.png"));
                CaptureSheet("small-sheet-en.png");
                list.SelectedIndex = list.Items.Count - 1;
                list.SelectedIndex = 0;
                await view.ArtworkReady;
                Assert(Equals(list.SelectedValue, roster.Heroes[0].Id), "Ignore stale selections.");
                view.SetRoster(null);
                Assert(view.Sheet.DataContext == null && list.Items.Count == 0 && view.Standing.Source == null,
                    "Invalidate rows on profile change.");
            }
            finally { window.Close(); }
        });
        int rendered = 0;
        var distinct = roster.Heroes.Select(hero => hero.Appearance?.Idle).Distinct().ToArray();
        foreach (var pose in distinct)
        {
            var image = HeroArtwork.Render(pose, default);
            if (pose != null && placements.TryGetValue(pose, out var shown))
                Assert(SamePlacement(shown, image?.Bounds),
                    $"The sheet must show the rendered pose at its original offset and size: {shown} vs {image?.Bounds}.");
            if (image is not null) rendered++;
            else Console.WriteLine("Unavailable pose: " + pose?.Skeleton);
        }
        Console.WriteLine($"Standing poses rendered: {rendered}/{distinct.Length}");
        Assert(before.OrderBy(p => p.Key).SequenceEqual(ProfileFilesHash(copy).OrderBy(p => p.Key)),
            "The save used for display must stay unchanged.");
    }
}
