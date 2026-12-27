#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using LancachePrefill.Common;
using RiotPrefill.Api;

namespace RiotPrefill.Test;

[TestFixture]
[NonParallelizable]
public sealed class ConfigFolderTests
{
    [Test]
    public async Task CompletedGame_WritesItsVersionMarkerToTheConfigFolder()
    {
        string cache = Directory.CreateTempSubdirectory("riot-cache-").FullName;
        string config = Directory.CreateTempSubdirectory("riot-config-").FullName;
        using var handler = new ConcurrentPrefillTests.LocalRequests();
        handler.ReleaseAll();
        var protocol = new PrefillProtocol(20);
        using var api = new RiotPrefillApi(NullProgress.Instance, protocol,
            () => new HttpClient(handler, false), cache, config, "127.0.0.1");
        await api.InitializeAsync();
        var run = new PrefillRun(Guid.NewGuid().ToString(), protocol,
            new RunOptions { AppIds = new[] { "valorant" }, MaxConcurrency = 2 }, NullProgress.Instance);
        try
        {
            await api.PrefillAsync(run, null, ["en"], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.That(await File.ReadAllTextAsync(Path.Combine(config, "prefilledVersion-valorant.txt")),
                Is.EqualTo("valorant.manifest|en"));
            Assert.That(File.Exists(Path.Combine(cache, "prefilledVersion-valorant.txt")), Is.False);
        }
        finally
        {
            await run.CompleteAsync();
            Directory.Delete(cache, true);
            Directory.Delete(config, true);
        }
    }

    [Test]
    public async Task SavedSelection_IsReadByTheNextApiOnTheSameConfigFolder()
    {
        string config = Directory.CreateTempSubdirectory("riot-config-").FullName;
        try
        {
            using (RiotPrefillApi first = await StartAsync(config))
            {
                first.SetSelectedApps(new[] { "valorant" });
            }
            using (RiotPrefillApi second = await StartAsync(config))
            {
                Assert.That(second.GetSelectedApps(), Is.EqualTo(new[] { "valorant" }));
                second.SetSelectedApps(Array.Empty<string>());
            }
            using RiotPrefillApi third = await StartAsync(config);
            Assert.That(third.GetSelectedApps(), Is.Empty);
        }
        finally { Directory.Delete(config, true); }
    }

    [Test]
    public async Task NoSavedSelection_CountsAllFourGames()
    {
        string config = Directory.CreateTempSubdirectory("riot-config-").FullName;
        try
        {
            using RiotPrefillApi api = await StartAsync(config);
            List<string> selected = api.GetSelectedApps();
            Assert.That(selected, Is.EquivalentTo(new[] { "league_of_legends", "valorant", "bacon", "teamfighttactics" }));
        }
        finally { Directory.Delete(config, true); }
    }

    [Test]
    public async Task MissingConfigFolder_CountsAllFourGames()
    {
        string config = Directory.CreateTempSubdirectory("riot-config-").FullName;
        try
        {
            using RiotPrefillApi api = await StartAsync(config);
            Directory.Delete(config, true);

            List<string> selected = api.GetSelectedApps();
            Assert.That(selected, Is.EquivalentTo(new[] { "league_of_legends", "valorant", "bacon", "teamfighttactics" }));
        }
        finally
        {
            if (Directory.Exists(config))
            {
                Directory.Delete(config, true);
            }
        }
    }

    [Test]
    public async Task UnreadableConfigFolder_ThrowsInsteadOfSelectingAllGames()
    {
        string config = Directory.CreateTempSubdirectory("riot-config-").FullName;
        try
        {
            using RiotPrefillApi api = await StartAsync(config);
            Directory.Delete(config, true);
            // A self-referencing link fails deterministically regardless of user permissions.
            Directory.CreateSymbolicLink(config, config);

            Assert.Throws<IOException>(() => api.GetSelectedApps());
        }
        finally
        {
            if (new DirectoryInfo(config).LinkTarget != null)
            {
                File.Delete(config);
            }
            else if (Directory.Exists(config))
            {
                Directory.Delete(config, true);
            }
        }
    }

    [Test]
    public async Task StartupLogPath_IsInsideTheCacheFolder()
    {
        string? previous = FileLogger.LogFilePath;
        string socketFolder = Directory.CreateTempSubdirectory().FullName;
        Environment.SetEnvironmentVariable("PREFILL_SOCKET_PATH", Path.Combine(socketFolder, "daemon.sock"));
        Environment.SetEnvironmentVariable("PREFILL_MAX_LIFETIME_SECONDS", "1");
        try
        {
            int exitCode = await Program.Main();

            Assert.That(exitCode, Is.EqualTo(0));
            Assert.That(FileLogger.LogFilePath, Is.EqualTo(Path.Combine(AppConfig.CacheDir, "app.log")));
        }
        finally
        {
            FileLogger.LogFilePath = previous;
            Environment.SetEnvironmentVariable("PREFILL_SOCKET_PATH", null);
            Environment.SetEnvironmentVariable("PREFILL_MAX_LIFETIME_SECONDS", null);
            Directory.Delete(socketFolder, true);
        }
    }

    // The socket server answers clients at the same time, so a status read can meet a save of the selection.
    [Test]
    public async Task ConcurrentSavesAndReads_NeverSeeAPartialList()
    {
        string config = Directory.CreateTempSubdirectory("riot-config-").FullName;
        List<string> first = Enumerable.Repeat("valorant", 2000).ToList();
        List<string> second = Enumerable.Repeat("bacon", 3000).ToList();
        try
        {
            using RiotPrefillApi api = await StartAsync(config);
            api.SetSelectedApps(first);
            Task[] workers = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
            {
                for (int round = 0; round < 200; round++)
                {
                    if (worker % 2 == 0)
                    {
                        api.SetSelectedApps(round % 2 == 0 ? second : first);
                        continue;
                    }

                    List<string> read = api.GetSelectedApps();
                    Assert.That(read.SequenceEqual(first) || read.SequenceEqual(second), Is.True,
                        $"A read returned {read.Count} products, which matches neither saved list.");
                }
            })).ToArray();

            await Task.WhenAll(workers);
        }
        finally { Directory.Delete(config, true); }
    }

    [Test]
    public async Task FailedSave_LeavesNoTempFile()
    {
        string config = Directory.CreateTempSubdirectory("riot-config-").FullName;
        string path = Path.Combine(config, "selectedAppsToPrefill.json");
        // A folder in the file's place fails the rename without touching file permissions.
        Directory.CreateDirectory(path);
        try
        {
            using RiotPrefillApi api = await StartAsync(config);
            Assert.Catch<IOException>(() => api.SetSelectedApps(new[] { "valorant" }));
            Assert.That(File.Exists(path + ".tmp"), Is.False);
        }
        finally { Directory.Delete(config, true); }
    }

    // The daemon writes its log into the cache folder, but the log is not cache.
    [Test]
    public void CacheHoldingOnlyTheLog_ReadsEmpty()
    {
        string? previous = FileLogger.LogFilePath;
        string logFile = Path.Combine(AppConfig.CacheDir, "app.log");
        FileLogger.LogFilePath = logFile;
        try
        {
            Directory.Delete(AppConfig.CacheDir, true);
            Directory.CreateDirectory(AppConfig.CacheDir);
            File.WriteAllText(logFile, "a logged line\n");

            ClearCacheResult info = RiotPrefillApi.GetCacheInfo();
            ClearCacheResult cleared = RiotPrefillApi.ClearCache();

            Assert.That(info.FileCount, Is.EqualTo(0));
            Assert.That(info.BytesCleared, Is.EqualTo(0));
            Assert.That(cleared.FileCount, Is.EqualTo(0));
        }
        finally
        {
            FileLogger.LogFilePath = previous;
        }
    }

    [Test]
    public void LineLoggedWhileTheFolderIsDeleted_DoesNotFailTheClear()
    {
        string? previous = FileLogger.LogFilePath;
        string logFile = Path.Combine(AppConfig.CacheDir, "app.log");
        FileLogger.LogFilePath = logFile;
        try
        {
            Directory.Delete(AppConfig.CacheDir, true);
            Directory.CreateDirectory(AppConfig.CacheDir);
            File.WriteAllText(logFile, "a logged line\n");
            File.WriteAllBytes(Path.Combine(AppConfig.CacheDir, "release.manifest"), new byte[] { 1, 2, 3 });
            // The log line puts the log back after the files are gone, so removing the folder itself fails.
            RiotPrefillApi.DeleteDirectory = (path, recursive) =>
            {
                Directory.Delete(path, recursive);
                Directory.CreateDirectory(path);
                File.WriteAllText(logFile, "a logged line\n");
                throw new IOException("Directory not empty");
            };

            ClearCacheResult cleared = RiotPrefillApi.ClearCache();

            Assert.That(cleared.Success, Is.True, cleared.Message);
            Assert.That(cleared.FileCount, Is.EqualTo(1));
            Assert.That(cleared.BytesCleared, Is.EqualTo(3));
        }
        finally
        {
            RiotPrefillApi.DeleteDirectory = Directory.Delete;
            FileLogger.LogFilePath = previous;
        }
    }

    private static async Task<RiotPrefillApi> StartAsync(string config)
    {
        var api = new RiotPrefillApi(NullProgress.Instance, new PrefillProtocol(20),
            () => new HttpClient(), config, config, "127.0.0.1");
        await api.InitializeAsync();
        return api;
    }
}
