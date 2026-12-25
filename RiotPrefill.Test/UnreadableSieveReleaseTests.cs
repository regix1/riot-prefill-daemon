#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using LancachePrefill.Common;
using RiotPrefill.Api;

namespace RiotPrefill.Test;

[TestFixture]
[NonParallelizable]
public sealed class UnreadableSieveReleaseTests
{
    [Test]
    public async Task PrefillSkipsUnreadableSieveReleaseAndUsesNewestReadableVersion()
    {
        string directory = Directory.CreateTempSubdirectory("riot-sieve-unreadable-").FullName;
        using var handler = new TeamfightTacticsTests.RecordedRiot(releases =>
        {
            JsonObject unreadable = releases
                .Select(node => node!.AsObject())
                .Single(release => (string?)release["release"]!["id"] == "C00FB038C03890EE")
                .DeepClone()
                .AsObject();
            unreadable["release"]!["id"] = "BAD0000000000001";
            unreadable["release"]!["created_at"] = "2026-11-10T00:00:00.000Z";
            unreadable["release"]!["labels"]!["riot:artifact_version_id"]!["values"] = new JsonArray("not-a-version");
            unreadable["download"]!["url"] = "https://teamfighttactics.secure.dyn.riotcdn.net/channels/public/releases/BAD0000000000001.manifest";
            releases.Insert(0, unreadable);
        });
        using var api = new RiotPrefillApi(
            NullProgress.Instance,
            new PrefillProtocol(20, "1", "1"),
            () => new HttpClient(handler, false),
            directory,
            directory,
            "127.0.0.1");
        try
        {
            await api.InitializeAsync();
            api.SetSelectedApps(new[] { TeamfightTacticsTests.Product });

            PrefillResult result = await api.PrefillAsync(null, null, ["en"], CancellationToken.None)
                .WaitAsync(TeamfightTacticsTests.Bound);

            Assert.That(result.Success, Is.True, result.ErrorMessage);
            Assert.Multiple(() =>
            {
                Assert.That(handler.ManifestNames.Distinct(), Is.EqualTo(new[] { TeamfightTacticsTests.NewestManifest }));
                Assert.That(
                    File.ReadAllText(Path.Combine(directory, $"prefilledVersion-{TeamfightTacticsTests.Product}.txt")),
                    Is.EqualTo(TeamfightTacticsTests.NewestManifest + "|en"));
            });
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
