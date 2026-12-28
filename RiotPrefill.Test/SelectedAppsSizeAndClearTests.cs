#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using LancachePrefill.Common;
using RiotPrefill.Api;

namespace RiotPrefill.Test;

[TestFixture]
[NonParallelizable]
public sealed class SelectedAppsSizeAndClearTests
{
    [Test]
    public async Task PrefillAndClearCache_WhileSelectedAppsStatusWaitsOnServer_DoNotQueueAndGuardCache()
    {
        string tempDir = Directory.CreateTempSubdirectory("riot-size-concurrency-").FullName;
        Directory.CreateDirectory(AppConfig.CacheDir);
        string marker = Path.Combine(AppConfig.CacheDir, "held-" + Guid.NewGuid().ToString("N") + ".bin");
        await File.WriteAllBytesAsync(marker, new byte[] { 1 });

        using var localRequests = new ConcurrentPrefillTests.LocalRequests();
        using var gate = new ReleaseLookupGate(localRequests, "valorant");
        var protocol = new PrefillProtocol(20, "2", "20");
        var commands = new SocketCommandInterface(
            0,
            protocol,
            () => new HttpClient(gate, false),
            tempDir,
            tempDir,
            "127.0.0.1");

        SocketAdapterTests.FramedClient? sizeClient = null;
        SocketAdapterTests.FramedClient? workClient = null;
        try
        {
            await commands.StartAsync();
            sizeClient = await SocketAdapterTests.FramedClient.ConnectAsync(commands.BoundTcpPort);
            workClient = await SocketAdapterTests.FramedClient.ConnectAsync(commands.BoundTcpPort);

            await workClient.SendAsync(new CommandRequest
            {
                Id = "select-1",
                Type = "set-selected-apps",
                Parameters = new Dictionary<string, string>
                {
                    ["appIds"] = "[\"valorant\"]"
                }
            });
            JsonElement selectReply = await workClient.ReadReplyAsync("select-1", TimeSpan.FromSeconds(5));
            Assert.That(selectReply.GetProperty("success").GetBoolean(), Is.True, selectReply.ToString());

            await sizeClient.SendAsync(new CommandRequest
            {
                Id = "size-1",
                Type = "get-selected-apps-status"
            });
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            string prefillId = Guid.NewGuid().ToString();
            await workClient.SendAsync(new CommandRequest
            {
                Id = prefillId,
                Type = "prefill",
                Parameters = new Dictionary<string, string>
                {
                    ["protocolVersion"] = "2",
                    ["daemonInstanceId"] = protocol.DaemonInstanceId,
                    ["appIds"] = "[\"league_of_legends\"]",
                    ["maxConcurrency"] = "1"
                }
            });

            JsonElement prefillReply;
            try
            {
                prefillReply = await workClient.ReadReplyAsync(prefillId, TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException)
            {
                Assert.Fail("prefill was blocked behind a running get-selected-apps-status request.");
                return;
            }

            Assert.That(prefillReply.GetProperty("success").GetBoolean(), Is.True, prefillReply.ToString());
            Assert.That(prefillReply.GetProperty("data").GetProperty("state").GetString(), Is.EqualTo("running"));

            localRequests.Bodies["league_of_legends"].Release.TrySetResult();
            using (var drainTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                while (true)
                {
                    drainTimeout.Token.ThrowIfCancellationRequested();
                    string statusId = "status-" + Guid.NewGuid().ToString("N");
                    await workClient.SendAsync(new CommandRequest
                    {
                        Id = statusId,
                        Type = "status"
                    });
                    JsonElement statusReply = await workClient.ReadReplyAsync(statusId, TimeSpan.FromSeconds(5), drainTimeout.Token);
                    if (statusReply.GetProperty("data").GetProperty("activeOperations").GetArrayLength() == 0)
                    {
                        break;
                    }
                    await Task.Yield();
                }
            }

            await workClient.SendAsync(new CommandRequest
            {
                Id = "clear-1",
                Type = "clear-cache"
            });
            JsonElement clearReply;
            try
            {
                clearReply = await workClient.ReadReplyAsync("clear-1", TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException)
            {
                Assert.Fail("clear-cache was blocked behind a running get-selected-apps-status request.");
                return;
            }

            Assert.That(clearReply.GetProperty("success").GetBoolean(), Is.False,
                $"clear-cache ran during get-selected-apps-status: {clearReply}");
            Assert.That(
                clearReply.TryGetProperty("errorCode", out JsonElement errorCode) ? errorCode.GetString() : null,
                Is.EqualTo("cache-in-use"),
                clearReply.ToString());
            Assert.That(File.Exists(marker), Is.True, "clear-cache deleted cache files during get-selected-apps-status.");

            gate.Release.TrySetResult();
            JsonElement sizeReply = await sizeClient.ReadReplyAsync("size-1", TimeSpan.FromSeconds(5));
            Assert.That(sizeReply.GetProperty("success").GetBoolean(), Is.True, sizeReply.ToString());
            Assert.That(sizeReply.GetProperty("data").GetProperty("totalDownloadSize").GetInt64(), Is.GreaterThan(0));
        }
        finally
        {
            gate.Release.TrySetResult();
            localRequests.ReleaseAll();
            if (sizeClient != null)
            {
                await sizeClient.DisposeAsync();
            }
            if (workClient != null)
            {
                await workClient.DisposeAsync();
            }
            await commands.StopAsync();
            commands.Dispose();
            if (File.Exists(marker))
            {
                File.Delete(marker);
            }
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    private sealed class ReleaseLookupGate : DelegatingHandler
    {
        private readonly string _product;

        public ReleaseLookupGate(HttpMessageHandler inner, string product) : base(inner)
        {
            _product = product;
        }

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Uri? uri = request.RequestUri;
            if (uri != null
                && uri.Host == "clientconfig.rpg.riotgames.com"
                && uri.Query.Contains(_product, StringComparison.Ordinal))
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }
}
