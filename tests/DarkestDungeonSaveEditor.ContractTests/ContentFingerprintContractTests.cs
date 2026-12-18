internal static partial class ContractSuite
{
    private static async Task VerifyContentFingerprintAsync(string root)
    {
        // The pre-parallel format hashes one ordered text stream, not individual source digests.
        var sources = new List<ActiveContentSource>();
        var expected = new StringBuilder();
        var warnings = new List<string>();
        for (var n = 7; n >= 0; n--)
        {
            var directory = Path.Combine(root, "mod" + n);
            var source = new ActiveContentSource($"mod{n}", $"Mod {n}", n % 2 == 0 ? "local" : "workshop", directory, n);
            sources.Add(source);
            var definition = Path.Combine(directory, "heroes", "test", "test.info.darkest");
            var manifest = Path.Combine(directory, "modfiles.txt");
            var missing = Path.Combine(directory, "inventory", "missing item.json");
            Directory.CreateDirectory(Path.GetDirectoryName(definition)!);
            File.WriteAllText(definition, $"hero: {n}");
            File.WriteAllText(manifest, "heroes/test/test.info.darkest 7\r\ninventory/missing item.json 33\r\n" +
                "heroes/test/skin_a/ 0\r\npanels/icons_map/room_empty.png 9\r\n",
                n % 2 == 0 ? Encoding.Unicode : new UTF8Encoding(true));
            expected.Append($"{source.Id}|{source.Kind}|{n}|{directory}|\n");
            foreach (var path in new[] { definition, manifest, missing }.Order(StringComparer.Ordinal))
            {
                var hash = path == missing ? "missing" : Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
                expected.Append($"{path}|{hash}\n");
            }
            expected.Append($"Hero skin directory: {Path.Combine(directory, "heroes", "test", "skin_a")}\n");
            warnings.Add($"Catalog refresh file listed by Mod is missing: {missing}");
        }
        foreach (var warning in warnings.Order(StringComparer.Ordinal)) expected.Append(warning + "\n");
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(expected.ToString())));
        var batch = new ModManifestBatch();
        Assert(ProfileCatalogContentFingerprint.Capture(sources, default, batch) == digest &&
            ProfileCatalogContentFingerprint.Capture(sources) == digest &&
            ProfileCatalogContentFingerprint.Capture(sources.AsEnumerable().Reverse().ToArray()) != digest,
            "Parallel checks must retain source order, file de-duplication, raw manifest bytes, skin directories and sorted warnings.");

        var board = new QuestBoardSnapshot(root, "", [], [], new Dictionary<string, string>(), []);
        var boardArt = QuestBoardArtwork.Capture(sources, board, null);
        var mapArt = BattleMapArtwork.Capture(sources);
        var profile = new SaveProfile("profile_1", root, Path.Combine(root, "persist.estate.json"), "standalone", DateTime.UtcNow);
        var snapshot = new ProfileCatalogSnapshot(new(profile, "", sources, [], root, "", sources.Count, ""),
            "", new([], [], ""), new Dictionary<string, string?>(), DateTime.UtcNow)
        {
            ContentFingerprint = digest, QuestBoard = board,
            QuestBoardArtworkFingerprint = boardArt, BattleMapArtworkFingerprint = mapArt
        };
        using (var lockedDefinition = File.Open(Path.Combine(sources[0].Directory, "heroes", "test", "test.info.darkest"),
                   FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert(snapshot.ResourcesMatch(false, true, true, default),
                "Checking both groups of artwork must not trigger a definition scan.");
        }
        var artBatch = new ModManifestBatch();
        Assert(QuestBoardArtwork.Capture(sources, board, null, default, artBatch) == boardArt,
            "An artwork-only check must be able to start with an empty manifest batch.");
        var first = Path.Combine(sources[0].Directory, "modfiles.txt");
        using (var locked = new FileStream(first, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert(BattleMapArtwork.CaptureResolved(BattleMapArtwork.Resolve(sources, [], artBatch)) == mapArt,
                "The map check must reuse the manifests opened by the board without a definition scan.");
            Assert(ProfileCatalogContentFingerprint.Capture(sources, default, batch) == digest &&
                QuestBoardArtwork.Capture(sources, board, null, default, batch) == boardArt &&
                BattleMapArtwork.CaptureResolved(BattleMapArtwork.Resolve(sources, [], batch)) == mapArt,
                "Every consumer in the same check must reuse its manifest even when reopening it would fail.");
            var error = await CaptureSaveFailureAsync(() => Task.Run(() => ProfileCatalogContentFingerprint.Capture(sources)));
            Assert(error is InvalidDataException && error.Message.Contains(first, StringComparison.OrdinalIgnoreCase),
                "A new check must reopen manifests and surface the original worker error with its file path.");
        }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var cancellation = await CaptureSaveFailureAsync(() => Task.Run(() =>
            ProfileCatalogContentFingerprint.Capture(sources, cancelled.Token)));
        Assert(cancellation is OperationCanceledException stopped && stopped.CancellationToken == cancelled.Token,
            "Cancelling a check must preserve its cancellation token.");
        Assert(ProfileCatalogContentFingerprint.Capture(sources) == digest, "A failed check must not poison later checks.");
        var originalTime = File.GetLastWriteTimeUtc(first);
        var length = new FileInfo(first).Length;
        File.WriteAllText(first, File.ReadAllText(first).Replace("item.json 33", "item.json 34"), new UTF8Encoding(true));
        File.SetLastWriteTimeUtc(first, originalTime);
        Assert(new FileInfo(first).Length == length && File.GetLastWriteTimeUtc(first) == originalTime,
            "Only manifest contents should change in this fixture.");
        Assert(ProfileCatalogContentFingerprint.Capture(sources) != digest,
            "Equal size and mtime must not hide a change to the raw manifest.");
    }
}
