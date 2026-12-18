internal static partial class ContractSuite
{
    public static async Task RunCatalogDiagnosticsOnlyAsync(string repositoryRoot)
    {
        var fixture = BuildContractFixture(repositoryRoot);
        var profile = WriteBattleSafetyProfile(Path.Combine(fixture.RunRoot, "diagnostic-profile"));
        var gamePath = Path.Combine(profile.ProfileDirectory, "persist.game.json");
        var content = ActiveContentResolver.ResolveDecoded(profile, fixture.GameRoot, null, null,
            fixture.RunRoot, gamePath, ComputeSha256(gamePath));
        RunLoggingUiContracts(repositoryRoot);
        // The inventory cases exercise enabled versus disabled DLC paths;
        // this focused logging profile otherwise has no enabled DLC.
        const string inventoryDlc = "dlc/100_feature_pack/features/enabled_feature";
        RunContentInventoryContracts(content with
        {
            Sources = content.Sources.Append(new ActiveContentSource("inventory-dlc", "Inventory DLC", "dlc-feature",
                Path.Combine(fixture.GameRoot, inventoryDlc), 1) { VirtualPathPrefix = inventoryDlc }).ToArray()
        }, fixture, repositoryRoot);
        RunLoggingContracts(content, fixture.RunRoot);
        var snapshot = await new BattleMapSnapshotReader(fixture.Codec).LoadAsync(profile.ProfileDirectory);
        VerifyEncounterDiagnosticContracts(content, snapshot, fixture.RunRoot);
        await RunEncounterRecordContractsAsync(fixture.RunRoot, fixture.Codec);
        Console.WriteLine($"Artifacts: {fixture.RunRoot}");
    }

    private static void RunLoggingUiContracts(string repositoryRoot)
    {
        var appRoot = Path.Combine(repositoryRoot, "src", "DarkestDungeonSaveEditor.App");
        var app = File.ReadAllText(Path.Combine(appRoot, "App.xaml.cs"));
        var loading = File.ReadAllText(Path.Combine(appRoot, "MainWindow.CatalogLoading.cs"));
        var sync = File.ReadAllText(Path.Combine(appRoot, "MainWindow.ProfileSync.cs"));
        var workflow = File.ReadAllText(Path.Combine(appRoot, "MainWindow.EditWorkflow.cs"));
        var maps = File.ReadAllText(Path.Combine(appRoot, "MainWindow.BattleMapIntegration.cs"));
        var state = File.ReadAllText(Path.Combine(appRoot, "MainWindow.State.cs"));
        var discovery = File.ReadAllText(Path.Combine(appRoot, "MainWindow.Discovery.cs"));
        var interaction = File.ReadAllText(Path.Combine(appRoot, "MainWindow.CatalogInteraction.cs"));
        var inventory = File.ReadAllText(Path.Combine(appRoot, "MainWindow.CatalogDiagnostics.cs"));
        var battleLoading = File.ReadAllText(Path.Combine(appRoot, "BattleMapView.ProfileLifecycle.cs"));
        Assert(app.Contains("RuntimeLogIdentity.Describe(typeof(App).Assembly)", StringComparison.Ordinal) &&
               app.Contains("Level: {level}", StringComparison.Ordinal) &&
               loading.Contains("diagnosticBatch.Summarize()", StringComparison.Ordinal) &&
               loading.Contains("CatalogLogDiagnostics.FormatSourceCounts(activeContent)", StringComparison.Ordinal) &&
               loading.Contains("CrashDiagnostics.RecordCatalogDiagnostics(diagnosticBatch)", StringComparison.Ordinal) &&
               maps.Contains("_battleMapLogTracker.Observe(snapshot)", StringComparison.Ordinal) &&
               maps.Contains("BattleMap: snapshot diagnostics", StringComparison.Ordinal) &&
               state.Contains("_battleMapLogTracker.Reset()", StringComparison.Ordinal),
            "App logging must wire build identity, diagnostic levels, grouped catalog counts and guarded per-window map-delta tracking.");
        var write = workflow.IndexOf("await Task.Run(WriteFilesAsync)", StringComparison.Ordinal);
        var committed = workflow.IndexOf("committed = true", StringComparison.Ordinal);
        var success = workflow.IndexOf("AppendStatusSafely(EditorText.Format(\"MainWindow_EditWorkflow_061\"", StringComparison.Ordinal);
        var queueRefresh = workflow.IndexOf("_completedCommit = written.Commit", StringComparison.Ordinal);
        Assert(write >= 0 && write < committed && committed < success && success < queueRefresh &&
               workflow.Contains("SaveEditLogFormatter.Describe(_preparedQuantityItemEdit!)", StringComparison.Ordinal) &&
               workflow.Contains("SaveEditLogFormatter.Describe(_preparedTrinketEdit!)", StringComparison.Ordinal) &&
               workflow.Contains("SaveEditLogFormatter.Describe(_preparedHeroEdit!, _preparedHeroCandidatePreview)", StringComparison.Ordinal) &&
               workflow.Contains("committed ? EditorText.Get(\"MainWindow_EditWorkflow_064\") : EditorText.Get(\"MainWindow_EditWorkflow_065\")", StringComparison.Ordinal),
            "Successful commit details must be captured before fallible UI refresh, and post-commit UI failures must not be mislabeled as failed writes.");
        Assert(maps.Contains("CrashDiagnostics.RecordStatus(message, level)", StringComparison.Ordinal) &&
               maps.Contains("AppendStatus(message, level: level)", StringComparison.Ordinal) &&
               workflow.Contains("CrashDiagnostics.RecordException(\"Save edit: preview\", ex,", StringComparison.Ordinal) &&
               workflow.Contains("\"Save edit: preview failure status\", DiagnosticLogLevel.Error", StringComparison.Ordinal) &&
               workflow.Contains("\"Save edit: failure diagnostics\", DiagnosticLogLevel.Error", StringComparison.Ordinal) &&
               loading.Contains("\"LoadCatalog failure status\", DiagnosticLogLevel.Error", StringComparison.Ordinal) &&
               loading.Contains("\"LoadCatalog cleanup status\", DiagnosticLogLevel.Error", StringComparison.Ordinal) &&
               discovery.Contains("CrashDiagnostics.RecordException(\"Discover: handled exception\", ex)", StringComparison.Ordinal) &&
               discovery.Contains("\"Discover: failure status\", DiagnosticLogLevel.Error", StringComparison.Ordinal) &&
               interaction.Contains("CrashDiagnostics.RecordException(\"Initial quirks: selection dialog\", ex)", StringComparison.Ordinal) &&
               interaction.Contains("\"Initial quirks: failure status\", DiagnosticLogLevel.Error", StringComparison.Ordinal),
            "Status helpers must preserve explicit severity, and handled discovery, preview, dialog, load and commit failures must retain error summaries and exceptions.");
        foreach (var prefix in new[] { "MainWindow_EditWorkflow_009", "MainWindow_EditWorkflow_022", "MainWindow_EditWorkflow_024", "MainWindow_EditWorkflow_040" })
        {
            Assert(workflow.Split('\n').Any(line => line.Contains(prefix, StringComparison.Ordinal) &&
                       line.Contains("level: DiagnosticLogLevel.Warning", StringComparison.Ordinal)),
                $"Preview advisory '{prefix}' must remain visible when filtering diagnostic warnings.");
        }
        Assert(inventory.Contains("ContentFileInventory.FormatLogDetails(inventory)", StringComparison.Ordinal) &&
               inventory.Contains("CrashDiagnostics.RecordStatus(entry.Message, entry.Level)", StringComparison.Ordinal),
            "Inventory must persist each structured entry's severity instead of inferring it from translated message text.");
        Assert(app.Contains("Lazy<SessionLogFile>", StringComparison.Ordinal) &&
               app.Contains("SessionLog.Value.Append(builder.ToString())", StringComparison.Ordinal) &&
               !app.Contains("app-{DateTime.Now:yyyyMMdd}.log", StringComparison.Ordinal) &&
               app.Contains("EditorText.Format(\"App_001\", CrashDiagnostics.LogFilePath)", StringComparison.Ordinal),
            "The application must create one lazy session writer, reuse it for all entries and identify the current file at startup rather than choosing a daily file per write.");
        Assert(loading.Contains("_loadingDiagnostics = diagnosticBatch", StringComparison.Ordinal) &&
               sync.Contains("contentChanged, token, build, _loadingDiagnostics)", StringComparison.Ordinal) &&
               sync.Contains("diagnosticBatch.Capture(EditorText.Get(\"MainWindow_CatalogLoading_008\")", StringComparison.Ordinal) &&
               sync.Contains("diagnosticBatch.Capture(EditorText.Get(\"MainWindow_CatalogLoading_009\")", StringComparison.Ordinal) &&
               sync.Contains("diagnosticBatch.CaptureAsync(EditorText.Get(\"MainWindow_CatalogLoading_010\")", StringComparison.Ordinal) &&
               loading.Replace("\r\n", "\n", StringComparison.Ordinal).Contains("finally\n        {\n            // Flush partial results", StringComparison.Ordinal) &&
               battleLoading.Contains("diagnosticBatch.Add(EditorText.Get(\"BattleMapView_Commands_032\"), encounters.Issues)", StringComparison.Ordinal) &&
               battleLoading.Contains("diagnosticBatch.Add(EditorText.Get(\"BattleMapView_ProfileLifecycle_015\"), attachments.Issues)", StringComparison.Ordinal) &&
               battleLoading.Contains("if (ownsDiagnosticBatch)", StringComparison.Ordinal) &&
               app.Contains("foreach (var entry in batch.Drain())", StringComparison.Ordinal) &&
               app.Contains("RecordException(\"Catalog diagnostics: flush\", ex)", StringComparison.Ordinal),
            "Main and battle loads must share one diagnostic batch, flush partial results on exit, and give standalone battle loads their own guarded flush.");
        Assert(battleLoading.Contains("BattleMapView_ProfileLifecycle_009", StringComparison.Ordinal) &&
               battleLoading.Contains("BattleMapView_ProfileLifecycle_013", StringComparison.Ordinal) &&
               !battleLoading.Contains("当前可写 hall", StringComparison.Ordinal),
            "Encounter counts must explicitly distinguish direct indexes from Bridge candidates, not claim all writing is unavailable when direct indexes are zero.");
    }

    private static void RunLoggingContracts(ActiveContentSnapshot content, string runRoot)
    {
        const string path = @"E:\fixture\localization\bad.string_table.xml";
        const string reason = "Invalid XML at line 5.";
        var raw = new[] { $"Failed to read localization '{path}': {reason}",
            "Enabled content directory appears more than once and was scanned once: E:\\fixture" };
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
            Issues = ["Enabled Workshop item is not installed: 123", "Enabled local Mod title is ambiguous and was not scanned: two", "Enabled content directory appears more than once and was scanned once: E:\\fixture"]
        });
        Assert(counts.Contains("存档启用记录 4 条（已解析 4，格式无效 0）；已定位 Mod 来源 1 个；无法定位/识别记录 2 条；重复来源合并 1 条", StringComparison.Ordinal) &&
               counts.Contains("活动来源共 2 个（含本体、模式和 DLC）", StringComparison.Ordinal),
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
        Assert(malformedCounts.Contains("存档启用记录 3 条（已解析 1，格式无效 2）", StringComparison.Ordinal) &&
               malformedCounts.Contains("无法定位/识别记录 0 条", StringComparison.Ordinal),
            "Malformed and incomplete stored records must be counted explicitly without relabeling them as missing installed Mods or changing the resolver.");
        var missing = CatalogLogDiagnostics.Summarize([("来源", new[] { "Enabled Workshop item is not installed: 123" })]).Single();
        Assert(missing.Level == DiagnosticLogLevel.Warning && missing.Message.Contains("其余来源继续加载", StringComparison.Ordinal),
            "An uninstalled enabled source must be a scoped warning, not a whole-load failure.");
        var identity = RuntimeLogIdentity.Describe(typeof(ContractSuite).Assembly);
        Assert(identity.Contains(typeof(ContractSuite).Assembly.ManifestModule.ModuleVersionId.ToString("D"), StringComparison.Ordinal) &&
               identity.Contains(typeof(RuntimeLogIdentity).Assembly.ManifestModule.ModuleVersionId.ToString("D"), StringComparison.Ordinal) &&
               identity.Contains(typeof(ContractSuite).Assembly.Location, StringComparison.Ordinal) && identity.Contains("版本=", StringComparison.Ordinal),
            "Startup identity must distinguish the executable assembly and Core builds even when their public version is unchanged.");

        VerifyLocalizationLogEvidence(content, runRoot);
        VerifyAppliedEditLogContracts(content.Profile);
        VerifySessionLogContracts(runRoot);
        VerifyCatalogDiagnosticBatchContracts();
        VerifyFileIssueLogGrouping();
        VerifyEncounterLocationRanges();
    }

    private static void VerifyFileIssueLogGrouping()
    {
        const string path = @"E:\fixture\monsters\missing (variant).art.darkest";
        const string unreadable = @"E:\fixture\monsters\locked.art.darkest";
        const string mash = @"E:\fixture\dungeons\cove\cove.2.mash.darkest";
        var missing = $"Actor discovery file listed by Mod is missing: {path}";
        var quantity = $"Failed to read quantity-item reference file '{path.ToLowerInvariant()}': not found";
        var boss = $"Monster definition could not be read for boss classification: {path} (not found)";
        var slot = CatalogIssueCode.FormatEncounterSlots(mash, 7, 3);
        var raw = new[] { missing, quantity, boss, slot };
        var before = raw.ToArray();
        var logs = CatalogLogDiagnostics.Summarize([
            ("物品", raw),
            ("战斗遭遇", new[] { boss, slot, CatalogIssueCode.FormatEncounterSlots(mash.ToLowerInvariant(), 7, 4),
                $"Failed to read quantity-item reference file '{unreadable}': permission denied",
                $"Failed to read quantity-item reference file '{unreadable}': sharing violation",
                CatalogIssueCode.EncounterSlots + "malformed" })
        ]);
        var access = logs.Single(entry => entry.Message.Contains("Mod 清单列出的文件不存在", StringComparison.Ordinal));
        var slots = logs.Single(entry => entry.Level == DiagnosticLogLevel.Information);
        Assert(logs.Count == 5 && access.Level == DiagnosticLogLevel.Warning &&
               access.Message.Contains(missing, StringComparison.Ordinal) &&
               access.Message.Contains(quantity, StringComparison.Ordinal) &&
               access.Message.Contains(boss, StringComparison.Ordinal) &&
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
        Assert(fresh.Count == 1 && fresh[0].Message.Contains(boss, StringComparison.Ordinal) &&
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
        var quantity = new PreparedQuantityItemEdit("quantity-op", profile, item,
            new QuantityItemMutationPreview("torch", QuantityItemStorageKind.RaidInventory, 2, 10, 1, false) { ResultingMatchingEntries = 2 },
            null!, "", "", "", "", "", "before", "after", false, DateTime.UtcNow);
        var trinket = new TrinketDefinition("trinket_probe", "common", null, null, "base", "fixture", false, [], false, ["base"]);
        var trinketEdit = new PreparedTrinketEdit("trinket-op", profile, trinket,
            new TrinketMutationPreview("trinket_probe", 2, 3, 5, 1, 3, null, 100),
            null!, null!, null!, "", "", "", "", "", "before", "after", false, DateTime.UtcNow);
        var heroEdit = new PreparedStagecoachHeroEdit("hero-op", profile,
            new StagecoachHeroMutationPreview(9, "hero_probe", 100, 4, 4, 10, 2, 3, 9, 10, 20) { TargetPool = StagecoachRecruitPool.Shard },
            null!, "", null!, null!, null!, DateTime.UtcNow);
        var quantityLog = SaveEditLogFormatter.Describe(quantity);
        var trinketLog = SaveEditLogFormatter.Describe(trinketEdit);
        var heroLog = SaveEditLogFormatter.Describe(heroEdit, null);
        Assert(quantityLog.Contains("supply/torch", StringComparison.Ordinal) && quantityLog.Contains("副本背包", StringComparison.Ordinal) &&
               quantityLog.Contains("数量=2 → 10", StringComparison.Ordinal) && quantityLog.Contains("占用条目=1 → 2", StringComparison.Ordinal) &&
               trinketLog.Contains("仓库数量=3 → 5", StringComparison.Ordinal) && heroLog.Contains("目标=碎片马车", StringComparison.Ordinal) &&
               heroLog.Contains("GUID=9", StringComparison.Ordinal) && heroLog.Contains("候选人数=2 → 3", StringComparison.Ordinal) &&
               new[] { quantityLog, trinketLog, heroLog }.All(value => value.Contains(profile.ProfileDirectory, StringComparison.Ordinal) &&
                   value.Contains(profile.ProfileId, StringComparison.Ordinal) && value.Contains("操作编号=", StringComparison.Ordinal)),
            "Applied edit logs must independently identify profile, operation, item/hero target, and the confirmed before/after quantities or recruit pool.");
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
