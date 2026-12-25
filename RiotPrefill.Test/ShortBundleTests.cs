#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using LancachePrefill.Common;
using RiotPrefill.Api;
using RiotPrefill.Handlers;
using RiotPrefill.Models;
using Spectre.Console.Testing;

namespace RiotPrefill.Test;

/// <summary>
/// A bundle counts as downloaded only when the bytes a file needs from it arrived. The cache can answer 200 or 206 with
/// a body that is empty or ends early.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class ShortBundleTests
{
    private const string Product = "valorant";

    // One bundle with a chunk of 100 bytes: 136 bytes with its table and its last 20 bytes.
    private const int ChunkBytes = 100;
    private const int BundleBytes = 136;

    [TestCase(null, 0, "failed")]
    [TestCase(null, ChunkBytes - 1, "failed")]
    [TestCase(null, BundleBytes - 1, "failed")]
    [TestCase(null, BundleBytes, "completed")]
    [TestCase(64L, 0, "failed")]
    [TestCase(64L, BundleBytes - 1, "failed")]
    [TestCase(64L, BundleBytes, "completed")]
    public async Task AGameIsCompletedOnlyWhenItsBundleArrivesToTheEnd(long? pieceBytes, int bytesInCache, string result)
    {
        string directory = Directory.CreateTempSubdirectory("riot-short-").FullName;
        using var handler = new OneBundleCache(bytesInCache);
        var protocol = new PrefillProtocol(20);
        using var api = new RiotPrefillApi(NullProgress.Instance, protocol,
            () => new HttpClient(handler, false), directory, directory, "127.0.0.1");
        await api.InitializeAsync();
        var run = new PrefillRun(Guid.NewGuid().ToString(), protocol,
            new RunOptions { AppIds = new[] { Product }, MaxConcurrency = 2 }, NullProgress.Instance);
        try
        {
            await api.PrefillAsync(run, pieceBytes, ["en"], CancellationToken.None).WaitAsync(TeamfightTacticsTests.Bound);
            await run.CompleteAsync();

            Assert.That(run.Progress.GetPage().Items[0].Result, Is.EqualTo(result));
            Assert.That(run.Progress.Snapshot.State, Is.EqualTo(result));
            Assert.That(File.Exists(Path.Combine(directory, $"prefilledVersion-{Product}.txt")), Is.EqualTo(result == "completed"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task ABundleThatArrivesOnTheRetryCompletesTheDownload()
    {
        int bodies = 0;
        using var handler = new DownloadAbandonTests.CountingHandler(_ => true,
            () => new ByteArrayContent(new byte[Interlocked.Increment(ref bodies) == 1 ? 0 : 4096]));
        using var httpClient = new HttpClient(handler);
        using var downloader = new DownloadHandler(
            new DownloadAbandonTests.LockingConsole(new TestConsole()), Patchline.LeagueOfLegends, null, null, null, httpClient, "127.0.0.1");

        Assert.That(await downloader.DownloadQueuedChunksAsync(DownloadAbandonTests.BuildRequests(2)), Is.True);
        Assert.That(handler.RequestCount, Is.EqualTo(3), "two first tries and one retry");
    }

    /// <summary>Serves the first bytes of the one bundle, whole or by range, up to the length the cache holds.</summary>
    private sealed class OneBundleCache(int bytesInCache) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            if (uri.Host == "clientconfig.rpg.riotgames.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ConcurrentPrefillTests.LocalRequests.ClientConfig(Product)) });
            if (uri.Host == "manifest.invalid")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ConcurrentPrefillTests.LocalRequests.Manifest(1, new[] { new uint[] { ChunkBytes } })) });
            RangeItemHeaderValue? range = request.Headers.Range?.Ranges.Single();
            if (range == null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[bytesInCache]) });
            long length = Math.Max(0, Math.Min(bytesInCache, range.To!.Value + 1) - range.From!.Value);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[length]) });
        }
    }
}
