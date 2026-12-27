#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using LancachePrefill.Common;
using LeagueToolkit.IO.ReleaseManifestFile;
using RiotPrefill.Api;
using RiotPrefill.Handlers;
using RiotPrefill.Models;
using LocalRequests = RiotPrefill.Test.ConcurrentPrefillTests.LocalRequests;
using ManifestFile = LeagueToolkit.IO.ReleaseManifestFile.ReleaseManifestFile;

namespace RiotPrefill.Test;

/// <summary>
/// Riot's configuration names League of Legends in two parts: the launcher by an address, the game itself through the
/// release list.  Both are one game here, with one row, one size and one stored version.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class LeagueGamePartTests
{
    private const string Product = "league_of_legends";
    private const string Launcher = "02E01938AE89B069.manifest";
    private const string OldGame = "07080F7B5263FD9B.manifest";
    private const string NewGame = "71598DE0893FA296.manifest";
    private const string OldVersion = $"{Launcher}+{OldGame}|en";
    private const string NewVersion = $"{Launcher}+{NewGame}|en";
    // The bundles 2 to 5, and with the new game also 7, each with 16 bytes for a chunk and 20 more bytes.
    private const int OldBytes = 46 + 56 + 87 + 43;
    private const int NewBytes = OldBytes + 76;

    private string _directory = null!;

    [SetUp]
    public void CreateDirectory() => _directory = Directory.CreateTempSubdirectory("riot-league-").FullName;

    [TearDown]
    public void DeleteDirectory() => Directory.Delete(_directory, true);

    [TestCase(null, new[] { "2 whole", "3 whole", "4 whole", "5 whole" })]
    [TestCase(50L, new[] { "2 bytes=0-45", "3 bytes=0-49", "4 bytes=0-49", "5 bytes=0-42", "3 bytes=50-55", "4 bytes=50-86" })]
    public async Task TheLauncherAndTheGameAreOneDownload(long? pieceBytes, string[] requests)
    {
        using var riot = new LeagueRiot();
        using RiotPrefillApi api = await StartAsync(riot, Product);

        RunItemSnapshot run = await LanguageChoiceTests.RunAsync(api, null, ["en"], pieceBytes, product: Product).WaitAsync(TeamfightTacticsTests.Bound);

        Assert.Multiple(() =>
        {
            Assert.That(run.Result, Is.EqualTo("completed"));
            Assert.That(run.CacheRevision, Is.EqualTo(OldVersion));
            Assert.That(File.ReadAllText(Marker), Is.EqualTo(OldVersion));
            Assert.That(riot.BundleRequests, Is.EqualTo(requests));
            Assert.That(run.BytesTransferred, Is.EqualTo(OldBytes));
            Assert.That(run.TotalBytes, Is.EqualTo(OldBytes));
        });
    }

    // The command line sends the ranges of this queue, so a range in it twice would be asked for twice.
    [Test]
    public async Task ARangeBothPartsNameIsQueuedOnce()
    {
        using var riot = new LeagueRiot();
        using var manifestHandler = new ManifestHandler(new ApiConsoleAdapter(NullProgress.Instance), new HttpClient(riot, false),
            null, "test", 1, new DownloadSettings(true, false, false, _directory));

        IReadOnlyList<ReleasePart> parts = await manifestHandler.FindPatchlineReleaseAsync(Patchline.LeagueOfLegends);
        (_, List<Request> downloadQueue) = await manifestHandler.ReadPartsAsync(parts, ["en"]);

        Assert.That(downloadQueue.Select(request => $"{request.BundleKey.TrimStart('0')} {request.LowerByteRange}-{request.UpperByteRange}"),
            Is.EqualTo(new[] { "2 0-9", "3 0-19", "4 0-34", "5 0-6" }));
    }

    [Test]
    public async Task APartManifestWithOnlyTaggedFilesIsAcceptedAndQueued()
    {
        ReleaseManifestBody taggedOnly = LocalRequests.ManifestBody(1, [[10]]);
        taggedOnly.Languages = [new ReleaseManifestLanguage { ID = 1, Name = "videos_pc" }];
        taggedOnly.Files =
        [
            new ManifestFile
            {
                ID = 1,
                Name = "intro",
                LanguageFlags = 1UL,
                ChunkIDs = [taggedOnly.Bundles![0].Chunks![0].ID]
            }
        ];
        using var handler = new LocalRequests { ServedManifest = taggedOnly };
        using var manifestHandler = new ManifestHandler(new ApiConsoleAdapter(NullProgress.Instance),
            new HttpClient(handler, false), null, "test", 1, new DownloadSettings(true, false, false, _directory));

        (_, List<Request> downloadQueue) = await manifestHandler.ReadPartsAsync(
            [new ReleasePart("https://manifest.invalid/valorant.manifest", ["videos_pc"])], ["en"]);

        Assert.That(downloadQueue.Select(request => $"{request.BundleKey.TrimStart('0')} {request.LowerByteRange}-{request.UpperByteRange}"),
            Is.EqualTo(new[] { "1 0-9" }));
        Assert.That(File.Exists(Path.Combine(_directory, "valorant.manifest")), Is.True);
    }

    [TestCase("/products/lol/version-sets/NA1")]
    [TestCase(OldGame)]
    [TestCase("0000000000000005.bundle")]
    public async Task AFailedGamePartFailsTheWholeGame(string failing)
    {
        using var riot = new LeagueRiot();
        using var handler = new PrefillRunTests.FailingReleaseLookup(riot, failing) { Fail = true };
        using RiotPrefillApi api = await StartAsync(handler, Product);

        await AssertFailsAndThenCompletesAsync(api, () => handler.Fail = false);
    }

    [Test]
    public async Task AConfigurationThatNamesNoPartFailsTheGame()
    {
        using var riot = new LeagueRiot { NamesNoPart = true };
        using RiotPrefillApi api = await StartAsync(riot, Product);

        await AssertFailsAndThenCompletesAsync(api, () => riot.NamesNoPart = false);
    }

    [Test]
    public async Task ANewGameVersionWithTheSameLauncherIsOutdatedAndItsSizeIsCountedAnew()
    {
        using var riot = new LeagueRiot();
        using RiotPrefillApi api = await StartAsync(riot, Product);

        Assert.That((await StatusAsync(api, null)).DownloadSize, Is.EqualTo(OldBytes));
        Assert.That((await RunAsync(api, null)).CacheRevision, Is.EqualTo(OldVersion));
        Assert.That(riot.BundleBytes, Is.EqualTo(OldBytes));
        Assert.That(await IsCurrentAsync(api, OldVersion), Is.True);
        Assert.That((await StatusAsync(api, OldVersion)).IsUpToDate, Is.True);
        Assert.That((await RunAsync(api, OldVersion)).Result, Is.EqualTo("already_cached"));
        // The size of the old version is read once more, so that it is kept when the new one appears.
        Assert.That((await StatusAsync(api, null)).DownloadSize, Is.EqualTo(OldBytes));

        riot.NewGamePublished = true;
        riot.BundleBytes = 0;

        Assert.That(await IsCurrentAsync(api, OldVersion), Is.False);
        AppStatus outdated = await StatusAsync(api, OldVersion);
        Assert.That(outdated.IsUpToDate, Is.False);
        Assert.That(outdated.DownloadSize, Is.EqualTo(NewBytes));
        RunItemSnapshot run = await RunAsync(api, OldVersion);
        Assert.That(run.Result, Is.EqualTo("completed"));
        Assert.That(run.CacheRevision, Is.EqualTo(NewVersion));
        Assert.That(riot.BundleBytes, Is.EqualTo(NewBytes));
        Assert.That(await IsCurrentAsync(api, NewVersion), Is.True);
    }

    [Test]
    public async Task AReleaseListThatGivesNoAnswerIsAskedOnce()
    {
        using var riot = new LeagueRiot { ReleaseListTimesOut = true };
        using RiotPrefillApi api = await StartAsync(riot, Product, "valorant");

        SelectedAppsStatus status = await api.GetSelectedAppsStatusAsync([], ["en"]).WaitAsync(TeamfightTacticsTests.Bound);

        Assert.That(status.Apps.Select(app => app.UnavailableReasonCode), Is.EqualTo(new[] { "size-failed", "size-failed" }));
        // The configuration of League and its release list, and nothing for the second game.
        Assert.That(riot.Requests, Is.EqualTo(2));
    }

    // The configuration of these two has no "patch_artifacts" at all.
    [TestCase("valorant", "valorant.manifest|en")]
    [TestCase("bacon", "bacon.manifest|en")]
    [TestCase(TeamfightTacticsTests.Product, TeamfightTacticsTests.NewestManifest + "|en")]
    public async Task TheOtherGamesStayOnePart(string product, string version)
    {
        using HttpMessageHandler riot = product == TeamfightTacticsTests.Product
            ? new TeamfightTacticsTests.RecordedRiot()
            : new LocalRequests { ServedManifest = LocalRequests.ManifestBody(1, [[8]]) };
        using RiotPrefillApi api = await StartAsync(riot, product);

        RunItemSnapshot run = await LanguageChoiceTests.RunAsync(api, null, ["en"], product: product);

        Assert.That(run.Result, Is.EqualTo("completed"));
        Assert.That(run.CacheRevision, Is.EqualTo(version));
    }

    private string Marker => Path.Combine(_directory, $"prefilledVersion-{Product}.txt");

    private async Task AssertFailsAndThenCompletesAsync(RiotPrefillApi api, Action repair)
    {
        RunItemSnapshot failed = await RunAsync(api, null);
        Assert.That(failed.Result, Is.EqualTo("failed"));
        Assert.That(failed.CacheRevision, Is.Null);
        Assert.That(File.Exists(Marker), Is.False);

        repair();

        RunItemSnapshot repaired = await RunAsync(api, null);
        Assert.That(repaired.Result, Is.EqualTo("completed"));
        Assert.That(repaired.CacheRevision, Is.EqualTo(OldVersion));
        Assert.That(File.Exists(Marker), Is.True);
    }

    // One request slot, so a read that asked for a second permit while holding the first would never finish.
    private async Task<RiotPrefillApi> StartAsync(HttpMessageHandler handler, params string[] selected)
    {
        var api = new RiotPrefillApi(NullProgress.Instance, new PrefillProtocol(20, "1", "1"),
            () => new HttpClient(handler, false), _directory, _directory, "127.0.0.1");
        await api.InitializeAsync();
        api.SetSelectedApps(selected);
        return api;
    }

    private static Task<RunItemSnapshot> RunAsync(RiotPrefillApi api, string? stored)
        => LanguageChoiceTests.RunAsync(api, stored, ["en"], product: Product);

    private static async Task<bool> IsCurrentAsync(RiotPrefillApi api, string stored)
        => (await api.CheckCacheStatusAsync([new() { AppId = Product, Revision = stored }], ["en"])
            .WaitAsync(TeamfightTacticsTests.Bound)).Apps.Single().IsUpToDate;

    private static async Task<AppStatus> StatusAsync(RiotPrefillApi api, string? stored)
        => (await api.GetSelectedAppsStatusAsync([new() { AppId = Product, Revision = stored }], ["en"])
            .WaitAsync(TeamfightTacticsTests.Bound)).Apps.Single();

    /// <summary>
    /// League's configuration, its recorded release list and two made-up manifests that both name bundle 3.  Both hold a
    /// file marked "windows", a name the configuration lists for the game alone.
    /// </summary>
    private sealed class LeagueRiot : HttpMessageHandler
    {
        private const string Releases = "https://lol.secure.dyn.riotcdn.net/channels/public/releases/";
        private const string LauncherAndGame = $$$"""
            "patch_url":"{{{Releases}}}{{{Launcher}}}","patch_artifacts":[
              {"id":"league_client","type":"patch_url","patch_url":"{{{Releases}}}{{{Launcher}}}","patchsieve":null,"tags":null},
              {"id":"game_client","type":"patchsieve","patchsieve":{"product":"lol","version_set":"NA1",
                "parameters":{"artifact_type_id":"lol-game-client","platform":"windows"}},"tags":["windows"]}]
            """;

        private static readonly ReleaseManifestBody LauncherManifest = MarkedManifest(1, [[8], [10], [20]], "windows");
        private static readonly ReleaseManifestBody OldGameManifest = MarkedManifest(3, [[20], [30, 5], [7], [9]], "", "", "", "windows", "macos");
        private static readonly ReleaseManifestBody NewGameManifest = MarkedManifest(3, [[20], [30, 5], [7], [9], [40]], "", "", "", "windows", "macos");

        internal bool NamesNoPart { get; set; }
        internal bool NewGamePublished { get; set; }
        internal bool ReleaseListTimesOut { get; init; }
        internal int Requests { get; private set; }
        internal List<string> BundleRequests { get; } = [];
        internal long BundleBytes { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Uri uri = request.RequestUri!;
            string name = uri.AbsolutePath.Split('/').Last();
            HttpContent content = uri.Host switch
            {
                "clientconfig.rpg.riotgames.com" => new StringContent(Configuration()),
                "sieve.services.riotcdn.net" => ReleaseListTimesOut
                    ? throw new OperationCanceledException("The release list did not answer in time.")
                    : new StringContent(ReleaseList()),
                "lol.secure.dyn.riotcdn.net" => new ByteArrayContent(LocalRequests.ManifestBytes(1, ManifestNamed(name))),
                _ => BundleContent(name, request)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }

        private string Configuration()
            => """{"keystone.products.league_of_legends.patchlines.live":{"platforms":{"win":{"configurations":[{"id":"NA","""
                + (NamesNoPart ? """ "patch_url":"","patch_artifacts":null """ : LauncherAndGame) + "}]}}}}";

        private string ReleaseList()
        {
            JsonNode recorded = JsonNode.Parse(File.ReadAllText(
                Path.Combine(TestContext.CurrentContext.TestDirectory, "TestData", "LeagueOfLegends", "sieve-BR1.json")))!;
            // The first entry is the newer release.
            if (!NewGamePublished) recorded["releases"]!.AsArray().RemoveAt(0);
            return recorded.ToJsonString();
        }

        private static ReleaseManifestBody ManifestNamed(string name) => name switch
        {
            Launcher => LauncherManifest,
            OldGame => OldGameManifest,
            NewGame => NewGameManifest,
            _ => throw new InvalidOperationException($"Unexpected manifest {name}")
        };

        private ByteArrayContent BundleContent(string name, HttpRequestMessage request)
        {
            Assert.That(request.Headers.Host, Is.EqualTo("lol.dyn.riotcdn.net"));
            string bundleKey = Path.GetFileNameWithoutExtension(name);
            long bytes = LocalRequests.RequestedBytes(
                request, bundleKey, LauncherManifest.Bundles!.Concat(NewGameManifest.Bundles!));
            BundleRequests.Add($"{bundleKey.TrimStart('0')} {request.Headers.Range?.ToString() ?? "whole"}");
            BundleBytes += bytes;
            return new ByteArrayContent(new byte[bytes]);
        }

        // One file for each chunk, in the order of the chunks; a file past the end of the marks has none.
        private static ReleaseManifestBody MarkedManifest(ulong id, uint[][] bundleChunkSizes, params string[] marks)
        {
            ReleaseManifestBody body = LocalRequests.ManifestBody(id, bundleChunkSizes);
            string[] names = marks.Where(mark => mark != "").ToArray();
            body.Languages = names.Select((name, index) => new ReleaseManifestLanguage { ID = (sbyte)(index + 1), Name = name }).ToArray();
            body.Files = body.Files![0].ChunkIDs!.Select((chunk, index) => new ManifestFile
            {
                ID = chunk,
                Name = $"file {chunk}",
                LanguageFlags = index < marks.Length && marks[index] != "" ? 1UL << Array.IndexOf(names, marks[index]) : 0,
                ChunkIDs = new[] { chunk }
            }).ToArray();
            return body;
        }
    }
}
