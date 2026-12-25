#nullable enable

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using LancachePrefill.Common;
using RiotPrefill.Api;

namespace RiotPrefill.Test;

/// <summary>
/// One release in Riot's list that carries no version must not cost the game its size, its version check or its prefill.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class UnlabeledSieveReleaseTests
{
    [TestCase("""{"download":{"url":"https://unlabeled.invalid/1.manifest"}}""")]
    [TestCase("""{"release":null,"download":{"url":"https://unlabeled.invalid/1.manifest"}}""")]
    [TestCase("""{"release":{"id":"1"},"download":{"url":"https://unlabeled.invalid/1.manifest"}}""")]
    [TestCase("""{"release":{"id":"1","labels":{}},"download":{"url":"https://unlabeled.invalid/1.manifest"}}""")]
    [TestCase("""{"release":{"id":"1","labels":{"riot:artifact_version_id":{}}},"download":{"url":"https://unlabeled.invalid/1.manifest"}}""")]
    [TestCase("""{"release":{"id":"1","labels":{"riot:artifact_version_id":{"values":[]}}},"download":{"url":"https://unlabeled.invalid/1.manifest"}}""")]
    [TestCase("""{"release":{"id":"1","labels":{"riot:artifact_version_id":{"values":[null]}}},"download":{"url":"https://unlabeled.invalid/1.manifest"}}""")]
    public async Task AReleaseWithoutAVersionLabelLeavesTheNewestReadableOne(string unlabeled)
    {
        string directory = Directory.CreateTempSubdirectory("riot-unlabeled-").FullName;
        using var handler = new TeamfightTacticsTests.RecordedRiot(releases => releases.Insert(0, JsonNode.Parse(unlabeled)));
        using var api = new RiotPrefillApi(NullProgress.Instance, new PrefillProtocol(20, "1", "1"),
            () => new HttpClient(handler, false), directory, directory, "127.0.0.1");
        try
        {
            await api.InitializeAsync();
            api.SetSelectedApps(new[] { TeamfightTacticsTests.Product });

            PrefillResult result = await api.PrefillAsync(null, null, ["en"], CancellationToken.None).WaitAsync(TeamfightTacticsTests.Bound);
            Assert.That(result.Success, Is.True, result.ErrorMessage);
            Assert.That(handler.ManifestNames.Distinct(), Is.EqualTo(new[] { TeamfightTacticsTests.NewestManifest }));

            CacheStatusResult versions = await api.CheckCacheStatusAsync(
                new List<CachedAppInput> { new() { AppId = TeamfightTacticsTests.Product, Revision = TeamfightTacticsTests.NewestManifest + "|en" } }, ["en"])
                .WaitAsync(TeamfightTacticsTests.Bound);
            Assert.That(versions.Apps.Single().IsUpToDate, Is.True);

            SelectedAppsStatus sizes = await api.GetSelectedAppsStatusAsync([], ["en"]).WaitAsync(TeamfightTacticsTests.Bound);
            Assert.That(sizes.Apps.Single().DownloadSize, Is.GreaterThan(0));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
