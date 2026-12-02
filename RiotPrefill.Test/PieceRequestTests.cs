#nullable enable

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using LancachePrefill.Common;
using RiotPrefill.Api;

namespace RiotPrefill.Test;

[TestFixture]
[NonParallelizable]
public sealed class PieceRequestTests
{
    [Test]
    public async Task BundlesAreRequestedInOneMebibytePiecesToTheFileEnd_FirstPieceOfEveryBundleFirst()
    {
        var directory = Directory.CreateTempSubdirectory("riot-pieces-").FullName;
        using var handler = new PieceRequests();
        // One request at a time, so the requests arrive in the order the download queue holds them.
        var protocol = new PrefillProtocol(1, "1", "1");
        using var api = new RiotPrefillApi(NullProgress.Instance, protocol,
            () => new HttpClient(handler, false), directory, "127.0.0.1");
        await api.InitializeAsync();
        var run = new PrefillRun(Guid.NewGuid().ToString(), protocol,
            new RunOptions { AppIds = new[] { "valorant" }, MaxConcurrency = 1 }, NullProgress.Instance);
        try
        {
            await api.PrefillAsync(run, 1_048_576, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            // Bundle 1: chunks of 1 MiB, 1 MiB and 100 bytes, then 16 bytes per chunk and 20 more = 2,097,320 bytes.
            // Bundle 2: chunks of 1 MiB and 50 bytes, then 32 + 20 bytes = 1,048,678 bytes.
            Assert.That(handler.Requests, Is.EqualTo(new[]
            {
                "0000000000000001 bytes=0-1048575", "0000000000000002 bytes=0-1048575",
                "0000000000000001 bytes=1048576-2097151", "0000000000000002 bytes=1048576-1048677",
                "0000000000000001 bytes=2097152-2097319"
            }));
            Assert.That(run.Progress.Snapshot.BytesTransferred, Is.EqualTo(2_097_320 + 1_048_678));
        }
        finally
        {
            await run.CompleteAsync();
            Directory.Delete(directory, true);
        }
    }

    private sealed class PieceRequests : HttpMessageHandler
    {
        internal readonly ConcurrentQueue<string> Requests = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "clientconfig.rpg.riotgames.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent(ConcurrentPrefillTests.LocalRequests.ClientConfig("valorant")) });
            if (uri.Host == "manifest.invalid")
            {
                var manifest = ConcurrentPrefillTests.LocalRequests.Manifest(1,
                    new[] { new uint[] { 1_048_576, 1_048_576, 100 }, new uint[] { 1_048_576, 50 } });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(manifest) });
            }
            var range = request.Headers.Range!.Ranges.Single();
            Requests.Enqueue($"{Path.GetFileNameWithoutExtension(uri.AbsolutePath)} {request.Headers.Range}");
            var body = new byte[range.To!.Value - range.From!.Value + 1];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(body) });
        }
    }
}
