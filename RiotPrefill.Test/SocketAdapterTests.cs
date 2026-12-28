using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using LancachePrefill.Common;
using RiotPrefill.Api;

namespace RiotPrefill.Test;

[TestFixture]
[NonParallelizable]
public sealed class SocketAdapterTests
{
    [Test]
    public async Task SocketReader_HandlesControlRequestWhileConcurrentHandlerIsBlocked()
    {
        var slowStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new SocketServer(0, NullProgress.Instance);
        server.OnCommand = async (request, cancellationToken) =>
        {
            if (request.Type == "slow")
            {
                slowStarted.TrySetResult();
                await releaseSlow.Task.WaitAsync(cancellationToken);
            }

            return new CommandResponse { Id = request.Id, Success = true };
        };

        await server.StartAsync();
        await using var client = await FramedClient.ConnectAsync(server.BoundTcpPort);
        await client.SendAsync(new CommandRequest { Id = "slow-1", Type = "slow" });
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await client.SendAsync(new CommandRequest { Id = "status-1", Type = "status" });

        var status = await client.ReadAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(status.GetProperty("id").GetString(), Is.EqualTo("status-1"));

        releaseSlow.TrySetResult();
        var slow = await client.ReadAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(slow.GetProperty("id").GetString(), Is.EqualTo("slow-1"));

        await server.StopAsync();
    }

    [Test]
    public async Task ClientDisconnect_CancelsAndDrainsDispatchedHandler()
    {
        var handlerStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new SocketServer(0, NullProgress.Instance);
        server.OnCommand = async (request, cancellationToken) =>
        {
            handlerStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return new CommandResponse { Id = request.Id, Success = true };
            }
            catch (OperationCanceledException)
            {
                cancellationObserved.TrySetResult();
                throw;
            }
        };

        await server.StartAsync();
        var client = await FramedClient.ConnectAsync(server.BoundTcpPort);
        await client.SendAsync(new CommandRequest { Id = "slow-1", Type = "slow" });
        await handlerStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await client.DisposeAsync();
        await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await server.StopAsync();
    }

    [Test]
    public void SocketProgress_UsesSharedDefaultAndDebugLogPolicy()
    {
        var normalLines = new List<string>();
        var normal = new SocketCommandInterface.SocketProgress(
            normalLines.Add,
            DaemonLogLevel.Info);

        normal.OnLog(LogLevel.Debug, "hidden");
        normal.OnLog(LogLevel.Info, "information");
        normal.OnLog(LogLevel.Warning, "warning");
        normal.OnLog(LogLevel.Error, "error");

        Assert.That(normalLines.Any(line => line.Contains("hidden", StringComparison.Ordinal)), Is.False);
        Assert.That(normalLines.Any(line => line.Contains("information", StringComparison.Ordinal)), Is.True);
        Assert.That(normalLines.Any(line => line.Contains("warning", StringComparison.Ordinal)), Is.True);
        Assert.That(normalLines.Any(line => line.Contains("error", StringComparison.Ordinal)), Is.True);

        var debugLines = new List<string>();
        var debug = new SocketCommandInterface.SocketProgress(
            debugLines.Add,
            DaemonLogLevel.Debug);
        debug.OnLog(LogLevel.Debug, "visible");

        Assert.That(debugLines.Any(line => line.Contains("visible", StringComparison.Ordinal)), Is.True);
    }

    [Test]
    public async Task SocketProgress_ErrorBroadcastsFailedState()
    {
        await using var server = new SocketServer(0, NullProgress.Instance);
        server.OnCommand = (request, _) => Task.FromResult(new CommandResponse { Id = request.Id, Success = true });
        await server.StartAsync();
        await using var client = await FramedClient.ConnectAsync(server.BoundTcpPort);
        await client.SendAsync(new CommandRequest { Id = "status-1", Type = "status" });
        var status = await client.ReadAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(status.GetProperty("id").GetString(), Is.EqualTo("status-1"));

        new SocketCommandInterface.SocketProgress(_ => { }, DaemonLogLevel.Info) { SocketServer = server }
            .OnError("failure");

        var progress = await client.ReadAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(progress.GetProperty("type").GetString(), Is.EqualTo("progress"));
        Assert.That(progress.GetProperty("data").GetProperty("state").GetString(), Is.EqualTo("failed"));

        await server.StopAsync();
    }

    [Test]
    public async Task StopAndDispose_WithHeldPrefillAndHeldCommand_CompletesWithinStopLimit()
    {
        string tempDir = Directory.CreateTempSubdirectory("riot-stop-limit-").FullName;
        using var handler = new HeldRequests();
        var protocol = new PrefillProtocol(20, "2", "20");
        var commands = new SocketCommandInterface(
            0,
            protocol,
            () => new HttpClient(handler, false),
            tempDir,
            tempDir,
            "127.0.0.1");
        FramedClient client = null;
        Task stopAndDispose = Task.CompletedTask;
        try
        {
            await commands.StartAsync();
            client = await FramedClient.ConnectAsync(commands.BoundTcpPort);

            string prefillId = Guid.NewGuid().ToString();
            await client.SendAsync(new CommandRequest
            {
                Id = prefillId,
                Type = "prefill",
                Parameters = new Dictionary<string, string>
                {
                    ["protocolVersion"] = "2",
                    ["daemonInstanceId"] = protocol.DaemonInstanceId,
                    ["appIds"] = JsonSerializer.Serialize(new List<string> { "valorant" }, DaemonSerializationContext.Default.ListString),
                    ["maxConcurrency"] = "1"
                }
            });

            using (var acceptTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                while (true)
                {
                    JsonElement message = await client.ReadAsync(acceptTimeout.Token);
                    if (message.TryGetProperty("id", out JsonElement id) && id.GetString() == prefillId)
                    {
                        Assert.That(message.GetProperty("success").GetBoolean(), Is.True, message.ToString());
                        Assert.That(message.GetProperty("data").GetProperty("state").GetString(), Is.EqualTo("running"));
                        break;
                    }
                }
            }

            string statusId = Guid.NewGuid().ToString();
            string cachedApps = JsonSerializer.Serialize(
                new List<CachedAppInput> { new() { AppId = "league_of_legends", Revision = "old.manifest|en" } },
                DaemonSerializationContext.Default.ListCachedAppInput);
            await client.SendAsync(new CommandRequest
            {
                Id = statusId,
                Type = "check-cache-status",
                Parameters = new Dictionary<string, string>
                {
                    ["cachedApps"] = cachedApps
                }
            });

            await Task.WhenAll(handler.PrefillHeld.Task, handler.CommandHeld.Task)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(handler.PrefillHeld.Task.IsCompleted, Is.True);
            Assert.That(handler.CommandHeld.Task.IsCompleted, Is.True);

            Stopwatch timer = Stopwatch.StartNew();
            stopAndDispose = Task.Run(async () =>
            {
                await commands.StopAsync();
                commands.Dispose();
            });
            await stopAndDispose.WaitAsync(TimeSpan.FromSeconds(10));
            timer.Stop();

            Assert.That(timer.Elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(5)));
            Assert.That(timer.Elapsed, Is.LessThan(TimeSpan.FromSeconds(7)));
        }
        finally
        {
            handler.Release.TrySetResult();
            if (!stopAndDispose.IsCompleted)
            {
                try
                {
                    await stopAndDispose.WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (TimeoutException)
                {
                }
            }
            if (client != null)
            {
                await client.DisposeAsync();
            }
            commands.Dispose();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Test]
    public async Task ClearCache_WhileCheckCacheStatusWaitsOnServer_ReturnsCacheInUse()
    {
        string tempDir = Directory.CreateTempSubdirectory("riot-cache-check-clear-").FullName;
        Directory.CreateDirectory(AppConfig.CacheDir);
        string marker = Path.Combine(AppConfig.CacheDir, "held-" + Guid.NewGuid().ToString("N") + ".bin");
        await File.WriteAllBytesAsync(marker, new byte[] { 1 });

        using var handler = new HeldRequests();
        var protocol = new PrefillProtocol(20, "2", "20");
        var commands = new SocketCommandInterface(
            0,
            protocol,
            () => new HttpClient(handler, false),
            tempDir,
            tempDir,
            "127.0.0.1");
        FramedClient checkClient = null;
        FramedClient clearClient = null;
        try
        {
            await commands.StartAsync();
            checkClient = await FramedClient.ConnectAsync(commands.BoundTcpPort);
            clearClient = await FramedClient.ConnectAsync(commands.BoundTcpPort);

            string statusId = Guid.NewGuid().ToString();
            string cachedApps = JsonSerializer.Serialize(
                new List<CachedAppInput> { new() { AppId = "league_of_legends", Revision = "old.manifest|en" } },
                DaemonSerializationContext.Default.ListCachedAppInput);
            await checkClient.SendAsync(new CommandRequest
            {
                Id = statusId,
                Type = "check-cache-status",
                Parameters = new Dictionary<string, string>
                {
                    ["cachedApps"] = cachedApps
                }
            });

            await handler.CommandHeld.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await clearClient.SendAsync(new CommandRequest
            {
                Id = "clear-during-check",
                Type = "clear-cache"
            });

            JsonElement clearReply;
            using (var replyTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                while (true)
                {
                    JsonElement message = await clearClient.ReadAsync(replyTimeout.Token);
                    if (message.TryGetProperty("id", out JsonElement id) && id.GetString() == "clear-during-check")
                    {
                        clearReply = message;
                        break;
                    }
                }
            }

            Assert.That(clearReply.GetProperty("success").GetBoolean(), Is.False, clearReply.ToString());
            Assert.That(
                clearReply.TryGetProperty("errorCode", out JsonElement errorCode) ? errorCode.GetString() : null,
                Is.EqualTo("cache-in-use"),
                clearReply.ToString());
            Assert.That(File.Exists(marker), Is.True);

            handler.Release.TrySetResult();
            using (var statusTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                while (true)
                {
                    JsonElement message = await checkClient.ReadAsync(statusTimeout.Token);
                    if (message.TryGetProperty("id", out JsonElement id) && id.GetString() == statusId)
                    {
                        Assert.That(message.GetProperty("success").GetBoolean(), Is.True, message.ToString());
                        break;
                    }
                }
            }
        }
        finally
        {
            handler.Release.TrySetResult();
            if (checkClient != null)
            {
                await checkClient.DisposeAsync();
            }
            if (clearClient != null)
            {
                await clearClient.DisposeAsync();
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

    private sealed class HeldRequests : HttpMessageHandler
    {
        public TaskCompletionSource PrefillHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CommandHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string query = request.RequestUri?.Query ?? string.Empty;
            if (query.Contains("valorant", StringComparison.Ordinal))
            {
                PrefillHeld.TrySetResult();
                await Release.Task;
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            if (query.Contains("league_of_legends", StringComparison.Ordinal))
            {
                CommandHeld.TrySetResult();
                await Release.Task;
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }
    }

    internal sealed class FramedClient : IAsyncDisposable
    {
        private readonly TcpClient _client;
        private readonly NetworkStream _stream;

        private FramedClient(TcpClient client)
        {
            _client = client;
            _stream = client.GetStream();
        }

        public static async Task<FramedClient> ConnectAsync(int port)
        {
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            return new FramedClient(client);
        }

        public async Task SendAsync(CommandRequest request)
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(
                request,
                DaemonSerializationContext.Default.CommandRequest);
            var length = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(length, payload.Length);
            await _stream.WriteAsync(length);
            await _stream.WriteAsync(payload);
            await _stream.FlushAsync();
        }

        public async Task<JsonElement> ReadAsync(CancellationToken cancellationToken = default)
        {
            var length = new byte[sizeof(int)];
            await _stream.ReadExactlyAsync(length, cancellationToken);
            var payload = new byte[BinaryPrimitives.ReadInt32LittleEndian(length)];
            await _stream.ReadExactlyAsync(payload, cancellationToken);
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.Clone();
        }

        public ValueTask DisposeAsync()
        {
            _stream.Dispose();
            _client.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
