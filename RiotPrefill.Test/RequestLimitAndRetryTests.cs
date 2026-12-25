#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using LancachePrefill.Common;
using RiotPrefill.Api;
using RiotPrefill.Handlers;
using RiotPrefill.Models;
using Spectre.Console;

namespace RiotPrefill.Test;

[TestFixture]
[NonParallelizable]
public sealed class RequestLimitAndRetryTests
{
    private const int HighestRequestLimit = 128;
    private const string CacheAddress = "127.0.0.1";
    private const int RunLimit = 8;
    private const int QueueLength = 400;

    // Each pass sends at most two batches of the run's limit failing in a row and the rest of a batch already holding
    // permits; the first pass also sends its one success and fewer than two batches of failures that finish before that
    // success resets the count.
    private const int MostSentWhenTheCacheStopsAfterOneRequest =
        1 + (2 * RunLimit - 1) + 2 * (2 * RunLimit + RunLimit - 1);

    /// <summary>
    /// With PREFILL_MAX_REQUESTS unset, the daemon allows the manager's highest request limit on each way it starts:
    /// the API on its own, the socket path and the TCP port.
    /// </summary>
    [Test]
    public void EachDaemonEntryAllowsTheHighestRequestLimitWithTheVariableUnset()
    {
        var configured = Environment.GetEnvironmentVariable("PREFILL_MAX_REQUESTS");
        var socketDirectory = Directory.CreateTempSubdirectory("riot-limit-").FullName;
        Environment.SetEnvironmentVariable("PREFILL_MAX_REQUESTS", null);
        try
        {
            using var api = new RiotPrefillApi();
            using var socket = new SocketCommandInterface(Path.Combine(socketDirectory, "daemon.sock"));
            using var tcp = new SocketCommandInterface(0);

            Assert.That(api.Budget.MaxConcurrentRequests, Is.EqualTo(HighestRequestLimit));
            Assert.That(ConcurrentPrefillTests.Fixture.BudgetOf(socket).MaxConcurrentRequests, Is.EqualTo(HighestRequestLimit));
            Assert.That(ConcurrentPrefillTests.Fixture.BudgetOf(tcp).MaxConcurrentRequests, Is.EqualTo(HighestRequestLimit));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PREFILL_MAX_REQUESTS", configured);
            Directory.Delete(socketDirectory, true);
        }
    }

    /// <summary>
    /// A request that fails on a normal run is retried through the cache like its first try, so the cached copy
    /// serves it when the cache has one.
    /// </summary>
    [Test]
    public async Task ANormalRunRetriesThroughTheCache()
    {
        using var cdn = new FirstRequestFailingCdn();
        using var downloader = new DownloadHandler(QuietConsole(), Patchline.LeagueOfLegends, null, null, null,
            new HttpClient(cdn, false), CacheAddress);

        Assert.That(await downloader.DownloadQueuedChunksAsync(Requests(2)), Is.True);

        Assert.That(cdn.Queries, Has.Count.EqualTo(3), "two first tries and one retry");
        Assert.That(cdn.Queries, Is.All.Empty, string.Join(", ", cdn.Queries));
    }

    /// <summary>
    /// A Force run asks the cache to fetch its copy again on the first try and on the retry.
    /// </summary>
    [Test]
    public async Task AForceRunAsksTheCacheToRefreshOnTheFirstTryAndTheRetry()
    {
        using var cdn = new FirstRequestFailingCdn();
        using var downloader = new DownloadHandler(QuietConsole(), Patchline.LeagueOfLegends, null, null, null,
            new HttpClient(cdn, false), CacheAddress);

        Assert.That(await downloader.DownloadQueuedChunksAsync(Requests(2), forceRecache: true), Is.True);

        Assert.That(cdn.Queries, Has.Count.EqualTo(3), "two first tries and one retry");
        Assert.That(cdn.Queries, Is.All.EqualTo("?nocache=1"), string.Join(", ", cdn.Queries));
    }

    /// <summary>
    /// A Force run started through the daemon asks the cache to fetch its copy again.
    /// </summary>
    [Test]
    public async Task AForceRunThroughTheDaemonAsksTheCacheToRefreshItsCopy()
    {
        var directory = Directory.CreateTempSubdirectory("riot-force-").FullName;
        using var content = new ConcurrentPrefillTests.LocalRequests();
        content.ReleaseAll();
        using var cdn = new CacheQueryRecorder(content);
        var protocol = new PrefillProtocol(20);
        using var api = new RiotPrefillApi(NullProgress.Instance, protocol,
            () => new HttpClient(cdn, false), directory, directory, CacheAddress);
        await api.InitializeAsync();
        var run = new PrefillRun(Guid.NewGuid().ToString(), protocol,
            new RunOptions { AppIds = new[] { "valorant" }, Force = true, MaxConcurrency = 2 }, NullProgress.Instance);
        try
        {
            await api.PrefillAsync(run, null, ["en"], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.That(cdn.Queries, Is.EqualTo(new[] { "?nocache=1" }));
        }
        finally
        {
            await run.CompleteAsync();
            Directory.Delete(directory, true);
        }
    }

    /// <summary>
    /// A cache that serves one request and then fails every request has stopped serving. Each pass gives up after
    /// two batches of the run's limit fail in a row instead of walking the rest of the queue, and the retry pass, where
    /// nothing arrives, fails the download. The cache served this download, so it ends as a failed download rather
    /// than the give-up that says nothing arrived.
    /// </summary>
    [Test]
    public async Task ACacheThatStopsServingEndsEachPassAfterTwoBatchesOfTheRunsLimit()
    {
        using var cdn = new ServesOnceCdn();
        using var budget = new RequestBudget(HighestRequestLimit);
        using var downloader = new DownloadHandler(QuietConsole(), Patchline.LeagueOfLegends, null, null, null,
            new HttpClient(cdn, false), CacheAddress, budget, "stopped-serving", RunLimit,
            new DownloadSettings(false, false, true, Path.GetTempPath()));

        Assert.That(await downloader.DownloadQueuedChunksAsync(Requests(QueueLength)), Is.False);

        Assert.That(cdn.Sent, Is.LessThanOrEqualTo(MostSentWhenTheCacheStopsAfterOneRequest),
            $"{cdn.Sent} requests went out after the cache stopped serving at a run limit of {RunLimit}");
    }

    /// <summary>
    /// A clear whose delete fails answers with its own code, so the Prefill page says the temporary files were not
    /// deleted instead of that the request failed.
    /// </summary>
    [Test]
    public async Task AClearThatCannotDeleteTheFolderAnswersClearFailed()
    {
        await using var fixture = await ConcurrentPrefillTests.Fixture.StartAsync(1);
        Directory.CreateDirectory(AppConfig.CacheDir);
        var held = Path.Combine(AppConfig.CacheDir, "held-" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(held, new byte[] { 1 });
        try
        {
            RiotPrefillApi.DeleteDirectory = (_, _) => throw new IOException("Injected delete failure.");

            var reply = await fixture.CallAsync("clear-cache");

            Assert.That(reply.GetProperty("success").GetBoolean(), Is.False, reply.ToString());
            Assert.That(reply.TryGetProperty("errorCode", out var code) ? code.ToString() : null,
                Is.EqualTo("clear-failed"), reply.ToString());
            Assert.That(File.Exists(held), Is.True);
        }
        finally
        {
            RiotPrefillApi.DeleteDirectory = Directory.Delete;
            File.Delete(held);
        }
    }

    private static IAnsiConsole QuietConsole()
        => AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(TextWriter.Synchronized(TextWriter.Null))
        });

    private static List<Request> Requests(int count)
        => Enumerable.Range(0, count)
            .Select(i => new Request($"bundle{i:D4}", new List<ByteRange> { new ByteRange(0, 4095) }))
            .ToList();

    private static HttpResponseMessage Served() => new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[4096]) };

    private static HttpResponseMessage Refused() => new(HttpStatusCode.ServiceUnavailable) { Content = new ByteArrayContent(Array.Empty<byte>()) };

    /// <summary>A cache that fails the first request it receives and serves every other, and records each query.</summary>
    private sealed class FirstRequestFailingCdn : HttpMessageHandler
    {
        private readonly ConcurrentQueue<string> _queries = new();
        private int _sent;

        public IReadOnlyCollection<string> Queries => _queries;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _queries.Enqueue(request.RequestUri!.Query);
            return Task.FromResult(Interlocked.Increment(ref _sent) == 1 ? Refused() : Served());
        }
    }

    /// <summary>A cache that serves the first request it receives and fails every request after it.</summary>
    private sealed class ServesOnceCdn : HttpMessageHandler
    {
        private int _sent;

        public int Sent => Volatile.Read(ref _sent);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Interlocked.Increment(ref _sent) == 1 ? Served() : Refused());
    }

    /// <summary>Records the query of each request sent to the cache, and passes every request on.</summary>
    private sealed class CacheQueryRecorder(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private readonly ConcurrentQueue<string> _queries = new();

        public IReadOnlyCollection<string> Queries => _queries;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == CacheAddress) _queries.Enqueue(request.RequestUri.Query);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
