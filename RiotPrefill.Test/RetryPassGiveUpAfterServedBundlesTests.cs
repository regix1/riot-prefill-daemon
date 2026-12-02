#nullable enable

using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using RiotPrefill.Handlers;
using RiotPrefill.Models;
using Spectre.Console.Testing;

namespace RiotPrefill.Test;

[TestFixture]
[NonParallelizable]
public sealed class RetryPassGiveUpAfterServedBundlesTests
{
    [Test]
    public async Task DownloadQueuedChunks_SourceStopsAfterServingSome_IsNotReportedAsNeverServing()
    {
        // The cache serves the first bundles of a game and then stops answering. The first attempt stops after
        // two waves of failures and hands the rest to the retry, which fails every bundle it sends. The cache did
        // serve this download, so it must not end with the give-up that says not one byte arrived.
        const int served = 6;
        var seen = 0;
        using var handler = new DownloadAbandonTests.CountingHandler(_ => Interlocked.Increment(ref seen) <= served);
        using var httpClient = new HttpClient(handler);
        using var downloader = new DownloadHandler(
            new DownloadAbandonTests.LockingConsole(new TestConsole()), Patchline.LeagueOfLegends, null, null, null, httpClient, "127.0.0.1");

        Exception? failure = null;
        try
        {
            await downloader.DownloadQueuedChunksAsync(DownloadAbandonTests.BuildRequests(200));
        }
        catch (Exception exception)
        {
            failure = exception;
        }

        Assert.That(failure, Is.Null,
            $"the cache served {served} bundles of the download before it stopped answering, and the download ended with: {failure?.Message}");
    }
}
