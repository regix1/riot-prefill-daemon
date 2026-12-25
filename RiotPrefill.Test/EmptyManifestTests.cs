#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using LancachePrefill.Common;
using RiotPrefill.Api;

namespace RiotPrefill.Test;

/// <summary>
/// A manifest that names nothing to download is no game: the run says failed, and the manifest is not kept, so the next
/// run asks Riot for it again.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class EmptyManifestTests
{
    private const string Product = "valorant";

    [Test]
    public async Task AManifestWithoutContentFailsTheGameAndIsAskedForAgain()
    {
        string directory = Directory.CreateTempSubdirectory("riot-empty-").FullName;
        using var content = new ConcurrentPrefillTests.LocalRequests();
        content.ReleaseAll();
        using var handler = new FirstManifestEmpty(content);
        try
        {
            using RiotPrefillApi api = await PrefillRunTests.CreateStatusApiAsync(directory, handler, Product);

            Assert.That(await RunAsync(api), Is.EqualTo("failed"));
            Assert.That(Directory.GetFiles(directory).Select(Path.GetFileName), Is.EqualTo(new[] { "selectedAppsToPrefill.json" }),
                "neither the manifest nor the version of a failed game may be kept");

            Assert.That(await RunAsync(api), Is.EqualTo("completed"));
            Assert.That(File.Exists(Path.Combine(directory, $"prefilledVersion-{Product}.txt")), Is.True);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task TheSizeOfAGameWhoseManifestIsEmptyIsNotKnown()
    {
        string directory = Directory.CreateTempSubdirectory("riot-empty-").FullName;
        using var handler = new FirstManifestEmpty(new ConcurrentPrefillTests.LocalRequests());
        try
        {
            using RiotPrefillApi api = await PrefillRunTests.CreateStatusApiAsync(directory, handler, Product);

            AppStatus empty = (await api.GetSelectedAppsStatusAsync([], ["en"])).Apps.Single();
            AppStatus sized = (await api.GetSelectedAppsStatusAsync([], ["en"])).Apps.Single();

            Assert.That(empty.UnavailableReasonCode, Is.EqualTo("size-failed"));
            Assert.That(sized.UnavailableReasonCode, Is.Null);
            Assert.That(sized.DownloadSize, Is.EqualTo(44));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static async Task<string?> RunAsync(RiotPrefillApi api)
    {
        var run = new PrefillRun(Guid.NewGuid().ToString(), new PrefillProtocol(20),
            new RunOptions { AppIds = new[] { Product }, MaxConcurrency = 2 }, NullProgress.Instance);
        await api.PrefillAsync(run, null, ["en"], CancellationToken.None).WaitAsync(TeamfightTacticsTests.Bound);
        await run.CompleteAsync();
        return run.Progress.GetPage().Items[0].Result;
    }

    // Answers the first manifest request with a manifest that has no bundle, and passes every other request on.
    private sealed class FirstManifestEmpty(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private int _manifests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => request.RequestUri!.Host == "manifest.invalid" && Interlocked.Increment(ref _manifests) == 1
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(ConcurrentPrefillTests.LocalRequests.Manifest(1, Array.Empty<uint[]>()))
                })
                : base.SendAsync(request, cancellationToken);
    }
}
