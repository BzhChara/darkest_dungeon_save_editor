using System.Globalization;
using DarkestDungeonSaveEditor.App;

internal static partial class ContractSuite
{
    public static async Task RunCatalogDiagnosticsOnlyAsync(string repositoryRoot)
    {
        var fixture = BuildContractFixture(repositoryRoot);
        var profile = WriteBattleSafetyProfile(Path.Combine(fixture.RunRoot, "diagnostic-profile"));
        var gamePath = Path.Combine(profile.ProfileDirectory, "persist.game.json");
        var content = ActiveContentResolver.ResolveDecoded(profile, fixture.GameRoot, null, null,
            fixture.RunRoot, gamePath, ComputeSha256(gamePath));
        // The inventory cases exercise enabled versus disabled DLC paths;
        // this focused logging profile otherwise has no enabled DLC.
        const string inventoryDlc = "dlc/100_feature_pack/features/enabled_feature";
        RunContentInventoryContracts(content with
        {
            Sources = content.Sources.Append(new ActiveContentSource("inventory-dlc", "Inventory DLC", "dlc-feature",
                Path.Combine(fixture.GameRoot, inventoryDlc), 1) { VirtualPathPrefix = inventoryDlc }).ToArray()
        }, fixture);
        RunLoggingContracts(content, fixture.RunRoot);
        var snapshot = await new BattleMapSnapshotReader(fixture.Codec).LoadAsync(profile.ProfileDirectory);
        VerifyEncounterDiagnosticContracts(content, snapshot, fixture.RunRoot);
        await RunEncounterRecordContractsAsync(fixture.RunRoot, fixture.Codec);
        Console.WriteLine($"Artifacts: {fixture.RunRoot}");
    }

    private static void RunLoggingContracts(ActiveContentSnapshot content, string runRoot)
    {
        const string path = @"E:\fixture\localization\bad.string_table.xml";
        const string reason = "Invalid XML at line 5.";
        var raw = new[] { $"Failed to read localization '{path}': {reason}",
            CatalogIssueCode.DuplicateMod + @"E:\fixture" };
        var rawBefore = raw.ToArray();
        var entries = CatalogLogDiagnostics.Summarize([
            ("物品", raw),
            ("人物/怪癖/姓名", new[] { $"Failed to read hero names '{path.ToLowerInvariant()}': {reason}",
                raw[1] }),
            ("饰品", new[] { raw[0], $"Failed to read localization '{path}': Different failure.", "An unknown warning must survive." })
        ]);
        Assert(entries.Count == 4 && entries.Count(entry => entry.Level == DiagnosticLogLevel.Information) == 1 &&
               entries.Count(entry => entry.Level == DiagnosticLogLevel.Warning) == 3 && raw.SequenceEqual(rawBefore),
            "Catalog logging must merge equivalent directory notices and XML failures without changing raw issues or swallowing distinct/unknown failures.");
        var failure = entries.Single(entry => entry.Message.Contains(reason, StringComparison.Ordinal));
        Assert(failure.Message.Contains("人物/怪癖/姓名", StringComparison.Ordinal) &&
               failure.Message.Contains("物品", StringComparison.Ordinal) && failure.Message.Contains("饰品", StringComparison.Ordinal) &&
               failure.Message.Contains("可用译文仍保留", StringComparison.Ordinal) &&
               failure.Message.Contains("随机姓名需读取 XML", StringComparison.Ordinal) &&
               failure.Message.Contains(path, StringComparison.Ordinal),
            "Merged localization failures must retain the original file, reason and every reporting module without claiming all translations are missing.");
        var counts = CatalogLogDiagnostics.FormatSourceCounts(content with
        {
            AppliedModCount = 4,
            Sources = [new ActiveContentSource("base", "base", "base", runRoot, 0), new ActiveContentSource("local:one", "one", "local", runRoot, 1)],
            Issues = [CatalogIssueCode.MissingWorkshop + "123", CatalogIssueCode.AmbiguousLocal + "two", raw[1]]
        });
        Assert(counts.Contains("Mod 记录共 4 条（已解析 4 条，格式无效 0 条），已找到 1 个 Mod 来源，未能定位或识别 2 条记录，已合并 1 条重复记录", StringComparison.Ordinal) &&
               counts.Contains("生效的资源来源共 2 个（含原版游戏、游戏模式和 DLC）", StringComparison.Ordinal),
            "Enabled records, resolved Mod sources, unresolved entries and deduplicated directories must use separate counting units.");
        var malformedIssues = new List<string>();
        var appliedRecords = JsonNode.Parse("""{"0":{"name":"one","source":"mod_local_source"},"1":{"name":"incomplete"},"invalid":{}}""")!.AsObject();
        var parsedRecords = (System.Collections.IEnumerable)typeof(ActiveContentResolver)
            .GetMethod("ReadAppliedEntries", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .Invoke(null, [appliedRecords, malformedIssues])!;
        var malformedCounts = CatalogLogDiagnostics.FormatSourceCounts(content with
        {
            AppliedModCount = parsedRecords.Cast<object>().Count(),
            Issues = malformedIssues,
            Sources = [new ActiveContentSource("local:one", "one", "local", runRoot, 0)]
        });
        Assert(malformedCounts.Contains("Mod 记录共 3 条（已解析 1 条，格式无效 2 条）", StringComparison.Ordinal) &&
               malformedCounts.Contains("未能定位或识别 0 条记录", StringComparison.Ordinal),
            "Malformed and incomplete stored records must be counted explicitly without relabeling them as missing installed Mods or changing the resolver.");
        var missing = CatalogLogDiagnostics.Summarize([("来源", new[] { CatalogIssueCode.MissingWorkshop + "123" })]).Single();
        Assert(missing.Level == DiagnosticLogLevel.Warning && missing.Message.Contains("其余来源继续加载", StringComparison.Ordinal),
            "An uninstalled enabled source must be a scoped warning, not a whole-load failure.");
        var identity = RuntimeLogIdentity.Describe(typeof(ContractSuite).Assembly);
        Assert(identity.Contains(typeof(ContractSuite).Assembly.ManifestModule.ModuleVersionId.ToString("D"), StringComparison.Ordinal) &&
               identity.Contains(typeof(RuntimeLogIdentity).Assembly.ManifestModule.ModuleVersionId.ToString("D"), StringComparison.Ordinal) &&
               identity.Contains(typeof(ContractSuite).Assembly.Location, StringComparison.Ordinal) && identity.Contains("版本=", StringComparison.Ordinal),
            "Startup identity must distinguish the executable assembly and Core builds even when their public version is unchanged.");

        VerifyLocalizationLogEvidence(content, runRoot);
        VerifyBilingualCatalogWarnings(content, runRoot);
        VerifyAppliedEditLogContracts(content.Profile);
        VerifySessionLogContracts(runRoot);
        VerifyCatalogDiagnosticBatchContracts();
        VerifyDependencyWarningGroups();
        VerifyFileIssueLogGrouping();
        VerifyEncounterLocationRanges();
    }

    private static void VerifyBilingualCatalogWarnings(ActiveContentSnapshot content, string runRoot)
    {
        var root = Path.Combine(runRoot, "bilingual-logging");
        var csv = WriteMultiMash(root, "curios/test_curio_type_library.csv",
            QueryTypeCsv.Replace("query_loot,1", "FARMPLUS_LOOT_1,5", StringComparison.Ordinal));
        WriteMultiMash(root, "inventory/a.inventory.items.darkest",
            "inventory_item: .type estate .id test_unused .base_stack_limit 2 .estate_can_be_provision false\n");
        WriteMultiMash(root, "inventory/a.inventory.system_configs.darkest", QueryCapacity(8));
        var xml = WriteMultiMash(root, "localization/bad.string_table.xml", "<root>\n</oops>");
        var loc2 = WriteMultiMash(root, "localization/probe_english.loc2", "bad");
        WriteFixtureManifest(root);
        var isolated = content with { Sources = [new ActiveContentSource("local:logging", "logging", "local", root, 0)] };
        var missing = Path.Combine(root, "monsters", "missing (test).info.darkest");
        var absent = Path.Combine(root, "missing-source");
        var discovery = new List<string>();
        ContentFileDiscovery.ReportMissing(missing, "Actor discovery file", discovery);
        ContentFileDiscovery.Enumerate(isolated.Sources[0] with { Directory = absent }, [], discovery,
            "Actor discovery", new ContentFileRule("monsters", "*.darkest"));
        Assert(discovery.Select(CatalogIssueCode.DiscoveryKey).SequenceEqual([
                $"Actor discovery file listed by Mod is missing: {missing}",
                $"Actor discovery content source is missing: {absent}"]),
            "Localized discovery failures must retain the original fingerprint inputs.");
        var original = EditorText.Culture;
        var system = EditorText.SystemCulture;
        var ui = CultureInfo.CurrentUICulture;
        var defaultUi = CultureInfo.DefaultThreadCurrentUICulture;
        IReadOnlyList<string>? cachedItems = null, cachedNames = null;
        var settings = WriteMultiMash(runRoot, "bilingual-settings/language.json", "{}");
        try
        {
            foreach (var language in new[] { "zh-CN", "en" })
            {
                EditorText.Initialize(language, system);
                var zh = language == "zh-CN";
                var raid = JsonNode.Parse("""{"base_root":{"party":{"inventory":{"items":{}}}}}""")!.AsObject();
                var items = QuantityItemCatalog.LoadRaid(isolated, raid);
                var names = ReadLocalizationProbe(isolated, ["hero_class_name_log_probe"]);
                var monster = CatalogIssueCode.FileReadIssue(missing,
                    EditorText.Format("Encounter_BossRead", missing, EditorText.ReadError(new FileNotFoundException())));
                Assert(!CatalogIssueCode.DiscoveryMessage(monster).Contains("[DDSE:", StringComparison.Ordinal),
                    "A nested monster read failure must not expose internal codes.");
                var logs = CatalogLogDiagnostics.Summarize([
                    (zh ? "物品" : "Items", items.Issues),
                    (zh ? "姓名" : "Names", names.Issues),
                    (zh ? "来源" : "Sources", discovery),
                    (zh ? "战斗" : "Battle", new[] { monster })
                ]);
                void Check(string path, string text, string detail)
                {
                    var entry = logs.Single(e => e.FileMessage.Contains(path, StringComparison.OrdinalIgnoreCase));
                    var message = entry.FileMessage;
                    Assert(entry.Level == DiagnosticLogLevel.Warning && message.Contains(text, StringComparison.Ordinal) &&
                           message.Contains(detail, StringComparison.Ordinal) &&
                           !message.Contains(zh ? "。；" : ".;", StringComparison.Ordinal) &&
                           !message.Contains("[DDSE:", StringComparison.Ordinal) &&
                           (zh || !message.Replace(path, "", StringComparison.OrdinalIgnoreCase)
                               .Any(ch => ch is >= '\u4e00' and <= '\u9fff')),
                        $"Expected a localized {language} warning with path and reason: {message}");
                }
                Check(csv, zh ? "无法解析奇物文件" : "Could not read item references in curio file", zh ? "63 字节" : "63-byte");
                Check(xml, zh ? "第 2 行" : "line 2", zh ? "第 3 列" : "column 3");
                Check(loc2, "LOC2", zh ? "过短" : "too short");
                Check(missing, zh ? "Mod 清单列出的文件不存在" : "Mod manifest does not exist", zh ? "首领" : "bosses");
                Check(absent, zh ? "找不到资源目录" : "Content folder not found", zh ? "来源" : "Sources");
                Assert(EditorLanguageSettings.Load(settings, out var reason) == "system" &&
                       reason == EditorText.Get("Language_InvalidPreference"), "The startup log must localize invalid language settings.");
                using (File.Open(csv, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    try
                    {
                        ProfileCatalogContentFingerprint.HashFile(csv);
                        throw new InvalidOperationException("A locked file must fail the resource check.");
                    }
                    catch (IOException locked)
                    {
                        Assert(locked.InnerException is IOException &&
                               EditorText.StatusError(locked) == EditorText.Format("Resource_FileInUsePath", csv) &&
                               EditorText.ReadError(locked.InnerException) == EditorText.Get("Resource_FileInUse"),
                            "The status must keep the locked file's path and the log must retain the original error.");
                    }
                }
                var jsonError = new System.Text.Json.JsonException("Bad JSON", "$", 1, 2);
                var detailed = EditorText.Format("Resource_ReadFailed", "town.events.json", EditorText.ReadError(jsonError));
                var wrapped = new System.Text.Json.JsonException(detailed, "$", 1, 2, jsonError);
                Assert(EditorText.StatusError(wrapped) == detailed && detailed.Contains("town.events.json", StringComparison.Ordinal),
                    "A resource error that already includes the file and position must keep both.");
                var item = items.Items.Single(i => i.ItemId == "test_unused");
                Assert(item.ReferenceStatus == QuantityItemReferenceStatus.AnalysisIncomplete && !item.IsHiddenByDefault,
                    "The language must not change the impact of an unreadable curio on item references.");
                if (cachedItems is not null && cachedNames is not null)
                {
                    var refresh = new CatalogDiagnosticBatch();
                    refresh.Add("Items", cachedItems, cachedItems);
                    refresh.Add("Quest board", [.. cachedNames, .. names.Issues], cachedNames);
                    var appended = refresh.Drain();
                    Assert(appended.Count(e => e.FileMessage.Contains(xml, StringComparison.OrdinalIgnoreCase)) == 1 &&
                           appended.Any(e => e.FileMessage.Contains("line 2, column 3", StringComparison.Ordinal)) &&
                           appended.All(e => !e.FileMessage.Contains(csv, StringComparison.OrdinalIgnoreCase) &&
                               !e.FileMessage.Contains("第 2 行", StringComparison.Ordinal)),
                        "Cached warnings must not be reissued in the previous language or obscure fresh diagnostics.");
                }
                cachedItems = items.Issues;
                cachedNames = names.Issues;
            }
        }
        finally
        {
            EditorText.Initialize(original.Name, system);
            CultureInfo.CurrentUICulture = ui;
            CultureInfo.DefaultThreadCurrentUICulture = defaultUi;
        }
        Console.WriteLine("PASS: bilingual curio, XML and LOC2 log messages and unchanged reference classification.");
    }

    private static void VerifyDependencyWarningGroups()
    {
        const string path = @"E:\mods\Faust\trinkets\items.json";
        const string other = @"E:\mods\faust\trinkets\items.json";
        const string reason = "Failed to read trinket Buff definitions 'broken.buffs.json': invalid JSON";
        static string Buff(string file, string id) =>
            CatalogIssueCode.TrinketDependency(CatalogIssueCode.TrinketBuff, file, id);
        var common = Enumerable.Range(0, 1475).Select(i => Buff(path, $"id_{i}"))
            .Append(Buff(path, "Faust")).Append(Buff(path, "faust")).Append(Buff(other, "Faust")).ToArray();
        var batch = new CatalogDiagnosticBatch();
        batch.Add("Board", [.. common, common[0], reason, CatalogIssueCode.QuestTrinket + "reward_one",
            CatalogIssueCode.QuestTrinket + "reward_two"]);
        batch.Add("Trinkets", [.. Enumerable.Reverse(common), reason, Buff(path, "lancer_father's_ring"),
            CatalogIssueCode.TrinketDependency(CatalogIssueCode.TrinketHero, path, "Faust")]);
        batch.Add("Heroes", [CatalogIssueCode.CampingSkills + "Faust", CatalogIssueCode.CampingSkills + "faust",
            "Unrelated level restriction."]);
        var previous = EditorText.Culture.Name;
        try
        {
            foreach (var language in new[] { "zh-CN", "en" })
            {
                EditorText.Initialize(language, EditorText.SystemCulture);
                var entries = batch.Summarize();
                Assert(entries.Count == 7 && entries.All(e => e.Level == DiagnosticLogLevel.Warning &&
                       !e.FileMessage.Contains("[DDSE:")) && entries.Any(e => e.Message.Contains(reason)) &&
                       entries.Any(e => e.Message.Contains("Unrelated level restriction.")),
                    "Only like dependencies in the same reporting scope should be grouped. Keep the actual failures.");
                var buffs = entries.Single(e => e.Message.Contains(EditorText.Format("CatalogLogDiagnostics_TrinketBuffs", common.Length)));
                Assert(buffs.Message.Contains("Trinkets") && buffs.Message.Contains("Board") &&
                       !buffs.Message.Contains(path) && !buffs.Message.Contains("id_") &&
                       buffs.FileDetails!.Split(Environment.NewLine).Length == 2 &&
                       buffs.FileDetails.Contains(path + " · Faust" + EditorText.Get("Text_ListSeparator") + "faust") &&
                       buffs.FileDetails.Contains(other + " · Faust") && buffs.FileDetails.Contains("id_1474"),
                    "Keep exact paths, case-sensitive IDs and both reporting modules without printing the list in the UI.");
                Assert(entries.Any(e => e.Message.Contains("lancer_father's_ring") && !e.Message.Contains("Board")) &&
                       entries.Any(e => e.Message.Contains(EditorText.Format("CatalogLogDiagnostics_TrinketHero", "Faust", path))) &&
                       entries.Any(e => e.Message.Contains(EditorText.Format("CatalogLogDiagnostics_CampingSkills", 2)) &&
                           e.FileDetails!.Contains("Faust") && e.FileDetails.Contains("faust")) &&
                       entries.Any(e => e.Message.Contains(EditorText.Format("CatalogLogDiagnostics_QuestTrinkets", 2)) &&
                           e.FileDetails!.Contains("reward_one") && e.FileDetails.Contains("reward_two")),
                    "Keep hero requirements, camping restrictions and reward IDs separate in both languages.");
            }
            var expected = batch.Summarize();
            var log = CrashDiagnostics.LogFilePath;
            var start = File.Exists(log) ? File.ReadAllText(log).Length : 0;
            CrashDiagnostics.RecordCatalogDiagnostics(batch);
            CrashDiagnostics.RecordCatalogDiagnostics(batch);
            var written = File.ReadAllText(log)[start..];
            Assert(written.Split("Details: ").Length == expected.Count + 1 &&
                   expected.All(entry => written.Contains("Details: " + entry.FileMessage + Environment.NewLine)),
                "The desktop log must write each warning exactly once with the full ID list, including on cleanup.");
        }
        finally { EditorText.Initialize(previous, EditorText.SystemCulture); }
    }

    private static void VerifyFileIssueLogGrouping()
    {
        const string path = @"E:\fixture\monsters\missing (variant).art.darkest";
        const string unreadable = @"E:\fixture\monsters\locked.art.darkest";
        const string mash = @"E:\fixture\dungeons\cove\cove.2.mash.darkest";
        var missing = $"Actor discovery file listed by Mod is missing: {path}";
        static string Quantity(string file, string reason) => CatalogIssueCode.FileReadIssue(file,
            EditorText.Format("ItemUsage_FileRead", file, reason));
        var quantity = Quantity(path.ToLowerInvariant(), "文件未找到");
        var boss = CatalogIssueCode.FileReadIssue(path, EditorText.Format("Encounter_BossRead", path, "文件未找到"));
        var slot = CatalogIssueCode.FormatEncounterSlots(mash, 7, 3);
        var raw = new[] { missing, quantity, boss, slot };
        var before = raw.ToArray();
        var logs = CatalogLogDiagnostics.Summarize([
            ("物品", raw),
            ("战斗遭遇", new[] { boss, slot, CatalogIssueCode.FormatEncounterSlots(mash.ToLowerInvariant(), 7, 4),
                Quantity(unreadable, "访问被拒绝"), Quantity(unreadable, "文件正被占用"),
                CatalogIssueCode.EncounterSlots + "malformed" })
        ]);
        var access = logs.Single(entry => entry.Message.Contains("Mod 清单列出的文件不存在", StringComparison.Ordinal));
        var slots = logs.Single(entry => entry.Level == DiagnosticLogLevel.Information);
        Assert(logs.Count == 5 && access.Level == DiagnosticLogLevel.Warning &&
               access.Message.Contains(path, StringComparison.OrdinalIgnoreCase) &&
               access.Message.Contains("物品引用文件", StringComparison.Ordinal) &&
               access.Message.Contains("首领", StringComparison.Ordinal) &&
               access.Message.Contains("文件未找到", StringComparison.Ordinal) &&
               !access.Message.Contains("listed by", StringComparison.Ordinal) &&
               !access.Message.Contains("[DDSE:", StringComparison.Ordinal) &&
               access.Message.Contains("物品", StringComparison.Ordinal) &&
               access.Message.Contains("战斗遭遇", StringComparison.Ordinal) && raw.SequenceEqual(before),
            "A missing file and dependent failures must be grouped across modules/case variants while retaining every reason and original issue.");
        Assert(slots.Message.Contains("涉及记录 2 条", StringComparison.Ordinal) &&
               slots.Message.Contains("7/3, 7/4", StringComparison.Ordinal) &&
               slots.Message.Contains("后续项未作为怪物槽位读取", StringComparison.Ordinal) &&
               logs.Count(entry => entry.Message.Contains(unreadable, StringComparison.Ordinal)) == 2 &&
               logs.Any(entry => entry.Level == DiagnosticLogLevel.Warning &&
                   entry.Message.Contains(CatalogIssueCode.EncounterSlots + "malformed", StringComparison.Ordinal)),
            "Slot notices must retain distinct logical records, and unconfirmed read failures or malformed diagnostics must not disappear into a missing-file group.");
        var fresh = CatalogLogDiagnostics.Summarize([("战斗遭遇", new[] { boss })]);
        Assert(fresh.Count == 1 && fresh[0].Message.Contains("首领", StringComparison.Ordinal) &&
               fresh[0].Message.Contains(path, StringComparison.Ordinal) &&
               !fresh[0].Message.Contains("[DDSE:", StringComparison.Ordinal) &&
               !fresh[0].Message.Contains("Mod 清单列出的文件不存在", StringComparison.Ordinal),
            "Missing-file evidence from a prior summary must not leak into a later load.");
        Console.WriteLine("PASS: file-scoped diagnostic grouping, preserved reasons and informational slot notices.");
    }

    private static void VerifyEncounterLocationRanges()
    {
        const string path = @"E:\fixture\dungeons\carnival\conditional.mash.darkest";
        (int Line, int Record)[] locations = Enumerable.Range(1, 510).Select(line => (Line: line, Record: line - 1))
            .Concat([(512, 510), (512, 511), (514, 513), (515, 514), (516, 516)]).ToArray();
        var issues = locations.AsEnumerable().Reverse().Select(location =>
            CatalogIssueCode.FormatEncounterSlots(path, location.Line, location.Record)).ToArray();
        var entry = CatalogLogDiagnostics.Summarize([
            ("战斗遭遇", issues), ("物品", new[] { issues[0] })
        ]).Single();
        Assert(entry.Level == DiagnosticLogLevel.Information && entry.Message.Length < 400 &&
               entry.Message.Contains("涉及记录 515 条", StringComparison.Ordinal) &&
               entry.Message.Contains("1/0–510/509, 512/510, 512/511, 514/513–515/514, 516/516", StringComparison.Ordinal),
            "Large encounter logs must compact consecutive line/record pairs without losing gaps, same-line records, or distinct positions.");
        Console.WriteLine("PASS: lossless encounter location ranges with gaps, same-line records and cross-module duplicates.");
    }

    private static void VerifyLocalizationLogEvidence(ActiveContentSnapshot content, string runRoot)
    {
        const string key = "hero_class_name_log_probe";
        const string secondKey = "hero_class_name_log_probe_second";
        var root = Path.Combine(runRoot, "logging-localization");
        var localization = Path.Combine(root, "localization");
        Directory.CreateDirectory(localization);
        var xml = Path.Combine(localization, "bad.string_table.xml");
        var binary = Path.Combine(localization, "valid_english.loc2");
        File.WriteAllText(xml, "<root>", new UTF8Encoding(false));
        WriteLoc2(binary, new Dictionary<string, string> { [key] = "Compiled name", [secondKey] = "Second compiled name" });
        WriteFixtureManifest(root);
        var isolated = content with { Sources = [new ActiveContentSource("local:logging", "logging", "local", root, 0)] };
        var originalHash = ComputeSha256(binary);
        var read = ReadLocalizationProbe(isolated, [key, secondKey]);
        var issue = read.Issues.Single(value => value.StartsWith("Failed to read localization", StringComparison.Ordinal));
        Assert(read.Names[key].English == "Compiled name" && read.Names[secondKey].English == "Second compiled name" &&
               issue.Contains("文件数：LOC=0，LOC2=1", StringComparison.Ordinal) &&
               !issue.Contains(binary, StringComparison.Ordinal) &&
               issue.Contains("本次名称读取命中的同源编译表", StringComparison.Ordinal) &&
               issue.Contains("不保证补全全部名称", StringComparison.Ordinal) && ComputeSha256(binary) == originalHash,
            "Localization evidence counts same-source files, not matching entries, without claiming complete replacement or mutating the table.");
        var grouped = CatalogLogDiagnostics.Summarize([("名称", new[] { issue }),
            ("姓名", new[] { $"Failed to read hero names '{xml}': " + issue.Split("': ", 2)[1].Split('\n')[0] })]);
        Assert(grouped.Count == 1 && grouped[0].Message.Contains("LOC=0，LOC2=1", StringComparison.Ordinal),
            "Adding compiler evidence must not prevent file-and-reason deduplication against the XML-only hero-name reader.");
        var unmatched = ReadLocalizationProbe(isolated, ["unmatched_name"]);
        var unmatchedIssue = unmatched.Issues.Single(value => value.StartsWith("Failed to read localization", StringComparison.Ordinal));
        var differentScopes = CatalogLogDiagnostics.Summarize([
            ("人物", new[] { issue }),
            ("物品", new[] { unmatchedIssue })
        ]);
        Assert(differentScopes.Count == 1 && differentScopes[0].Message.Contains("读取范围[人物]", StringComparison.Ordinal) &&
               differentScopes[0].Message.Contains("读取范围[物品]", StringComparison.Ordinal),
            "Different requested-key scopes must label their compiled-evidence results instead of presenting contradictory unscoped availability claims.");

        File.WriteAllText(Path.Combine(root, "modfiles.txt"), "localization/bad.string_table.xml 7\n", new UTF8Encoding(false));
        var unlisted = ReadLocalizationProbe(isolated, [key]);
        Assert(unlisted.Names[key] == BilingualContentName.Empty &&
               unlisted.Issues.Any(value => value.Contains("本次请求未命中同源编译表", StringComparison.Ordinal)) &&
               unlisted.Issues.All(value => !value.Contains("本次名称读取命中的同源编译表", StringComparison.Ordinal)),
            "An installed but unlisted binary must not be reported as available translation evidence or be loaded for logging.");
    }

    private static void VerifyAppliedEditLogContracts(SaveProfile profile)
    {
        var item = new QuantityItemDefinition("supply", "torch", QuantityItemStorageKind.RaidInventory, 8, true, 2, "base", "fixture", false, ["base"]);
        var quantity = new PreparedQuantityItemEdit("quantity-op", profile, [new(item,
            new QuantityItemMutationPreview("torch", QuantityItemStorageKind.RaidInventory, 2, 10, 1, false) { ResultingMatchingEntries = 2 })],
            null!, "", "", "", "", "", "before", "after", false, DateTime.UtcNow);
        var trinket = new TrinketDefinition("trinket_probe", "common", null, null, "base", "fixture", false, [], false, ["base"]);
        var trinketEdit = new PreparedTrinketEdit("trinket-op", profile, [new(trinket,
            new TrinketMutationPreview("trinket_probe", 2, 3, 5, 1, 3, null, 100))],
            null!, null!, null!, "", "", "", "", "", "before", "after", false, DateTime.UtcNow);
        var heroEdit = new PreparedStagecoachHeroEdit("hero-op", profile, [new(
            new StagecoachHeroCandidatePreview("Test", "hero_probe", 4, 100, 4, 4, 24, 0, [], [], [], [], [], []),
            new StagecoachHeroMutationPreview(9, "hero_probe", 100, 4, 4, 10, 2, 3, 9, 10, 20) { TargetPool = StagecoachRecruitPool.Shard })],
            null!, "", null!, null!, null!, DateTime.UtcNow);
        var quantityLog = SaveEditLogFormatter.Describe(quantity);
        var trinketLog = SaveEditLogFormatter.Describe(trinketEdit);
        var heroLog = SaveEditLogFormatter.Describe(heroEdit);
        Assert(quantityLog.Contains("supply/torch", StringComparison.Ordinal) && quantityLog.Contains("副本背包", StringComparison.Ordinal) &&
               quantityLog.Contains("数量=2 → 10", StringComparison.Ordinal) && quantityLog.Contains("占用条目=1 → 2", StringComparison.Ordinal) &&
               trinketLog.Contains("仓库数量=3 → 5", StringComparison.Ordinal) && heroLog.Contains("目标=碎片马车", StringComparison.Ordinal) &&
               heroLog.Contains("GUID=9", StringComparison.Ordinal) && heroLog.Contains("候选人数=2 → 3", StringComparison.Ordinal) &&
               new[] { quantityLog, trinketLog, heroLog }.All(value => value.Contains(profile.ProfileDirectory, StringComparison.Ordinal) &&
                   value.Contains(profile.ProfileId, StringComparison.Ordinal) && value.Contains("操作编号=", StringComparison.Ordinal)),
            "Applied edit logs must independently identify profile, operation, item/hero target, and the confirmed before/after quantities or recruit pool.");
        var batches = new[]
        {
            SaveEditLogFormatter.Describe(quantity with { Changes = [quantity.Changes[0], quantity.Changes[0]] }),
            SaveEditLogFormatter.Describe(trinketEdit with { Changes = [trinketEdit.Changes[0], trinketEdit.Changes[0]] }),
            SaveEditLogFormatter.Describe(heroEdit with { Changes = [heroEdit.Changes[0], heroEdit.Changes[0]] })
        };
        Assert(batches.All(text => text.Contains(profile.ProfileDirectory + "；操作=") &&
            text.Contains(Environment.NewLine + "操作=")),
            "Batch logs must separate the save path from the first operation and start each additional row with the operation.");
    }

    private static void VerifyBattleMapLogContracts(BattleMapSnapshot snapshot)
    {
        var tracker = new BattleMapLogTracker();
        var first = tracker.Observe(snapshot with { Issues = ["probe warning"] });
        Assert(first.Any(entry => entry.Message.StartsWith("战斗地图初始快照", StringComparison.Ordinal)) &&
               first.Single(entry => entry.Level == DiagnosticLogLevel.Trace).Message.Contains(snapshot.MapSha256, StringComparison.Ordinal) &&
               first.Count(entry => entry.Level == DiagnosticLogLevel.Warning) == 1,
            "The first map log must describe context and retain both source hashes and initial warnings.");
        Assert(tracker.Observe(snapshot with { Issues = ["probe warning"], ReadAtUtc = DateTime.UtcNow }).Count == 0,
            "An identical source pair must not emit another full snapshot or repeat the same warning.");
        var sameMap = tracker.Observe(snapshot with { RaidSha256 = "changed-raid", Issues = ["probe warning"] });
        Assert(sameMap.Count == 2 && sameMap[0].Message.Contains("其他存档字段可能变化", StringComparison.Ordinal) &&
               sameMap[1].Message.Contains("changed-raid", StringComparison.Ordinal),
            "A new raid hash with unchanged displayed map state must remain traceable without claiming the save itself is unchanged.");
        var moved = snapshot with { RaidSha256 = "moved", PartyTileIndex = (snapshot.PartyTileIndex ?? 0) + 1, InBattle = !snapshot.InBattle, Issues = [] };
        var movement = tracker.Observe(moved);
        Assert(movement[0].Message.Contains("队伍位置", StringComparison.Ordinal) && movement[0].Message.Contains("战斗状态", StringComparison.Ordinal) &&
               movement[0].Message.Contains("警告已消失", StringComparison.Ordinal),
            "Map delta logs must distinguish movement, battle-state changes, and cleared warnings.");
        var mapChange = tracker.Observe(moved with
        {
            MapSha256 = "new-map",
            Areas = moved.Areas.Reverse().Select(area =>
                area with { RawKnowledge = area.RawKnowledge + 1 }).ToArray()
        });
        Assert(mapChange[0].Message.Contains("地图结构/格子状态变化", StringComparison.Ordinal),
            "Changed map knowledge must be reported even when the party has not moved.");
        Assert(tracker.Observe(moved with { ProfileDirectory = snapshot.ProfileDirectory + "_other" })[0].Message.StartsWith("战斗地图初始快照", StringComparison.Ordinal),
            "Switching profiles must start a fresh diagnostic context.");
        tracker.Reset();
        Assert(tracker.Observe(snapshot)[0].Message.StartsWith("战斗地图初始快照", StringComparison.Ordinal),
            "Explicit catalog invalidation must reset only the diagnostic baseline.");
        tracker.Reset();
        var nested = snapshot with
        {
            MapSavePath = Path.Combine(snapshot.ProfileDirectory, "raid_A", "persist.map.json"),
            RaidSavePath = Path.Combine(snapshot.ProfileDirectory, "raid_A", "persist.raid.json")
        };
        var nestedLog = tracker.Observe(nested);
        Assert(nestedLog[0].Message.Contains(nested.MapSavePath, StringComparison.Ordinal) &&
            nestedLog[0].Message.Contains(nested.RaidSavePath, StringComparison.Ordinal),
            "Normal information logs must identify the actual expedition files.");
        var switched = nested with
        {
            MapSavePath = Path.Combine(snapshot.ProfileDirectory, "raid_B", "persist.map.json"),
            RaidSavePath = Path.Combine(snapshot.ProfileDirectory, "raid_B", "persist.raid.json")
        };
        var switchLog = tracker.Observe(switched);
        Assert(switchLog.Count >= 2 && switchLog[0].Message.StartsWith("战斗地图初始快照", StringComparison.Ordinal) &&
            switchLog[0].Message.Contains(switched.MapSavePath, StringComparison.Ordinal) && tracker.Observe(switched).Count == 0,
            "A byte-identical expedition in another directory must start a new log context exactly once.");
    }
}
