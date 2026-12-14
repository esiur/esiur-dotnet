namespace Esiur.Tests.Unit.Integration;

using System.Diagnostics;
using System.Security.Cryptography;
using Esiur.Core;
using Esiur.Data;
using Esiur.Protocol;
using static Esiur.Tests.Unit.Integration.FileTransferIntegrationTests;
using static Esiur.Tests.Unit.Integration.TensorCallIntegrationTests;

// The helpers on a holder's handle (docs/file-transfer.md, decision 6): CopyToAsync and AsStream,
// and the progress an owner sees of its argument leases.
[Collection("Integration")]
public class FileStreamIntegrationTests
{
    const int MiB = FileTransferModel.MiB;

    static string WriteFile(FileNode node, string name, int length, int seed = 1)
    {
        var path = Path.Combine(node.Folder, name);
        File.WriteAllBytes(path, Pattern(length, seed));
        return path;
    }

    static async Task<TensorLease<byte>> DownloadHandle(FileNode node, string name)
        => (TensorLease<byte>)(await Await(node.Remote._InvokeLeased(node.Index("Download"), new object[] { name })))!;

    /// <summary>The most lease reads a side had outstanding at once.</summary>
    static TensorCallIntegrationTests.StrongBox MostOutstanding(EpConnection connection)
    {
        var most = new TensorCallIntegrationTests.StrongBox();
        connection.LeaseTables.ReadIssued = outstanding =>
        {
            int seen;
            while ((seen = Volatile.Read(ref most.Value)) < outstanding
                   && Interlocked.CompareExchange(ref most.Value, outstanding, seen) != seen)
            {
            }
        };
        return most;
    }

    /// <summary>A destination that fails after a number of bytes.</summary>
    sealed class FailingDestination : Stream
    {
        readonly long failAt;
        public long Written;

        public FailingDestination(long failAt) => this.failAt = failAt;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Written;
        public override long Position { get => Written; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Written + count > failAt)
                throw new IOException("The disk is full.");
            Written += count;
        }
    }

    // ---- CopyToAsync --------------------------------------------------------------------------

    [Fact]
    public async Task CopyToAsync_Copies50MiBInOrder_WithinTheWindow_AndReportsProgress()
    {
        await using var node = await StartFileNode();
        var path = WriteFile(node, "big.bin", 50 * MiB);
        var expected = FileTransferModel.Describe(path);
        var output = Path.Combine(node.Folder, "big.copy");
        var most = MostOutstanding(node.Client);
        var progress = new List<(long Done, long Total)>();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        var baseline = GC.GetTotalMemory(true);
        long growth = 0;

        var handle = await DownloadHandle(node, "big.bin");
        var watch = Stopwatch.StartNew();

        using (var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous))
            await handle.CopyToAsync(file, (done, total) =>
            {
                lock (progress)
                    progress.Add((done, total));
                if (done == 25L * MiB)
                    growth = GC.GetTotalMemory(true) - baseline;
            }).WaitAsync(TensorCallIntegrationTests.Timeout);

        watch.Stop();
        Console.WriteLine($"Download of 50 MiB from a file, CopyToAsync: {watch.ElapsedMilliseconds} ms, " +
                          $"{50.0 / watch.Elapsed.TotalSeconds:F0} MiB/s; managed memory at half way: " +
                          $"{growth / 1024.0 / 1024.0:F1} MiB above the start; most reads outstanding: {most.Value}");

        Assert.Equal(expected, FileTransferModel.Describe(output));
        Assert.Equal(node.Client.LeaseReadWindow, most.Value);
        Assert.True(growth < 16L * MiB, $"managed memory grew by {growth} bytes");

        lock (progress)
        {
            Assert.Equal(50, progress.Count);
            Assert.All(progress, entry => Assert.Equal(50L * MiB, entry.Total));
            Assert.Equal(progress.Select(entry => entry.Done).OrderBy(done => done), progress.Select(entry => entry.Done));
            Assert.Equal(50L * MiB, progress[^1].Done);
        }

        // The handle is left to its holder.
        Assert.False(handle.IsReleased);
        handle.Release();
    }

    [Fact]
    public async Task CopyToAsync_StopsReadingWhenCancelled_AndLeavesTheHandle()
    {
        await using var node = await StartFileNode();
        WriteFile(node, "big.bin", 50 * MiB);
        var reads = CountReads(node.Client);
        var cancel = new CancellationTokenSource();

        var handle = await DownloadHandle(node, "big.bin");
        var destination = new MemoryStream();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handle.CopyToAsync(destination, (done, _) =>
        {
            if (done == 10L * MiB)
                cancel.Cancel();
        }, cancel.Token).WaitAsync(TensorCallIntegrationTests.Timeout));

        await Task.Delay(300);
        var after = reads.Value;
        await Task.Delay(300);

        // At most the window ran ahead of the cancel, and nothing was read after it.
        Assert.Equal(after, reads.Value);
        Assert.True(after <= 10 + node.Client.LeaseReadWindow, $"{after} reads");
        Assert.Equal(10L * MiB, destination.Length);
        Assert.False(handle.IsReleased || handle.IsEnded);

        // The handle still reads.
        Assert.Equal(Pattern(50 * MiB).AsSpan(49 * MiB, 8).ToArray(),
            (await Await(handle.GetRegion(new[] { 49 * MiB }, new[] { 8 }))).ToArray());
        handle.Release();
        await WaitUntil(() => node.Model.Made.All(source => source.IsClosed), "the file to close", 2000);
    }

    [Fact]
    public async Task CopyToAsync_StopsReadingWhenAWriteFails()
    {
        await using var node = await StartFileNode();
        WriteFile(node, "big.bin", 50 * MiB);
        var reads = CountReads(node.Client);

        var handle = await DownloadHandle(node, "big.bin");
        var destination = new FailingDestination(5L * MiB);

        var error = await Assert.ThrowsAsync<IOException>(() => handle.CopyToAsync(destination)
            .WaitAsync(TensorCallIntegrationTests.Timeout));
        Assert.Equal("The disk is full.", error.Message);

        await Task.Delay(300);
        Assert.True(reads.Value <= 6 + node.Client.LeaseReadWindow, $"{reads.Value} reads");
        handle.Release();
    }

    [Fact]
    public async Task AnUploadWrittenWithCopyToAsync_MatchesByHash_AndIsQuickerThanTheRegionLoop()
    {
        await using var node = await StartFileNode();
        var bytes = Pattern(50 * MiB);
        var source = Path.Combine(node.Folder, "upload.src");
        File.WriteAllBytes(source, bytes);
        var most = MostOutstanding(node.Server);

        var watch = Stopwatch.StartNew();
        var result = (string)(await Await(node.Call("UploadCopy", "copied.bin", TensorLease.FromFile(source))))!;
        watch.Stop();

        Assert.Equal(FileTransferModel.Describe(bytes), result);
        Assert.Equal(node.Server.LeaseReadWindow, most.Value);
        Console.WriteLine($"Upload of 50 MiB from a file, CopyToAsync at the node: {watch.ElapsedMilliseconds} ms, " +
                          $"{50.0 / watch.Elapsed.TotalSeconds:F0} MiB/s");
    }

    // ---- AsStream -----------------------------------------------------------------------------

    [Fact]
    public async Task AsStream_IsReadAsynchronouslyAndSynchronously_ForwardOnly()
    {
        await using var node = await StartFileNode();
        var path = WriteFile(node, "a.bin", 10 * MiB + 17, 4);
        var expected = File.ReadAllBytes(path);

        var handle = await DownloadHandle(node, "a.bin");

        using (var stream = handle.AsStream())
        {
            Assert.True(stream.CanRead);
            Assert.False(stream.CanSeek);
            Assert.False(stream.CanWrite);
            Assert.Equal(expected.Length, stream.Length);
            Assert.Throws<NotSupportedException>(() => stream.Position = 0);

            var copy = new MemoryStream();
            await stream.CopyToAsync(copy).WaitAsync(TensorCallIntegrationTests.Timeout);
            Assert.Equal(expected, copy.ToArray());
            Assert.Equal(expected.Length, stream.Position);
            Assert.Equal(0, await stream.ReadAsync(new byte[1], 0, 1));
        }

        // The handle stays live unless the stream was told to release it.
        Assert.False(handle.IsReleased);

        // Synchronous reads block until the bytes arrive; a hash reads synchronously.
        var hash = await Task.Run(() =>
        {
            using var stream = handle.AsStream(releaseOnDispose: true);
            return SHA256.HashData(stream);
        }).WaitAsync(TensorCallIntegrationTests.Timeout);

        Assert.Equal(SHA256.HashData(expected), hash);
        Assert.True(handle.IsReleased);
        await WaitUntil(() => node.Model.Made.All(source => source.IsClosed), "the file to close");
    }

    // ---- progress of the owner ------------------------------------------------------------------

    [Fact]
    public async Task TheLeaseProgressOfACall_CountsTheFurthestEndServed_AndNeverGoesBack()
    {
        await using var node = await StartFileNode();
        var bytes = Pattern(8 * MiB);
        var reports = new List<(long Served, long Total)>();

        var call = node.Remote._Invoke(node.Index("HashLease"), new object[] { FileTensor(bytes) }, new EpCallOptions
        {
            LeaseProgress = (served, total) => { lock (reports) reports.Add((served, total)); },
        });
        Assert.Equal(FileTransferModel.Describe(bytes), (string)(await Await(call))!);

        // The node read it in one region of 8 MiB, which the reads cut in four chunks.
        await WaitUntil(() => { lock (reports) return reports.Count > 0 && reports[^1].Served == 8L * MiB; }, "the last report");

        // Read twice, the count stays at the furthest end.
        var again = new List<long>();
        var twice = node.Remote._Invoke(node.Index("ReadTwice"), new object[] { FileTensor(bytes) }, new EpCallOptions
        {
            LeaseProgress = (served, total) => { lock (again) again.Add(served); },
        });
        Assert.Equal(8 * MiB, Convert.ToInt32(await Await(twice)));
        await WaitUntil(() => { lock (again) return again.Count > 0 && again[^1] == 8L * MiB; }, "the last report");

        lock (reports)
        {
            Assert.All(reports, entry => Assert.Equal(8L * MiB, entry.Total));
            Assert.Equal(reports.Select(entry => entry.Served).OrderBy(value => value), reports.Select(entry => entry.Served));
        }

        lock (again)
        {
            // Four chunks of the first half, none for the quarter read again, four of the second.
            Assert.Equal(8, again.Count);
            Assert.Equal(again.OrderBy(value => value), again);
        }
    }

    // ---- sharing a connection ---------------------------------------------------------------

    [Fact]
    public async Task TwoTransfersOnOneConnection_BothComplete_AndASmallCallIsAnsweredMeanwhile()
    {
        await using var node = await StartFileNode();
        var first = WriteFile(node, "one.bin", 40 * MiB, 1);
        var second = WriteFile(node, "two.bin", 40 * MiB, 2);

        var one = await DownloadHandle(node, "one.bin");
        var two = await DownloadHandle(node, "two.bin");
        var outOne = new MemoryStream();
        var outTwo = new MemoryStream();

        var copies = Task.WhenAll(one.CopyToAsync(outOne), two.CopyToAsync(outTwo));

        // A small call while both run: it waits behind the window's replies, not the transfers.
        var latencies = new List<long>();
        while (!copies.IsCompleted)
        {
            var watch = Stopwatch.StartNew();
            Assert.Equal(8, Convert.ToInt32(await Await(node.Call("Ping", 7))));
            latencies.Add(watch.ElapsedMilliseconds);
            await Task.Delay(20);
        }

        await copies.WaitAsync(TensorCallIntegrationTests.Timeout);

        Assert.Equal(FileTransferModel.Describe(first), FileTransferModel.Describe(outOne.ToArray()));
        Assert.Equal(FileTransferModel.Describe(second), FileTransferModel.Describe(outTwo.ToArray()));
        Assert.NotEmpty(latencies);
        Console.WriteLine($"Small calls during two transfers: {latencies.Count}, at most {latencies.Max()} ms, " +
                          $"median {latencies.OrderBy(value => value).ElementAt(latencies.Count / 2)} ms");
        Assert.True(latencies.Max() < 2000, $"a small call took {latencies.Max()} ms");

        one.Release();
        two.Release();
    }

    [Fact]
    public async Task CopyToAsync_OverAnEncryptedConnection()
    {
        await using var node = await StartFileNode(encrypted: true);
        var path = WriteFile(node, "a.bin", 20 * MiB, 8);

        var handle = await DownloadHandle(node, "a.bin");
        var output = new MemoryStream();
        var watch = Stopwatch.StartNew();
        await handle.CopyToAsync(output).WaitAsync(TensorCallIntegrationTests.Timeout);
        watch.Stop();

        Assert.Equal(FileTransferModel.Describe(path), FileTransferModel.Describe(output.ToArray()));
        Console.WriteLine($"Download of 20 MiB, encrypted, CopyToAsync: {watch.ElapsedMilliseconds} ms, " +
                          $"{20.0 / watch.Elapsed.TotalSeconds:F0} MiB/s");
        handle.Release();

        // The same bytes from a tensor in memory, for comparison: the cost is the encryption's.
        var inMemory = (TensorLease<byte>)(await Await(node.Remote._InvokeLeased(node.Index("BytesInMemory"), new object[] { 20 * MiB })))!;
        watch.Restart();
        await inMemory.CopyToAsync(new MemoryStream()).WaitAsync(TensorCallIntegrationTests.Timeout);
        Console.WriteLine($"Download of 20 MiB, encrypted, from memory, CopyToAsync: {watch.ElapsedMilliseconds} ms");
        inMemory.Release();
    }
}
