#nullable enable

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace RiotPrefill.Test;

[TestFixture]
[NonParallelizable]
[Platform(Exclude = "Win")]
public sealed class StopSignalTests
{
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ExitLimit = TimeSpan.FromSeconds(10);

    [Test]
    public async Task StopSignal_ExitsWithCodeZero()
    {
        await RunSignalTestAsync(sendTwice: false);
    }

    [Test]
    public async Task SecondStopSignalDuringStop_ExitsWithCodeZero()
    {
        await RunSignalTestAsync(sendTwice: true);
    }

    private static async Task RunSignalTestAsync(bool sendTwice)
    {
        string tempDir = Directory.CreateTempSubdirectory("riot-sigterm-").FullName;
        string daemonDll = Path.Combine(TestContext.CurrentContext.TestDirectory, "RiotPrefill.dll");
        var stdout = new ConcurrentQueue<string>();
        var stderr = new ConcurrentQueue<string>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var daemonStart = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        daemonStart.ArgumentList.Add(daemonDll);
        daemonStart.Environment["PREFILL_SOCKET_PATH"] = Path.Combine(tempDir, "daemon.sock");
        daemonStart.Environment["HOME"] = tempDir;
        daemonStart.Environment["LANCACHE_IP"] = "127.0.0.1";
        daemonStart.Environment.Remove("XDG_CACHE_HOME");
        daemonStart.Environment.Remove("PREFILL_MAX_LIFETIME_SECONDS");
        daemonStart.Environment.Remove("PREFILL_TCP_PORT");

        using var daemon = new Process { StartInfo = daemonStart };
        daemon.OutputDataReceived += (_, args) =>
        {
            if (args.Data == null) return;
            stdout.Enqueue(args.Data);
            if (args.Data.Contains("Daemon started. Waiting for connections...", StringComparison.Ordinal))
            {
                ready.TrySetResult();
            }
        };
        daemon.ErrorDataReceived += (_, args) =>
        {
            if (args.Data != null) stderr.Enqueue(args.Data);
        };

        try
        {
            Assert.That(daemon.Start(), Is.True, "Failed to start RiotPrefill daemon process.");
            daemon.BeginOutputReadLine();
            daemon.BeginErrorReadLine();

            using (var startTimeout = new CancellationTokenSource(StartLimit))
            {
                Task exitedEarly = daemon.WaitForExitAsync(startTimeout.Token);
                Task firstCompleted = await Task.WhenAny(ready.Task, exitedEarly);
                if (firstCompleted != ready.Task)
                {
                    await exitedEarly;
                    daemon.WaitForExit();
                    Assert.Fail($"Daemon exited before ready (code {daemon.ExitCode}).\nSTDOUT:\n{string.Join('\n', stdout)}\nSTDERR:\n{string.Join('\n', stderr)}");
                }
            }

            await SendTermSignalAsync(daemon.Id, sendTwice);

            using (var exitTimeout = new CancellationTokenSource(ExitLimit))
            {
                await daemon.WaitForExitAsync(exitTimeout.Token);
            }
            daemon.WaitForExit();

            string output = $"STDOUT:\n{string.Join('\n', stdout)}\nSTDERR:\n{string.Join('\n', stderr)}";
            Assert.That(daemon.ExitCode, Is.EqualTo(0), output);
            Assert.That(stdout, Has.Some.EqualTo("Daemon stopped."), output);
        }
        finally
        {
            if (!daemon.HasExited)
            {
                daemon.Kill(entireProcessTree: true);
                daemon.WaitForExit();
            }
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    private static async Task SendTermSignalAsync(int processId, bool sendTwice)
    {
        // The test container has no external kill binary; invoke the shell builtin.
        string command = sendTwice
            ? $"kill -TERM {processId} || exit 1; kill -TERM {processId} || true"
            : $"kill -TERM {processId}";

        var signalStart = new ProcessStartInfo("/bin/sh")
        {
            RedirectStandardError = true,
            UseShellExecute = false
        };
        signalStart.ArgumentList.Add("-c");
        signalStart.ArgumentList.Add(command);

        using var signalProcess = new Process { StartInfo = signalStart };
        Assert.That(signalProcess.Start(), Is.True, "Failed to start /bin/sh to send SIGTERM.");
        string errorOutput = await signalProcess.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await signalProcess.WaitForExitAsync(timeout.Token);
        Assert.That(signalProcess.ExitCode, Is.EqualTo(0), $"Failed to send SIGTERM: {errorOutput}");
    }
}
