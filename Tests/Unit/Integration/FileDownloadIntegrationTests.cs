namespace Esiur.Tests.Unit.Integration;

using System.Diagnostics;
using Esiur.Core;
using Esiur.Data;
using Esiur.Protocol;
using Esiur.Resource;
using static Esiur.Tests.Unit.Integration.FileTransferIntegrationTests;
using static Esiur.Tests.Unit.Integration.TensorCallIntegrationTests;

// The two forms of a download (docs/file-transfer.md, decision 5): a pull stream of byte[] chunks,
// and a leased result served from the file.
[Collection("Integration")]
public class FileDownloadIntegrationTests
{
    const int MiB = FileTransferModel.MiB;

    static string WriteFile(FileNode node, string name, int length, int seed = 1)
    {
        var path = Path.Combine(node.Folder, name);
        File.WriteAllBytes(path, Pattern(length, seed));
        return path;
    }

    [Fact]
    public async Task APullStreamOfChunks_DownloadsTheFile_OneChunkAtATime()
    {
        await using var node = await StartFileNode();
        var path = WriteFile(node, "big.bin", 50 * MiB);
        var output = new MemoryStream();
        var most = 0;

        var watch = Stopwatch.StartNew();
        await using (var items = node.Remote._InvokeStream<byte[]>(node.Index("DownloadStream"), new object[] { "big.bin" })
                         .GetAsyncEnumerator())
        {
            while (await items.MoveNextAsync().AsTask().WaitAsync(TensorCallIntegrationTests.Timeout))
            {
                output.Write(items.Current);

                // Pulled: the node reads a chunk when it is asked for it, at most one ahead.
                most = Math.Max(most, Volatile.Read(ref node.Model.StreamedChunks) - (int)(output.Length / FileTransferModel.StreamChunk));
            }
        }
        watch.Stop();

        Assert.Equal(FileTransferModel.Describe(path), FileTransferModel.Describe(output.ToArray()));
        Assert.True(most <= 1, $"{most} chunks ahead");
        await WaitUntil(() => node.Model.StreamClosed, "the file to close");
        Console.WriteLine($"Download of 50 MiB, pull stream of 256 KiB chunks: {watch.ElapsedMilliseconds} ms, " +
                          $"{50.0 / watch.Elapsed.TotalSeconds:F0} MiB/s");
    }

    [Fact]
    public async Task APullStreamThatTheCallerCancels_StopsReadingTheFile_AndClosesIt()
    {
        await using var node = await StartFileNode();
        var path = WriteFile(node, "big.bin", 50 * MiB);
        var cancel = new CancellationTokenSource();
        var received = 0;

        var stream = node.Remote._InvokeStream<byte[]>(node.Index("DownloadStream"), new object[] { "big.bin" },
            new EpCallOptions { CancellationToken = cancel.Token });

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await foreach (var chunk in stream)
                if (++received == 3)
                    cancel.Cancel();
        });

        await WaitUntil(() => node.Model.StreamClosed, "the file to close");
        var chunks = node.Model.StreamedChunks;
        await Task.Delay(300);
        Assert.Equal(chunks, node.Model.StreamedChunks);
        Assert.True(chunks <= 5, $"{chunks} chunks read");

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
        }
    }

    [Fact]
    public async Task AFileResultCalledWithoutTheHandleApi_IsLoadedWhole_UpToMaximumResultLoad()
    {
        await using var node = await StartFileNode();
        var path = WriteFile(node, "big.bin", 20 * MiB);

        // Loaded whole into a tensor, and the lease released when it is.
        var watch = Stopwatch.StartNew();
        var loaded = Assert.IsType<Tensor<byte>>(await Await(node.Call("Download", "big.bin")));
        watch.Stop();
        Assert.Equal(FileTransferModel.Describe(path), FileTransferModel.Describe(loaded.Span));
        await WaitUntil(() => node.Model.Made[0].IsClosed, "the file to close");
        Console.WriteLine($"Download of 20 MiB loaded whole (no handle API): {watch.ElapsedMilliseconds} ms");

        // Above MaximumResultLoad nothing is read, and the lease is released at once.
        node.Client.MaximumResultLoad = 10 * MiB;
        var reads = CountReads(node.Client);
        var error = await Failure(node.Call("Download", "big.bin"));
        Assert.Equal(ExceptionCode.ParserLimitExceeded, error.Code);
        Assert.Equal(0, reads.Value);
        await WaitUntil(() => node.Model.Made[1].IsClosed, "the refused file to close");
    }
}
