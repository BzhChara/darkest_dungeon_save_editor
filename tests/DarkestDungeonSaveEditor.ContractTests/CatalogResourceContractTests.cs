internal static partial class ContractSuite
{
    private static async Task VerifyCatalogResourceIsolationAsync(ProfileCatalogSnapshot snapshot, ContractFixture fixture)
    {
        var content = snapshot.Content;
        var buff = Path.Combine(fixture.ActiveWorkshopRoot, "shared", "buffs", "max_hp_a.buffs.json");
        var events = Path.Combine(fixture.ActiveWorkshopRoot, "campaign", "town_events", "runtime_hero.town_events.events.json");
        var build = new CatalogBuild();
        await Task.WhenAll(Task.Run(() => build.LoadTrinkets(content)), Task.Run(() => build.LoadTownEvents(content)));
        using (File.Open(buff, FileMode.Open, FileAccess.Read, FileShare.None))
        using (File.Open(events, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var heroes = build.LoadHeroes(content);
            Assert(heroes.Issues.Any(issue => issue.Contains(buff)) && heroes.Issues.Any(issue => issue.Contains(events)) &&
                   heroes.RecruitEvents.All(row => row.Id != "recruit_runtime_hero"),
                "Heroes must reopen Buff and event files even after trinkets and events read them in the same build.");
            using var scope = build.EnterRead();
            var error = await CaptureSaveFailureAsync(() => Task.Run(() => snapshot.ResourcesMatch(true, false, false, default)));
            Assert(error is IOException, "Publication must recheck the actual definition files.");
        }
        var recovered = build.LoadHeroes(content);
        Assert(recovered.RecruitEvents.Any(row => row.Id == "recruit_runtime_hero") &&
               recovered.Issues.All(issue => !issue.Contains(buff) && !issue.Contains(events)),
            "An independent read in the same build must recover after the files become readable.");

        var root = Path.Combine(fixture.RunRoot, "shared-catalog");
        var texts = Directory.CreateDirectory(Path.Combine(root, "localization")).FullName;
        var xml = Path.Combine(texts, "shared.string_table.xml");
        File.WriteAllText(xml, """
            <root><language id="english"><entry id="hero_name_a">Alice</entry>
            <entry id="hero_class_name_a">Class</entry><entry>No key</entry></language></root>
            """);
        var testContent = content with { Sources = [new ActiveContentSource("base", "base", "base", root, 0)] };
        string[] paths = [Path.Combine(texts, "shared_english.loc"), Path.Combine(texts, "shared_schinese.loc2")];
        foreach (var path in paths)
            WriteBinaryIsolationFixture(path, Path.GetExtension(path), new Dictionary<string, byte[]>
            {
                ["town_event_title_a"] = "Event"u8.ToArray(),
                ["str_inventory_title_trinketa"] = "Charm"u8.ToArray(),
                ["unrelated"] = [0xff]
            });

        var json = Path.Combine(root, "shared.json");
        File.WriteAllText(json, """{"events":[/*allowed*/1,],"events":[]}""");
        using (build.EnterRead())
        {
            using var original = NativeJsonReader.OpenDefinition(json);
            File.WriteAllText(json, "{}");
            using var updated = NativeJsonReader.OpenDefinition(json);
            Assert(NativeJsonReader.Array(original.RootElement, "events").Count() == 1 &&
                   !updated.RootElement.EnumerateObject().Any(),
                "Each definition read must see fresh bytes and preserve first members, comments and trailing commas.");
            var names = new List<string>();
            Assert(ContentLocalizationCatalog.ReadHeroNames(xml, names).SequenceEqual(["Alice"]) && names.Count == 1,
                "The first XML reader must see personal names and entry diagnostics.");
            using (File.Open(xml, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var first = ContentLocalizationCatalog.Load(testContent, ["town_event_title_a"]);
                using var locLock = File.Open(paths[0], FileMode.Open, FileAccess.Read, FileShare.None);
                using var loc2Lock = File.Open(paths[1], FileMode.Open, FileAccess.Read, FileShare.None);
                var second = ContentLocalizationCatalog.Load(testContent, ["str_inventory_title_trinketa", "hero_class_name_a"]);
                Assert(first.GetTownEventName("a") == new BilingualContentName("Event", "Event") &&
                       second.GetTrinketName("a") == new BilingualContentName("Charm", "Charm") &&
                       second.GetHeroClassName("a").English == "Class" && second.GetTownEventName("a") == BilingualContentName.Empty &&
                       first.Issues.Count == 3 && second.Issues.SequenceEqual(first.Issues),
                    "XML, LOC and LOC2 must serve different key sets and replay diagnostics independently for every consumer.");
                var language = EditorText.Culture.Name;
                try
                {
                    EditorText.Initialize("en", EditorText.SystemCulture);
                    var translated = ContentLocalizationCatalog.Load(testContent, ["town_event_title_a"]).Issues;
                    Assert(translated.Count == 3 && translated.Any(issue => issue.Contains("XML entry 3：Missing ID")) &&
                           translated.Count(issue => issue.Contains("Invalid UTF-8 encoding") && issue.Contains("value index")) == 2,
                        "Shared XML and binary diagnostic examples must use the new language. " + string.Join(" | ", translated));
                }
                finally { EditorText.Initialize(language, EditorText.SystemCulture); }
            }
            File.WriteAllText(xml, """<root><language id="english"><entry id="hero_name_a">Bob</entry></language></root>""");
            Assert(ContentLocalizationCatalog.ReadHeroNames(xml, []).SequenceEqual(["Alice"]),
                "The current build must keep its original language table.");
            ProfileCatalogContentFingerprint.Capture(testContent.Sources, default, build.StartCheck());
            Assert(ContentLocalizationCatalog.ReadHeroNames(xml, []).SequenceEqual(["Bob"]),
                "A fresh check must retire the language tables even if it reuses the build object.");
        }
        Assert(CatalogBuild.Current is null, "The resource scope must not escape to the next operation.");
        Console.WriteLine("PASS: independent JSON reads, shared XML, LOC and LOC2, diagnostics and fresh validation.");
    }
}
