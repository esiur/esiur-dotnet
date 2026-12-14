namespace Esiur.Tests.Unit.Integration;

using System.Diagnostics;
using Esiur.Core;
using Esiur.Data;
using Esiur.Net.Packets;
using Esiur.Protocol;
using static Esiur.Tests.Unit.Integration.FileTransferIntegrationTests;
using static Esiur.Tests.Unit.Integration.TensorCallIntegrationTests;

// Leases served from a file or a stream (docs/file-transfer.md, decisions 3 and 4): what the peer
// sees, when the file is closed, what is counted, and what a read that fails at the source does.
[Collection("Integration")]
public class FileSourceIntegrationTests
{
    const int MiB = FileTransferModel.MiB;

    static string WriteFile(FileNode node, string name, int length, int seed = 1)
    {
        var path = Path.Combine(node.Folder, name);
        File.WriteAllBytes(path, Pattern(length, seed));
        return path;
    }

    /// <summary>Whether nothing holds the file open: on Windows an open handle refuses this.</summary>
    static bool Unlocked(string path)
    {
        try
        {
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    static TensorSource Made(FileNode node, int index = 0)
    {
        lock (node.Model.Made)
            return node.Model.Made[index];
    }

    static async Task<TensorLease<byte>> DownloadHandle(FileNode node, string function, params object[] arguments)
        => (TensorLease<byte>)(await Await(node.Remote._InvokeLeased(node.Index(function), arguments)))!;

    static async Task<byte[]> ReadAll(TensorLease<byte> handle)
    {
        var length = (int)handle.Head.Shape[0];
        var bytes = new byte[length];

        for (var offset = 0; offset < length; offset += MiB)
        {
            var size = Math.Min(MiB, length - offset);
            var region = await Await(handle.GetRegion(new[] { offset }, new[] { size }));
            region.Span.CopyTo(bytes.AsSpan(offset));
        }

        return bytes;
    }

    // ---- what the peer sees -----------------------------------------------------------------

    /// <summary>The <c>Leased</c> reply and the region replies a node sends for a result, callback ids masked.</summary>
    static async Task<byte[][]> ServedPackets(string function)
    {
        await using var node = await StartFileNode();
        node.Server.InlineTensorLimit = 64;
        var sent = Capture(node.Server);

        var handle = await DownloadHandle(node, function, 3 * MiB);
        Assert.Equal(Pattern(3 * MiB), await ReadAll(handle));
        handle.Release();
        await WaitUntil(() => node.Server.LeaseTables.OwnedCount == 0, "the release to reach the node");

        return Snapshot(sent)
            .Where(packet => packet[0] >> 6 == 2 && packet.Length > 16)
            .Select(packet =>
            {
                var masked = (byte[])packet.Clone();
                Array.Clear(masked, 1, 4);
                return masked;
            })
            .ToArray();
    }

    [Fact]
    public async Task ASourceLease_IsIndistinguishableOnTheWire_FromATensorLease()
    {
        var fromSource = await ServedPackets("Bytes");
        var fromTensor = await ServedPackets("BytesInMemory");

        // A Leased reply with the head UInt8[3145728], then three region replies of 1 MiB.
        Assert.Equal(4, fromSource.Length);
        Assert.Equal(0xA0 | (byte)EpPacketReply.Leased, fromSource[0][0]);
        Assert.Equal(fromTensor.Length, fromSource.Length);
        for (var i = 0; i < fromSource.Length; i++)
            Assert.Equal(fromTensor[i], fromSource[i]);
    }

    // ---- a file result ------------------------------------------------------------------------

    [Fact]
    public async Task A50MiBFileResult_IsReadWholeAndInPart_AndTheNodeHoldsNoCopyOfIt()
    {
        await using var node = await StartFileNode();
        var path = WriteFile(node, "big.bin", 50 * MiB);
        var expected = FileTransferModel.Describe(path);
        var output = Path.Combine(node.Folder, "big.copy");

        GC.Collect();
        GC.WaitForPendingFinalizers();
        var baseline = GC.GetTotalMemory(true);

        var handle = await DownloadHandle(node, "Download", "big.bin");
        Assert.Equal(new TensorHead(TruIdentifier.UInt8, 50 * MiB).ToString(), handle.Head.ToString());

        // The node counts no byte of it, and one lease.
        Assert.Equal(0, node.Server.LeaseTables.OwnedResultBytes);
        Assert.Equal(1, node.Server.LeaseTables.CountedLeases);
        Assert.Null(Assert.Single(node.Server.LeaseTables.OwnedTensors));

        // In part, out of order.
        var part = await Await(handle.GetRegion(new[] { 10 * MiB + 3 }, new[] { 100 }));
        Assert.Equal(Pattern(50 * MiB).AsSpan(10 * MiB + 3, 100).ToArray(), part.ToArray());

        long growth = 0;
        var watch = Stopwatch.StartNew();
        using (var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous))
        {
            for (var offset = 0; offset < 50 * MiB; offset += MiB)
            {
                var region = await Await(handle.GetRegion(new[] { offset }, new[] { MiB }));
                await file.WriteAsync(region.Data);

                if (offset == 25 * MiB)
                    growth = GC.GetTotalMemory(true) - baseline;
            }
        }
        watch.Stop();

        Assert.Equal(expected, FileTransferModel.Describe(output));
        Console.WriteLine($"Download of 50 MiB from a file, region loop: {watch.ElapsedMilliseconds} ms, " +
                          $"{50.0 / watch.Elapsed.TotalSeconds:F0} MiB/s; managed memory at half way: " +
                          $"{growth / 1024.0 / 1024.0:F1} MiB above the start");

        // Both sides in this process: a node that held the file, or a copy of it, would be 50 MiB up.
        Assert.True(growth < 16L * MiB, $"managed memory grew by {growth} bytes");

        handle.Release();
        await WaitUntil(() => Made(node).IsClosed, "the file to close");
        Assert.Equal(1, Made(node).ClosedCount);
        Assert.True(Unlocked(path));
    }

    [Fact]
    public async Task AnEmptyFile_IsAnsweredInlineAsAnEmptyTensor_AndItsFileIsClosed()
    {
        await using var node = await StartFileNode();
        var path = Path.Combine(node.Folder, "empty.bin");
        File.WriteAllBytes(path, Array.Empty<byte>());
        var sent = Capture(node.Server);

        var result = await Await(node.Remote._InvokeLeased(node.Index("Download"), new object[] { "empty.bin" }));

        var tensor = Assert.IsType<Tensor<byte>>(result);
        Assert.Equal(new[] { 0 }, tensor.ShapeArray);
        Assert.DoesNotContain(Snapshot(sent), packet => packet[0] == (0xA0 | (byte)EpPacketReply.Leased));
        Assert.Equal(0, node.Server.LeaseTables.OwnedCount);
        Assert.True(Made(node).IsClosed);
        Assert.True(Unlocked(path));
    }

    // ---- the file is closed on every way a lease ends --------------------------------------------

    [Fact]
    public async Task TheFileOfAResultLease_IsClosedWhenTheHolderReleasesIt()
    {
        await using var node = await StartFileNode();
        var path = WriteFile(node, "a.bin", 3 * MiB);

        var handle = await DownloadHandle(node, "Download", "a.bin");
        Assert.False(Unlocked(path));
        await Await(handle.GetRegion(new[] { 0 }, new[] { 10 }));

        handle.Release();
        await WaitUntil(() => Made(node).IsClosed, "the file to close");
        Assert.Equal(1, Made(node).ClosedCount);
        Assert.True(Unlocked(path));
    }

    [Fact]
    public async Task TheFileOfAResultLease_IsClosedAtLeaseIdleTimeout()
    {
        await using var node = await StartFileNode();
        node.Server.LeaseIdleTimeout = TimeSpan.FromMilliseconds(200);
        var path = WriteFile(node, "a.bin", 3 * MiB);

        var handle = await DownloadHandle(node, "Download", "a.bin");

        await WaitUntil(() => handle.IsEnded, "the idle timeout");
        Assert.Equal((ushort)ExceptionCode.Timeout, handle.EndCode);
        Assert.True(Made(node).IsClosed);
        Assert.Equal(1, Made(node).ClosedCount);
        Assert.True(Unlocked(path));
    }

    [Fact]
    public async Task TheFileOfAResultLease_IsClosedWhenTheConnectionCloses()
    {
        await using var node = await StartFileNode();
        var path = WriteFile(node, "a.bin", 3 * MiB);

        await DownloadHandle(node, "Download", "a.bin");
        node.Client.Close();

        await WaitUntil(() => Made(node).IsClosed, "the file to close");
        Assert.Equal(1, Made(node).ClosedCount);
        Assert.True(Unlocked(path));
    }

    [Fact]
    public async Task AFileResultThatResolvesAfterTheSessionEnded_IsClosedAndNotLeased()
    {
        await using var node = await StartFileNode();
        var path = WriteFile(node, "a.bin", 3 * MiB);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        node.Model.Gate = gate;

        var call = node.Remote._InvokeLeased(node.Index("Gated"), new object[] { "a.bin" });
        await Task.Delay(100);
        node.Client.Close();
        await Failure(call);
        await WaitUntil(() => !node.Server.IsConnected, "the node's end to close");

        gate.SetResult();
        await WaitUntil(() => { lock (node.Model.Made) return node.Model.Made.Count == 1; }, "the function to return");
        await WaitUntil(() => Made(node).IsClosed, "the file to close");
        Assert.Equal(1, Made(node).ClosedCount);
        Assert.Equal(0, node.Server.LeaseTables.OwnedCount);
        Assert.True(Unlocked(path));
    }

    [Fact]
    public async Task AFileResultThatCannotBeComposed_IsAnsweredAndItsFileClosed()
    {
        await using var node = await StartFileNode();
        var path = WriteFile(node, "a.bin", 3 * MiB);

        var error = await Failure(node.Call("BrokenRecord", "a.bin"));

        Assert.Contains("The name cannot be read.", error.Message);

        // Closed when the answer is done, which the caller may see first.
        await WaitUntil(() => Made(node).IsClosed, "the file to close");
        Assert.Equal(1, Made(node).ClosedCount);
        Assert.Equal(0, node.Server.LeaseTables.OwnedCount);
        Assert.True(Unlocked(path));
    }

    [Fact]
    public async Task ASourceArgument_IsServedFromItsFile_AndClosedAtTheEndOfTheCall()
    {
        await using var node = await StartFileNode();
        var path = Path.Combine(node.Folder, "upload.src");
        var bytes = Pattern(20 * MiB, 7);
        File.WriteAllBytes(path, bytes);

        var source = TensorLease.FromFile(path);
        var served = new List<long>();
        source.Progress = (done, total) => { lock (served) served.Add(done); };

        Assert.Equal(FileTransferModel.Describe(bytes), (string)(await Await(node.Call("Upload", "b.bin", source)))!);

        Assert.True(source.IsClosed);
        Assert.Equal(1, source.ClosedCount);
        Assert.True(Unlocked(path));
        Assert.Equal(20L * MiB, source.ServedBytes);
        lock (served)
        {
            Assert.Equal(20, served.Count);
            Assert.Equal(served.OrderBy(value => value), served);
        }

        // Disposing it after the call does nothing more.
        source.Dispose();
        Assert.Equal(1, source.ClosedCount);
    }

    [Fact]
    public async Task ASourceStreamArgument_IsDisposedOrLeftOpenAsLeaveOpenSays()
    {
        await using var node = await StartFileNode();
        var bytes = Pattern(5 * MiB, 3);

        var owned = new MemoryStream(bytes);
        Assert.Equal(FileTransferModel.Describe(bytes),
            (string)(await Await(node.Call("Upload", "owned.bin", TensorLease.FromStream(owned, bytes.Length))))!);
        Assert.False(owned.CanRead);

        var kept = new MemoryStream(bytes);
        var source = TensorLease.FromStream(kept, bytes.Length, leaveOpen: true);
        Assert.Equal(FileTransferModel.Describe(bytes), (string)(await Await(node.Call("Upload", "kept.bin", source)))!);
        Assert.True(source.IsClosed);
        Assert.True(kept.CanRead);

        // From the stream's position: the last 1 MiB of it.
        kept.Position = 4 * MiB;
        Assert.Equal(FileTransferModel.Describe(bytes.AsSpan(4 * MiB)),
            (string)(await Await(node.Call("Upload", "tail.bin", TensorLease.FromStream(kept, MiB, leaveOpen: true))))!);
    }

    [Fact]
    public async Task ASourceArgumentOfACallThatIsNotSent_IsClosed()
    {
        await using var node = await StartFileNode();
        var source = TensorLease.FromStream(new MemoryStream(Pattern(MiB)), MiB);
        var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        var error = await Failure(node.Remote._Invoke(node.Index("Upload"), new object[] { "x.bin", source },
            new EpCallOptions { CancellationToken = cancelled.Token }));

        Assert.Equal(ExceptionCode.Cancelled, error.Code);
        Assert.True(source.IsClosed);
    }

    [Fact]
    public async Task ASourceArgumentAboveMaximumBytes_IsRefusedBeforeAnyRead_AndClosed()
    {
        await using var node = await StartFileNode();
        var reads = CountReads(node.Server);
        var small = TensorLease.FromStream(new MemoryStream(Pattern(1024)), 1024);
        var large = TensorLease.FromStream(new MemoryStream(Pattern(1025)), 1025);

        Assert.Equal(FileTransferModel.Describe(Pattern(1024)), (string)(await Await(node.Call("Small", small)))!);

        var error = await Failure(node.Call("Small", large));
        Assert.Equal(ExceptionCode.ParserLimitExceeded, error.Code);
        Assert.Equal(1, reads.Value);
        Assert.True(small.IsClosed);
        Assert.True(large.IsClosed);
        Assert.Equal(0L, large.ServedBytes);
    }

    // ---- accounting ---------------------------------------------------------------------------

    [Fact]
    public async Task ASourceResult_CountsNoBytesAgainstMaximumLeasedBytes_AndOneAgainstMaximumLeases()
    {
        await using var node = await StartFileNode();
        WriteFile(node, "a.bin", 3 * MiB);
        node.Server.MaximumLeasedBytes = 1;
        node.Server.MaximumLeases = 1;

        var first = await DownloadHandle(node, "Download", "a.bin");

        var error = await Failure(node.Remote._InvokeLeased(node.Index("Download"), new object[] { "a.bin" }));
        Assert.Equal(ErrorType.Exception, error.Type);
        Assert.Equal(ExceptionCode.ParserLimitExceeded, error.Code);
        Assert.Contains("MaximumLeases (1)", error.Message);

        // The refused one is closed; the first still serves.
        await WaitUntil(() => Made(node, 1).IsClosed, "the refused file to close");
        Assert.False(Made(node, 0).IsClosed);
        Assert.Equal(Pattern(3 * MiB), await ReadAll(first));

        first.Release();
        await WaitUntil(() => Made(node, 0).IsClosed, "the file to close");
    }

    // ---- reads that fail at the source -------------------------------------------------------

    [Fact]
    public async Task ASourceReadThatThrows_IsAnsweredTransferFailedWithoutItsText_AndEndsTheLease()
    {
        await using var node = await StartFileNode();

        var handle = await DownloadHandle(node, "Broken", 2 * MiB);
        var error = await Failure(handle.GetRegion(new[] { 0 }, new[] { 16 }));

        Assert.Equal(ExceptionCode.TransferFailed, error.Code);
        Assert.DoesNotContain("secret", error.Message);
        Assert.DoesNotContain("attachment", error.Message);
        await WaitUntil(() => handle.IsEnded, "the owner to end the lease");
        Assert.Equal((ushort)ExceptionCode.TransferFailed, handle.EndCode);
        Assert.True(Made(node).IsClosed);
        Assert.Equal(0, node.Server.LeaseTables.OwnedCount);
    }

    [Fact]
    public async Task ASourceThatBecomesShorterThanItsLength_FailsTheReadPastItsEnd_AndEndsTheLease()
    {
        await using var node = await StartFileNode();

        var handle = await DownloadHandle(node, "Shrinking", 2 * MiB);
        Assert.Equal(Pattern(2 * MiB).AsSpan(0, 16).ToArray(), (await Await(handle.GetRegion(new[] { 0 }, new[] { 16 }))).ToArray());

        node.Model.ShrinkingStream!.SetLength(MiB);

        var error = await Failure(handle.GetRegion(new[] { MiB }, new[] { 16 }));
        Assert.Equal(ExceptionCode.TransferFailed, error.Code);
        await WaitUntil(() => handle.IsEnded, "the owner to end the lease");
        Assert.True(Made(node).IsClosed);
    }

    // ---- a source returned to its owner ------------------------------------------------------

    [Fact]
    public async Task AFileResultReturnedToItsOwner_IsReadFromTheFile_ByALeaseAndByATensorParameter()
    {
        await using var node = await StartFileNode();
        var path = WriteFile(node, "a.bin", 6 * MiB);
        var expected = FileTransferModel.Describe(path);
        var clientReads = CountReads(node.Client);
        var serverReads = CountReads(node.Server);

        var handle = await DownloadHandle(node, "Download", "a.bin");

        Assert.Equal(expected, (string)(await Await(node.Call("HashLease", handle)))!);
        Assert.Equal(expected, (string)(await Await(node.Call("Hash", handle)))!);

        // No byte crossed the link: the node read its own file.
        Assert.Equal(0, clientReads.Value);
        Assert.Equal(0, serverReads.Value);
        Assert.False(Made(node).IsClosed);

        handle.Release();
        await WaitUntil(() => Made(node).IsClosed, "the file to close");
        Assert.Equal(1, Made(node).ClosedCount);
        Assert.True(Unlocked(path));
    }

    [Fact]
    public async Task ASourceArgumentReturnedToTheCaller_IsTheCallersOwnBytes_AndItsFileIsClosedAfter()
    {
        await using var node = await StartFileNode();
        var path = Path.Combine(node.Folder, "echo.src");
        var bytes = Pattern(6 * MiB, 9);
        File.WriteAllBytes(path, bytes);
        var clientReads = CountReads(node.Client);

        var source = TensorLease.FromFile(path);
        var echoed = Assert.IsType<Tensor<byte>>(await Await(node.Call("Echo", source)));

        Assert.Equal(bytes, echoed.ToArray());
        Assert.Equal(0, clientReads.Value);
        Assert.True(source.IsClosed);
        Assert.Equal(1, source.ClosedCount);
        Assert.True(Unlocked(path));
    }

    // ---- an encrypted connection -------------------------------------------------------------

    [Fact]
    public async Task AFileResult_IsReadOverAnEncryptedConnection()
    {
        await using var node = await StartFileNode(encrypted: true);
        var path = WriteFile(node, "a.bin", 12 * MiB, 5);

        var handle = await DownloadHandle(node, "Download", "a.bin");
        var loaded = await Await(handle.Load());

        Assert.Equal(FileTransferModel.Describe(path), FileTransferModel.Describe(loaded.Span));
        handle.Release();
        await WaitUntil(() => Made(node).IsClosed, "the file to close");
    }

    // ---- a relay -------------------------------------------------------------------------------

    [Fact]
    public async Task ARelay_ForwardsASourceResultAndASourceArgument_AndBothAreClosedAfter()
    {
        await using var relay = await StartRelay();
        var relayReads = CountReads(relay.Upstream);

        // A result: a forwarding lease at the relay over the origin's source lease.
        var result = Assert.IsType<Tensor<byte>>(await Await(relay.Call("SourceOf", 6 * MiB)));
        Assert.Equal(Pattern(6 * MiB), result.ToArray());
        Assert.True(relayReads.Value > 0);
        await WaitUntil(() => relay.Origin.Model.Sources.Count == 1 && relay.Origin.Model.Sources.All(source => source.IsClosed), "the origin's source to close");

        // An argument: the downstream caller's source, forwarded upstream as the relay's lease.
        var argument = TensorLease.FromStream(new MemoryStream(Pattern(6 * MiB, 2)), 6 * MiB);
        Assert.Equal(Pattern(6 * MiB, 2).Sum(value => (long)value), Convert.ToInt64(await Await(relay.Call("ByteSum", argument))));
        Assert.True(argument.IsClosed);
    }
}
