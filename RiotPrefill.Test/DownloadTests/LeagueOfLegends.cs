using RiotPrefill.Handlers;
using System.Collections.Generic;
using System.Diagnostics;
using LeagueToolkit.IO.ReleaseManifestFile;
using RiotPrefill.Models;
using RiotPrefill.ReleaseManifestFile;
using Spectre.Console;

namespace RiotPrefill.Test.DownloadTests
{
    [TestFixture]
    [Parallelizable(ParallelScope.All)]
    [Explicit("Requires captured request logs.")]
    [ExcludeFromCodeCoverage, Category("SkipCI")]
    public class LeagueOfLegends
    {
        private ComparisonResult _results;

        [OneTimeSetUp]
        public async Task Setup()
        {
            AppConfig.CompareAgainstRealRequests = true;

            // Downloading and parsing manifests, building out queue
            var manifestHandler = new ManifestHandler(AnsiConsole.Console);
            IReadOnlyList<ReleasePart> parts = await manifestHandler.FindPatchlineReleaseAsync(Patchline.LeagueOfLegends);
            (_, List<Request> downloadQueue) = await manifestHandler.ReadPartsAsync(parts, ["en"]);

            var comparisonUtil = new ComparisonUtil();
            _results = await comparisonUtil.CompareAgainstRealRequestsAsync(downloadQueue);
        }

        [Test]
        public void Misses()
        {
            var targetMissCount = 127;
            Assert.LessOrEqual(_results.MissCount, targetMissCount);
        }

        [Test]
        public void MissedBandwidth()
        {
            var targetBandwidth = ByteSize.FromMegaBytes(43);
            Assert.Less(_results.MissedBandwidth.Bytes, targetBandwidth.Bytes);
        }

        [Test]
        public void WastedBandwidth()
        {
            // Anything less than 1MiB is fine
            var targetBandwidth = ByteSize.FromMegaBytes(35);
            Assert.Less(_results.WastedBandwidth.Bytes, targetBandwidth.Bytes);
        }
    }
}
