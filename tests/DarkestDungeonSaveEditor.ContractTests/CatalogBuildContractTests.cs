internal static partial class ContractSuite
{
    private static async Task VerifyCatalogBuildAsync(CatalogBuild build, ProfileCatalogSnapshot snapshot, ContractFixture fixture)
    {
        var content = snapshot.Content;
        VerifyDefinitionSources(content.Sources[0]);
        var path = Path.Combine(fixture.ActiveWorkshopRoot, "modfiles.txt");
        var expected = ModManifestFile.ReadEntries(path, "json", "darkest");
        Assert(!typeof(CatalogBuild).GetMethods().SelectMany(method => method.GetParameters())
                .Any(parameter => typeof(Delegate).IsAssignableFrom(parameter.ParameterType)),
            "Catalog callers must not be able to run arbitrary write guards inside the manifest cache.");
        var startup = new CatalogBuild();
        Assert(ProfileCatalogContentFingerprint.Capture(content.Sources, default, startup.StartCheck()) == snapshot.ContentFingerprint,
            "Initial load and profile sync must use the same manifest fingerprint.");

        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            // Independent UI workers must reuse the same manifest after an await.
            await Task.WhenAll(new[] { startup, build }.Select(async batch =>
            {
                await Task.Yield();
                Assert(batch.CheckedManifest(path)!.Matching("json", "darkest").SequenceEqual(expected),
                    "A build must retain the manifest order, path spelling and original lines.");
                await Task.WhenAll(Task.Run(() => batch.LoadHeroes(content)),
                    Task.Run(() => batch.LoadTrinkets(content)), Task.Run(() => batch.LoadTownEvents(content)));
                using var scope = batch.EnterRead();
                Assert(BattleMapArtwork.CaptureResolved(BattleMapArtwork.Resolve(content, [])) == snapshot.BattleMapArtworkFingerprint,
                    "Exact map image requests must use the same captured manifests.");
            }));
        }
        using (CatalogBuild.BeginIfNeeded())
        {
            ProfileCatalogContentFingerprint.Capture(content.Sources, default, CatalogBuild.Current!.StartCheck());
            using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            foreach (var definitions in new[] { true, false })
            {
                var error = await CaptureSaveFailureAsync(() => Task.Run(() =>
                    snapshot.ResourcesMatch(definitions, false, true, default)));
                Assert(error is InvalidDataException && error.Message.Contains(path, StringComparison.OrdinalIgnoreCase),
                    "A publication check must reopen the manifest even when only map artwork is checked.");
            }
        }
        Assert(CatalogBuild.Current is null && snapshot.ResourcesMatch(true, true, true, default),
            "A failed check must not retain its scope or prevent an independent retry.");
        VerifyEditManifestReads(content, path);
        await VerifyCatalogResourceIsolationAsync(snapshot, fixture);

        var directory = Path.Combine(fixture.RunRoot, "standalone-catalog");
        Directory.CreateDirectory(directory);
        var manifest = Path.Combine(directory, "modfiles.txt");
        File.WriteAllText(manifest, "heroes/Some Class/Hero.info.darkest 7\nbad\0path.json 8\n", Encoding.Unicode);
        using (CatalogBuild.BeginIfNeeded())
        {
            var hero = ModManifestFile.ReadEntries(manifest, ".darkest").Single();
            Assert(hero.RelativePath == Path.Combine("heroes", "Some Class", "Hero.info.darkest"),
                "Standalone loads must ignore invalid unrelated paths and preserve spaces and BOM decoding.");
            using var locked = File.Open(manifest, FileMode.Open, FileAccess.Read, FileShare.None);
            Assert(ModManifestFile.ReadEntries(manifest, "INFO.DARKEST").Single() == hero,
                "A later standalone query must filter the captured lines without reopening the file.");
            var failed = await CaptureSaveFailureAsync(() => Task.Run(() =>
                ModManifestFile.ReadEntries(manifest, "json")));
            Assert(failed is InvalidDataException && failed.Message == EditorText.Format("ModManifestFile_003", 2, manifest),
                "A malformed requested path must retain the original line number and manifest name.");
        }
        using (CatalogBuild.BeginManifestCheck(out var inventory, "darkest"))
        {
            var captured = inventory.Read(manifest);
            Assert(captured.Sha256 == ComputeSha256(manifest) && captured.Entries.Count == 1,
                "An inventory check fingerprints the whole file while validating only matching paths.");
            using var locked = File.Open(manifest, FileMode.Open, FileAccess.Read, FileShare.None);
            Assert(ModManifestFile.ReadEntries(manifest, "darkest").Single() == captured.Entries.Single(),
                "Inventory queries must reuse the exact manifest whose bytes were fingerprinted.");
        }
        var isolated = content with { Sources = [new("probe", "Probe", "local", directory, 0)] };
        var (entry, fingerprints) = SaveEditService.ReadCatalogInputs(isolated, _ =>
        {
            using var locked = File.Open(manifest, FileMode.Open, FileAccess.Read, FileShare.None);
            var failure = CaptureSaveFailure(() => ModManifestFile.ReadEntries(manifest, "json"));
            Assert(failure is InvalidDataException && failure.Message == EditorText.Format("ModManifestFile_003", 2, manifest),
                "The edit guard must validate only queried paths and preserve their original line numbers.");
            return ModManifestFile.ReadEntries(manifest, "darkest").Single();
        });
        Assert(entry.RelativePath == Path.Combine("heroes", "Some Class", "Hero.info.darkest") &&
               fingerprints.Single().Sha256.Equals(ComputeSha256(manifest), StringComparison.OrdinalIgnoreCase),
            "An edit guard must hash the original bytes and decode BOM-marked lines from those same bytes.");
        File.AppendAllText(manifest, "other.png 1", Encoding.Unicode);
        Assert(CaptureSaveFailure(() => SaveEditService.ReadCatalogInputs(isolated, _ => true, fingerprints))
               is InvalidOperationException && CatalogBuild.Current is null,
            "The next guard must detect changes even to unqueried lines and release its failed scope.");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var cancellation = await CaptureSaveFailureAsync(async () =>
        {
            using var scope = build.EnterRead();
            await LoadQuantityCatalogAsync(content, fixture.Codec, cancelled.Token);
        });
        File.WriteAllText(manifest, "inventory/retry.json 1\n");
        Assert(cancellation is OperationCanceledException && CatalogBuild.Current is null &&
            ModManifestFile.ReadEntries(manifest, "json").Single().RawLine == "inventory/retry.json 1",
            "Cancellation must release the scope so a new build can see changed files.");
    }

    private static void VerifyEditManifestReads(ActiveContentSnapshot content, string path)
    {
        var trinkets = TrinketCatalog.Load(content);
        var heroes = HeroClassCatalog.Load(content);
        var (preview, fingerprints) = SaveEditService.ReadCatalogInputs(content, snapshot =>
        {
            using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return TrinketCatalog.Load(snapshot);
        });
        var (checkedHeroes, _) = SaveEditService.ReadCatalogInputs(content, snapshot =>
        {
            using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return HeroClassCatalog.Load(snapshot);
        }, fingerprints);
        Assert(preview.Trinkets.Select(t => t.Id).SequenceEqual(trinkets.Trinkets.Select(t => t.Id)) &&
               preview.Issues.SequenceEqual(trinkets.Issues) &&
               checkedHeroes.HeroClasses.Select(h => h.Id).SequenceEqual(heroes.HeroClasses.Select(h => h.Id)) &&
               checkedHeroes.Issues.SequenceEqual(heroes.Issues) && CatalogBuild.Current is null,
            "Trinket and manual hero catalogs must reuse the manifest already read by their own guard.");
    }

    private static void VerifyDefinitionSources(ActiveContentSource source)
    {
        var winner = new ContentFileProvider(source.Id, "effective");
        var effective = new EffectiveContentFile(source, winner.Path, "entries", [source.Id], [winner.Path], [winner]);
        var only = effective.BuildDefinitionSourceLookup(_ => throw new InvalidOperationException("Reopened the winner."));
        Assert(only("item").SequenceEqual([source.Id]), "Single-provider entries need no further reads.");

        var overlay = effective with
        {
            Providers = [new("early", "first"), winner, new("late", "last"), new("EARLY", "repeat"), new("missing", "broken")]
        };
        var reads = new List<string>();
        var sourcesFor = overlay.BuildDefinitionSourceLookup(provider =>
        {
            reads.Add(provider.Path);
            return provider.Path switch
            {
                "first" or "repeat" => ["item"],
                "last" => ["item", "other"],
                "broken" => throw new IOException(),
                _ => throw new InvalidOperationException("Reopened the winner.")
            };
        });
        Assert(sourcesFor("item").SequenceEqual(["early", source.Id, "late"]) &&
            sourcesFor("other").SequenceEqual([source.Id, "late"]) && sourcesFor("Item").SequenceEqual([source.Id]) &&
            reads.SequenceEqual(["first", "last", "repeat", "broken"]),
            "Read only overridden providers once, keeping exact keys, source order and verified origins.");
    }
}
