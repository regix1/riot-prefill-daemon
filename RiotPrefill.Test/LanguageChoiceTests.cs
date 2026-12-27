#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using LancachePrefill.Common;
using LeagueToolkit.IO.ReleaseManifestFile;
using RiotPrefill.Api;
using RiotPrefill.Handlers;
using RiotPrefill.Models;
using RiotPrefill.ReleaseManifestFile;
using LocalRequests = RiotPrefill.Test.ConcurrentPrefillTests.LocalRequests;
using ManifestFile = LeagueToolkit.IO.ReleaseManifestFile.ReleaseManifestFile;

namespace RiotPrefill.Test;

/// <summary>
/// Which files of a game are taken for the picked languages, and that the size, the "current" answers and the run agree
/// on that choice.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class LanguageChoiceTests
{
    private const string Product = "valorant";
    private const string Manifest = "valorant.manifest";
    // Every bundle of a made-up manifest has chunks of 10 and 5 bytes, 16 bytes for each of them and 20 more bytes.
    private const int BundleBytes = 67;

    private string _directory = null!;

    [SetUp]
    public void CreateDirectory() => _directory = Directory.CreateTempSubdirectory("riot-languages-").FullName;

    [TearDown]
    public void DeleteDirectory() => Directory.Delete(_directory, true);

    [Test]
    public void EachManifestIsReadWithItsOwnLanguageNumbers()
    {
        ReleaseManifestBody germanFirst = MadeUpManifest([(1, "de_DE"), (2, "en_US")],
            ("base", 0), ("german", 1), ("english", 2));
        ReleaseManifestBody germanThird = MadeUpManifest([(1, "en_US"), (2, "zh_CN"), (3, "de_DE")],
            ("base", 0), ("english", 1), ("chinese", 2), ("german", 4));

        Assert.That(Taken(germanFirst, ["de_DE"]), Is.EqualTo(new[] { "base", "german" }));
        Assert.That(Taken(germanThird, ["de_DE"]), Is.EqualTo(new[] { "base", "german" }));
    }

    [Test]
    public void LanguageIdsOutsideBitRangeTakeNoFiles()
    {
        ReleaseManifestBody body = MadeUpManifest([(1, "de_DE"), (64, "fr_FR"), (65, "en_US"), (0, "ja_JP")],
            ("base", 0), ("german", 1UL << 0), ("french", 1UL << 63));

        Assert.Multiple(() =>
        {
            Assert.That(Taken(body, ["en_US"]), Is.EqualTo(new[] { "base" }));
            Assert.That(Taken(body, ["ja_JP"]), Is.EqualTo(new[] { "base" }));
            Assert.That(Taken(body, ["fr_FR"]), Is.EqualTo(new[] { "base", "french" }));
            Assert.That(Taken(body, ["de_DE"]), Is.EqualTo(new[] { "base", "german" }));
        });
    }

    [TestCase(new[] { "de_DE", "en_US" }, new[] { "base", "german", "american", "american and german" })]
    [TestCase(new[] { "fr" }, new[] { "base" })]
    [TestCase(new[] { "en" }, new[] { "base", "american", "british", "american and german" })]
    [TestCase(new[] { "en_GB" }, new[] { "base", "british" })]
    [TestCase(new[] { "all" }, new[] { "base", "german", "american", "british", "vietnamese", "american and german" })]
    // The video names begin with "vi" too, and are no Vietnamese.
    [TestCase(new[] { "vi" }, new[] { "base", "vietnamese" })]
    public void ThePickedLanguagesDecideWhichFilesAreTaken(string[] languages, string[] files)
    {
        Assert.That(Taken(ManifestWithVideos(), languages), Is.EqualTo(files));
    }

    [Test]
    public void ATagTakesItsFilesWithoutALanguage()
    {
        Assert.That(Taken(ManifestWithVideos(), ["fr"], "videos_pc"), Is.EqualTo(new[] { "base", "pc video", "pc and tablet video" }));
    }

    [TestCase("en", 198)]
    [TestCase("vi", 198)]
    [TestCase("all", 252)]
    public async Task TheRecordedGameTakesTheVideosItsConfigurationNames(string language, int files)
    {
        using var riot = new TeamfightTacticsTests.RecordedRiot();
        using var manifestHandler = new ManifestHandler(new TestConsole(), new HttpClient(riot, false));
        ReleasePart part = (await manifestHandler.FindPatchlineReleaseAsync(Patchline.TeamfightTactics)).Single();
        Assert.That(part.Tags, Is.EqualTo(new[] { "videos_pc" }));

        var manifest = new ReleaseManifest(Path.Combine(TeamfightTacticsTests.Recordings, part.ManifestName));
        List<Request> queue = manifestHandler.BuildDownloadQueue(manifest, [language], part.Tags);

        // Every chunk of a file taken lies inside a requested range.
        Dictionary<ulong, BundleChunk> chunks = manifest.Bundles.SelectMany(source => source.Chunks!.Zip(new Bundle(source).Chunks))
            .DistinctBy(pair => pair.First.ID).ToDictionary(pair => pair.First.ID, pair => pair.Second);
        ILookup<string, Request> ranges = queue.ToLookup(request => request.BundleKey);
        ManifestFile[] taken = manifest.Files.Where(file => file.ChunkIDs!.All(id => ranges[chunks[id].BundleId.Value].Any(range =>
            range.LowerByteRange <= chunks[id].OffsetFromStart && chunks[id].UpperBound <= range.UpperByteRange))).ToArray();
        Dictionary<string, ulong> bits = manifest.Languages.ToDictionary(entry => entry.Name!, entry => 1UL << (entry.ID - 1));

        Assert.Multiple(() =>
        {
            Assert.That(taken, Has.Length.EqualTo(files));
            Assert.That(taken.Count(file => (file.LanguageFlags & bits["videos_pc"]) != 0), Is.EqualTo(6));
            Assert.That(taken.Count(file => file.LanguageFlags != 0 && (file.LanguageFlags & ~(bits["videos_mobile"] | bits["videos_tablet"])) == 0), Is.Zero);
        });
    }

    [Test]
    public async Task ABadLanguageListIsRefused(
        [Values("prefill", "check-cache-status", "get-selected-apps-status")] string command,
        [Values("not json", "null", "[]", "[\"deutsch\"]", "[\"en\",null]", "[\"en\\n\"]", "61 entries")] string languages)
    {
        await using ConcurrentPrefillTests.Fixture fixture = await ConcurrentPrefillTests.Fixture.StartAsync(4);
        if (languages == "61 entries") languages = JsonSerializer.Serialize(Codes(0, 61));

        JsonElement reply = await CallAsync(fixture, command, languages);

        Assert.That(reply.GetProperty("success").GetBoolean(), Is.False);
        Assert.That(reply.GetProperty("errorCode").GetString(), Is.EqualTo("invalid-languages"));
    }

    [Test]
    public async Task ARequestWithoutLanguagesMeansEnglish()
    {
        await using ConcurrentPrefillTests.Fixture fixture = await ConcurrentPrefillTests.Fixture.StartAsync(4);
        fixture.Handler.ServedManifest = ManifestWithVideos();
        await fixture.CallAsync("set-selected-apps", new() { ["appIds"] = $"[\"{Product}\"]" });

        foreach (string? languages in new[] { null, "[\"en\"]" })
        {
            JsonElement size = await CallAsync(fixture, "get-selected-apps-status", languages);
            Assert.That(size.GetProperty("data").GetProperty("totalDownloadSize").GetInt64(), Is.EqualTo(4 * BundleBytes));

            Assert.That(await IsCurrentAsync(fixture, $"{Manifest}|en", languages), Is.True);
            Assert.That(await IsCurrentAsync(fixture, $"{Manifest}|de_DE", languages), Is.False);

            string id = Guid.NewGuid().ToString();
            fixture.Handler.ServedBundles.Clear();
            await CallAsync(fixture, "prefill", languages, id: id);
            JsonElement item = (await fixture.TerminalAsync(id)).GetProperty("items")[0];
            Assert.That(item.GetProperty("result").GetString(), Is.EqualTo("completed"));
            Assert.That(item.GetProperty("cacheRevision").GetString(), Is.EqualTo($"{Manifest}|en"));
            Assert.That(ServedFiles(fixture.Handler), Is.EquivalentTo(new[] { "base", "american", "british", "american and german" }));
        }

        JsonElement german = await CallAsync(fixture, "get-selected-apps-status", "[\"de\"]");
        Assert.That(german.GetProperty("data").GetProperty("totalDownloadSize").GetInt64(), Is.EqualTo(3 * BundleBytes));
    }

    [TestCase("en", new[] { "en", "de_DE" }, false)]
    [TestCase("de_DE,en", new[] { "en" }, true)]
    [TestCase("en", new[] { "en_GB" }, true)]
    [TestCase("en_GB", new[] { "en" }, false)]
    [TestCase("all", new[] { "de_DE", "fr" }, true)]
    [TestCase("en", new[] { "all" }, false)]
    // Albanian codes begin like "all".
    [TestCase("al", new[] { "all" }, false)]
    public async Task TheRunTheCacheCheckAndTheSizeAgreeOnWhatIsCurrent(string stored, string[] languages, bool current)
    {
        using var handler = new LocalRequests { ServedManifest = ManifestWithVideos() };
        using RiotPrefillApi api = await PrefillRunTests.CreateStatusApiAsync(_directory, handler, Product);
        CachedAppInput cached = new() { AppId = Product, Revision = $"{Manifest}|{stored}" };

        CacheStatusResult check = await api.CheckCacheStatusAsync([cached], languages);
        AppStatus sized = (await api.GetSelectedAppsStatusAsync([cached], languages)).Apps.Single();
        RunItemSnapshot run = await RunAsync(api, cached.Revision, languages);

        Assert.Multiple(() =>
        {
            Assert.That(check.Apps.Single().IsUpToDate, Is.EqualTo(current));
            Assert.That(sized.IsUpToDate, Is.EqualTo(current));
            Assert.That(sized.DownloadSize, current ? Is.Zero : Is.GreaterThan(0));
            Assert.That(run.Result, Is.EqualTo(current ? "already_cached" : "completed"));
            Assert.That(run.CacheRevision, current ? Is.EqualTo(cached.Revision) : Is.Not.EqualTo(cached.Revision));
        });
    }

    [Test]
    public async Task AVersionStoredBeforeLanguagesIsOutdatedOnce()
    {
        using var handler = new LocalRequests { ServedManifest = ManifestWithVideos() };
        using RiotPrefillApi api = await PrefillRunTests.CreateStatusApiAsync(_directory, handler, Product);
        string marker = Path.Combine(_directory, $"prefilledVersion-{Product}.txt");
        await File.WriteAllTextAsync(marker, Manifest);

        Assert.That((await api.GetSelectedAppsStatusAsync(null, ["en"])).Apps.Single().IsUpToDate, Is.False);
        Assert.That((await api.CheckCacheStatusAsync([new() { AppId = Product, Revision = Manifest }], ["en"])).Apps.Single().IsUpToDate, Is.False);

        RunItemSnapshot first = await RunAsync(api, Manifest, ["en"]);
        Assert.That(first.Result, Is.EqualTo("completed"));
        Assert.That(first.CacheRevision, Is.EqualTo($"{Manifest}|en"));
        Assert.That(await File.ReadAllTextAsync(marker), Is.EqualTo(first.CacheRevision));

        Assert.That((await api.GetSelectedAppsStatusAsync(null, ["en"])).Apps.Single().IsUpToDate, Is.True);
        Assert.That((await api.CheckCacheStatusAsync([new() { AppId = Product, Revision = first.CacheRevision }], ["en"])).Apps.Single().IsUpToDate, Is.True);
        Assert.That((await RunAsync(api, first.CacheRevision, ["en"])).Result, Is.EqualTo("already_cached"));
    }

    [TestCase("valorant.manifest|en", new[] { "de_DE" }, false, "valorant.manifest|de_DE,en")]
    [TestCase("valorant.manifest|en,fr", new[] { "fr" }, true, "valorant.manifest|en,fr")]
    [TestCase("older.manifest|en", new[] { "de_DE" }, false, "valorant.manifest|de_DE")]
    [TestCase(null, new[] { "fr", "de_DE", "fr" }, false, "valorant.manifest|de_DE,fr")]
    [TestCase("valorant.manifest|en", new[] { "all", "de_DE" }, false, "valorant.manifest|all")]
    public async Task AFinishedRunStoresTheLanguagesTheCacheHolds(string? stored, string[] languages, bool force, string expected)
    {
        using var handler = new LocalRequests { ServedManifest = ManifestWithVideos() };
        using RiotPrefillApi api = await PrefillRunTests.CreateStatusApiAsync(_directory, handler, Product);

        RunItemSnapshot run = await RunAsync(api, stored, languages, force: force);

        Assert.That(run.Result, Is.EqualTo("completed"));
        Assert.That(run.CacheRevision, Is.EqualTo(expected));
        Assert.That(await File.ReadAllTextAsync(Path.Combine(_directory, $"prefilledVersion-{Product}.txt")), Is.EqualTo(expected));
    }

    [Test]
    public async Task MoreLanguagesThanTheLimitStoreThePickedOnesAlone()
    {
        using var handler = new LocalRequests { ServedManifest = ManifestWithVideos() };
        using RiotPrefillApi api = await PrefillRunTests.CreateStatusApiAsync(_directory, handler, Product);
        string[] held = Codes(0, 40);
        string[] picked = Codes(40, 40);

        RunItemSnapshot run = await RunAsync(api, $"{Manifest}|{string.Join(',', held)}", picked);

        Assert.That(run.CacheRevision, Is.EqualTo($"{Manifest}|{string.Join(',', picked)}"));
        CacheStatusResult dropped = await api.CheckCacheStatusAsync([new() { AppId = Product, Revision = run.CacheRevision }], [held[0]]);
        Assert.That(dropped.Apps.Single().IsUpToDate, Is.False);

        string longest = new CachedVersion("02E01938AE89B069.manifest+C00FB038C03890EE.manifest", Codes(0, 30))
            .With(CachedVersion.Parse("02E01938AE89B069.manifest+C00FB038C03890EE.manifest|" + string.Join(',', Codes(30, 30)))).ToString();
        Assert.That(longest.Split(','), Has.Length.EqualTo(60));
        Assert.That(longest, Has.Length.AtMost(412));
    }

    [TestCase(null)]
    [TestCase(30L)]
    public async Task TheSizeIsTheBytesTheRunLoads(long? pieceBytes)
    {
        using var handler = new LocalRequests { ServedManifest = ManifestWithVideos() };
        using RiotPrefillApi api = await PrefillRunTests.CreateStatusApiAsync(_directory, handler, Product);

        long size = (await api.GetSelectedAppsStatusAsync([], ["en"])).TotalDownloadSize;
        RunItemSnapshot run = await RunAsync(api, null, ["en"], pieceBytes);

        Assert.Multiple(() =>
        {
            Assert.That(size, Is.EqualTo(4 * BundleBytes));
            Assert.That(handler.ServedBundles.Sum(bundle => bundle.Bytes), Is.EqualTo(size));
            Assert.That(run.BytesTransferred, Is.EqualTo(size));
            Assert.That(handler.RangedRequests, Is.EqualTo(pieceBytes == null ? 0 : 12));
        });
    }

    [Test]
    public async Task ASizeIsKeptForItsVersionAndLanguagesUntilTheGameRuns()
    {
        bool noLocalCache = AppConfig.NoLocalCache;
        // Without the copy on disk every read of a manifest reaches the server and is counted there.
        AppConfig.NoLocalCache = true;
        try
        {
            using var handler = new LocalRequests { ServedManifest = ManifestWithVideos() };
            using RiotPrefillApi api = await PrefillRunTests.CreateStatusApiAsync(_directory, handler, Product);
            async Task<int> ReadsForAsync(string version, string language)
            {
                int before = handler.ManifestRequests;
                handler.Version = version;
                Assert.That((await api.GetSelectedAppsStatusAsync([], [language])).TotalDownloadSize, Is.GreaterThan(0));
                return handler.ManifestRequests - before;
            }

            Assert.That(await ReadsForAsync("", "en"), Is.EqualTo(1));
            Assert.That(await ReadsForAsync("", "en"), Is.Zero);
            Assert.That(await ReadsForAsync("", "de_DE"), Is.EqualTo(1));
            Assert.That(await ReadsForAsync("-2", "en"), Is.EqualTo(1));
            Assert.That(await ReadsForAsync("", "en"), Is.Zero);
            Assert.That(await ReadsForAsync("", "de_DE"), Is.Zero);

            Assert.That((await RunAsync(api, null, ["en"])).Result, Is.EqualTo("completed"));

            Assert.That(await ReadsForAsync("", "en"), Is.EqualTo(1));
            Assert.That(await ReadsForAsync("", "de_DE"), Is.EqualTo(1));
            Assert.That(await ReadsForAsync("-2", "en"), Is.EqualTo(1));
        }
        finally { AppConfig.NoLocalCache = noLocalCache; }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AServerThatNeverAnswersIsAskedOnce(bool managerSendsItsList)
    {
        using var handler = new ManifestCancellationTests.BlockingSendHandler();
        using RiotPrefillApi api = await StartSilentAsync(handler);

        SelectedAppsStatus status = await api.GetSelectedAppsStatusAsync(managerSendsItsList ? [] : null, ["en"])
            .WaitAsync(TeamfightTacticsTests.Bound);

        Assert.That(status.Apps.Select(app => app.UnavailableReasonCode), Is.EqualTo(Enumerable.Repeat("size-failed", 4)));
        Assert.That(handler.Requests, Is.EqualTo(1));
    }

    [Test]
    public async Task AGameItsMarkerShowsAsCurrentStaysCurrentWhenNoServerAnswers()
    {
        using var handler = new ManifestCancellationTests.BlockingSendHandler();
        using RiotPrefillApi api = await StartSilentAsync(handler);
        await File.WriteAllTextAsync(Path.Combine(_directory, $"prefilledVersion-{Product}.txt"), $"{Manifest}|en");

        SelectedAppsStatus status = await api.GetSelectedAppsStatusAsync(null, ["en"]).WaitAsync(TeamfightTacticsTests.Bound);

        Assert.That(status.Apps.Where(app => app.IsUpToDate).Select(app => app.AppId), Is.EqualTo(new[] { Product }));
        Assert.That(status.Apps.Count(app => app.UnavailableReasonCode == "size-failed"), Is.EqualTo(3));
        Assert.That(handler.Requests, Is.EqualTo(1));
    }

    [TestCase("null")]
    [TestCase("{}")]
    [TestCase("""{"url":""}""")]
    public async Task AHighestReleaseWithoutADownloadAddressLeavesTheNextOne(string download)
    {
        using var riot = new TeamfightTacticsTests.RecordedRiot(releases =>
            releases.Single(release => (string?)release!["release"]!["id"] == "C00FB038C03890EE")!["download"] = JsonNode.Parse(download));
        using var manifestHandler = new ManifestHandler(new TestConsole(), new HttpClient(riot, false));

        ReleasePart part = (await manifestHandler.FindPatchlineReleaseAsync(Patchline.TeamfightTactics)).Single();

        Assert.That(part.ManifestName, Is.EqualTo("FBB3A523F0C5CA65.manifest"));
    }

    // One bundle per file, so the bundles asked for name the files taken.  No file names the second chunk of a bundle.
    private static ReleaseManifestBody MadeUpManifest((sbyte ID, string Name)[] languages, params (string Name, ulong Flags)[] files)
    {
        ReleaseManifestBody body = LocalRequests.ManifestBody(1, files.Select(_ => new uint[] { 10, 5 }).ToArray());
        body.Languages = languages.Select(entry => new ReleaseManifestLanguage { ID = entry.ID, Name = entry.Name }).ToArray();
        body.Files = files.Select((file, index) => new ManifestFile
        {
            ID = (ulong)index + 1,
            Name = file.Name,
            LanguageFlags = file.Flags,
            ChunkIDs = new[] { body.Bundles![index].Chunks![0].ID }
        }).ToArray();
        return body;
    }

    private static ReleaseManifestBody ManifestWithVideos() => MadeUpManifest(
        [(1, "de_DE"), (2, "en_US"), (3, "en_GB"), (4, "vi_VN"), (5, "videos_pc"), (6, "videos_tablet"), (7, "videos_mobile")],
        ("base", 0), ("german", 1), ("american", 2), ("british", 4), ("vietnamese", 8), ("american and german", 3),
        ("pc video", 16), ("pc and tablet video", 48), ("mobile video", 64), ("mobile and tablet video", 96));

    private static string[] Taken(ReleaseManifestBody body, string[] languages, params string[] tags)
    {
        using var manifestHandler = new ManifestHandler(new TestConsole(), new HttpClient());
        return manifestHandler.BuildDownloadQueue(new ReleaseManifest(LocalRequests.ManifestBytes(1, body)), languages, tags)
            .Select(request => FileOf(body, request.BundleKey)).ToArray();
    }

    private static string[] ServedFiles(LocalRequests handler)
        => handler.ServedBundles.Select(bundle => FileOf(handler.ServedManifest!, bundle.BundleKey)).ToArray();

    private static string FileOf(ReleaseManifestBody body, string bundleKey) => body.Files![Convert.ToInt32(bundleKey, 16) - 1].Name!;

    // Made-up language codes: aa_XX, ab_XX and so on.
    private static string[] Codes(int first, int count)
        => Enumerable.Range(first, count).Select(number => $"{(char)('a' + number / 26)}{(char)('a' + number % 26)}_XX").ToArray();

    internal static async Task<RunItemSnapshot> RunAsync(RiotPrefillApi api, string? stored, string[] languages,
        long? pieceBytes = null, bool force = false, string product = Product)
    {
        var run = new PrefillRun(Guid.NewGuid().ToString(), new PrefillProtocol(20), new RunOptions
        {
            AppIds = new[] { product },
            CachedApps = [new CachedAppInput { AppId = product, Revision = stored }],
            Force = force,
            MaxConcurrency = 2
        }, NullProgress.Instance);
        await api.PrefillAsync(run, pieceBytes, languages, CancellationToken.None).WaitAsync(TeamfightTacticsTests.Bound);
        await run.CompleteAsync();
        return run.Progress.GetPage().Items.Single();
    }

    // No selection is saved, so all four games are selected.
    private async Task<RiotPrefillApi> StartSilentAsync(HttpMessageHandler handler)
    {
        var api = new RiotPrefillApi(NullProgress.Instance, new PrefillProtocol(20),
            () => new HttpClient(handler, false) { Timeout = TimeSpan.FromMilliseconds(300) }, _directory, _directory, "127.0.0.1");
        await api.InitializeAsync();
        return api;
    }

    private static Task<JsonElement> CallAsync(ConcurrentPrefillTests.Fixture fixture, string command, string? languages,
        string cachedApps = "[]", string? id = null)
    {
        id ??= Guid.NewGuid().ToString();
        Dictionary<string, string> parameters = fixture.Identity(id);
        parameters["protocolVersion"] = "2";
        parameters["appIds"] = $"[\"{Product}\"]";
        parameters["cachedApps"] = cachedApps;
        if (languages != null) parameters["languages"] = languages;
        return fixture.CallAsync(command, parameters, id);
    }

    private static async Task<bool> IsCurrentAsync(ConcurrentPrefillTests.Fixture fixture, string stored, string? languages)
    {
        JsonElement reply = await CallAsync(fixture, "check-cache-status", languages,
            $$"""[{"appId":"{{Product}}","revision":"{{stored}}"}]""");
        return reply.GetProperty("data").GetProperty("apps")[0].GetProperty("isUpToDate").GetBoolean();
    }
}
