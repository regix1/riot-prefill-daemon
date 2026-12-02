#nullable enable

using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using RiotPrefill.Handlers;
using RiotPrefill.Models;
using Spectre.Console.Testing;

namespace RiotPrefill.Test;

[TestFixture]
[NonParallelizable]
public sealed class StalledAfterFirstBytesTests
{
    [Test]
    public async Task DownloadQueuedChunks_EveryBundleStallsAfterItsFirstBytes_IsNotReportedAsNeverServing()
    {
        // The cache answers every bundle and sends its first bytes, then each body stalls until the stalled-read
        // timeout ends the read. Bytes of this download arrived, so it must not end with the give-up that says
        // not one byte arrived.
        var bodies = 0;
        using var handler = new DownloadAbandonTests.CountingHandler(_ => true, () =>
        {
            Interlocked.Increment(ref bodies);
            return new StreamContent(new FirstBytesThenStall());
        });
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
            $"the first bytes of each of {Volatile.Read(ref bodies)} bundle requests arrived before its body stalled, and the download ended with: {failure?.Message}");
    }

    /// <summary>
    /// A bundle body whose first read sends 16 bytes and whose next read fails as the stalled-read timeout ends it,
    /// so no real timeout is waited.
    /// </summary>
    private sealed class FirstBytesThenStall : Stream
    {
        private int _reads;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _reads) == 1)
            {
                buffer.Span[..16].Clear();
                return new ValueTask<int>(16);
            }

            return ValueTask.FromException<int>(new TimeoutException("Riot content response stopped sending bytes."));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
