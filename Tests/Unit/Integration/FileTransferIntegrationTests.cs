namespace Esiur.Tests.Unit.Integration;

using System.Diagnostics;
using System.Security.Cryptography;
using Esiur.Core;
using Esiur.Data;
using Esiur.Protocol;
using Esiur.Resource;
using static Esiur.Tests.Unit.Integration.TensorCallIntegrationTests;

/// <summary>The functions of docs/file-transfer.md, as an application would write them.</summary>
[Resource]
public partial class FileTransferModel
{
    public const int MiB = 1024 * 1024;

    /// <summary>The largest upload <see cref="Upload"/> accepts.</summary>
    public const long UploadLimit = 50L * MiB;

    /// <summary>Where the functions write and read; the test's own folder.</summary>
    public string Folder = "";

    /// <summary>Called after each region an upload wrote, with the bytes written so far.</summary>
    public Func<long, Task>? AfterRegion;

    /// <summary>The error each upload ended with, null for none, in the order they ended.</summary>
    public readonly List<Exception?> Ended = new();

    /// <summary>Whether a partial file was left behind by an upload that failed.</summary>
    public readonly List<bool> PartialLeft = new();

    int uploads;
    public int Uploads => Volatile.Read(ref uploads);

    /// <summary>
    /// The upload of docs/file-transfer.md, decision 2, written with what the library had before
    /// it (the region loop): reads the lease region by region, in order, into a file, and gives
    /// back the file's SHA-256 and length. A partial file is deleted when the transfer fails.
    /// </summary>
    [Export]
    public async AsyncReply<string> Upload(string name, [MaximumBytes(UploadLimit)] TensorLease<byte> content)
    {
        Interlocked.Increment(ref uploads);
        var path = Path.Combine(Folder, name);
        var length = (int)content.Head.Shape[0];

        try
        {
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous))
            {
                for (var offset = 0; offset < length; offset += MiB)
                {
                    var size = Math.Min(MiB, length - offset);
                    var region = await content.GetRegion(new[] { offset }, new[] { size });
                    await file.WriteAsync(region.Data);

                    if (AfterRegion != null)
                        await AfterRegion(offset + size);
                }
            }

            lock (Ended)
                Ended.Add(null);

            return Describe(path);
        }
        catch (Exception ex)
        {
            File.Delete(path);
            lock (Ended)
            {
                Ended.Add(ex);
                PartialLeft.Add(File.Exists(path));
            }

            throw;
        }
    }

    /// <summary>
    /// The upload of docs/file-transfer.md written with <see cref="TensorLeaseStreams.CopyToAsync"/>:
    /// the window's reads in parallel, written in order.
    /// </summary>
    [Export]
    public async AsyncReply<string> UploadCopy(string name, [MaximumBytes(UploadLimit)] TensorLease<byte> content)
    {
        Interlocked.Increment(ref uploads);
        var path = Path.Combine(Folder, name);

        try
        {
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous))
                await content.CopyToAsync(file);

            lock (Ended)
                Ended.Add(null);

            return Describe(path);
        }
        catch (Exception ex)
        {
            File.Delete(path);
            lock (Ended)
            {
                Ended.Add(ex);
                PartialLeft.Add(File.Exists(path));
            }

            throw;
        }
    }

    /// <summary>Reads the first half, the first quarter again, then the second half; returns the length.</summary>
    [Export]
    public async AsyncReply<int> ReadTwice(TensorLease<byte> content)
    {
        var length = (int)content.Head.Shape[0];
        await content.GetRegion(new[] { 0 }, new[] { length / 2 });
        await content.GetRegion(new[] { 0 }, new[] { length / 4 });
        await content.GetRegion(new[] { length / 2 }, new[] { length - length / 2 });
        return length;
    }

    /// <summary>Chunks <see cref="DownloadStream"/> read from its file.</summary>
    public int StreamedChunks;

    /// <summary>Whether <see cref="DownloadStream"/> closed its file, and why it stopped.</summary>
    public bool StreamClosed;

    /// <summary>The bytes of each item of <see cref="DownloadStream"/>.</summary>
    public const int StreamChunk = 256 * 1024;

    /// <summary>
    /// The pull-stream download of docs/file-transfer.md, decision 5: one chunk of the file per
    /// item, read when the caller asks for it, so the node holds one chunk. The caller's cancel
    /// stops the read (the token) and disposes the iterator, which closes the file.
    /// </summary>
    [Export]
    public async IAsyncEnumerable<byte[]> DownloadStream(string name, InvocationContext context)
    {
        StreamClosed = false;
        var file = new FileStream(Path.Combine(Folder, name), FileMode.Open, FileAccess.Read, FileShare.Read, 1,
            FileOptions.Asynchronous);

        try
        {
            while (true)
            {
                // A new array per item: an item is composed after it is yielded.
                var chunk = new byte[(int)Math.Min(StreamChunk, file.Length - file.Position)];
                if (chunk.Length == 0)
                    yield break;

                var done = 0;
                while (done < chunk.Length)
                {
                    var read = await file.ReadAsync(chunk, done, chunk.Length - done, context.CancellationToken);
                    if (read == 0)
                        throw new EndOfStreamException("The file became shorter while it was read.");
                    done += read;
                }

                Interlocked.Increment(ref StreamedChunks);
                yield return chunk;
            }
        }
        finally
        {
            file.Dispose();
            StreamClosed = true;
        }
    }

    /// <summary>A small call, to time beside a transfer.</summary>
    [Export]
    public int Ping(int value) => value + 1;

    /// <summary>The sources the functions made, in order.</summary>
    public readonly List<TensorSource> Made = new();

    /// <summary>Calls of <see cref="Gated"/> wait for it while set.</summary>
    public TaskCompletionSource? Gate;

    /// <summary>The stream <see cref="Shrinking"/> serves, which the test shortens.</summary>
    public MemoryStream? ShrinkingStream;

    TensorSource Keep(TensorSource source)
    {
        lock (Made)
            Made.Add(source);
        return source;
    }

    /// <summary>The leased download of docs/file-transfer.md, decision 5: a file served from disk.</summary>
    [Export]
    public TensorSource Download(string name) => Keep(TensorLease.FromFile(Path.Combine(Folder, name)));

    /// <summary>The same, once <see cref="Gate"/> opens.</summary>
    [Export]
    public async AsyncReply<TensorSource> Gated(string name)
    {
        var gate = Gate;
        if (gate != null)
            await gate.Task;
        return Download(name);
    }

    /// <summary><paramref name="length"/> bytes of <see cref="FileTransferIntegrationTests.Pattern"/>, served from a stream.</summary>
    [Export]
    public TensorSource Bytes(int length)
        => Keep(TensorLease.FromStream(new MemoryStream(FileTransferIntegrationTests.Pattern(length)), length));

    /// <summary>The same bytes as <see cref="Bytes"/>, as a tensor in memory.</summary>
    [Export]
    public Tensor<byte> BytesInMemory(int length)
        => new Tensor<byte>(FileTransferIntegrationTests.Pattern(length), length);

    /// <summary>A source whose every read throws, with a path in the message.</summary>
    [Export]
    public TensorSource Broken(int length) => Keep(TensorLease.FromStream(new FailingStream(length), length));

    /// <summary>A source over a stream the test shortens after it was leased.</summary>
    [Export]
    public TensorSource Shrinking(int length)
    {
        ShrinkingStream = new MemoryStream();
        ShrinkingStream.Write(FileTransferIntegrationTests.Pattern(length), 0, length);
        ShrinkingStream.Position = 0;
        return Keep(TensorLease.FromStream(ShrinkingStream, length));
    }

    /// <summary>A record whose source can be leased and whose other field cannot be read.</summary>
    [Export]
    public BrokenFileRecord BrokenRecord(string name)
        => new BrokenFileRecord { Content = Download(name) };

    /// <summary>A handle given back as the result: a return to owner.</summary>
    [Export]
    public TensorLease<byte> Echo(TensorLease<byte> content) => content;

    /// <summary><c>sha256:length</c> of a tensor parameter, loaded.</summary>
    [Export]
    public string Hash(Tensor<byte> content) => Describe(content.Span);

    /// <summary><c>sha256:length</c> of a lease parameter, read in one region.</summary>
    [Export]
    public async AsyncReply<string> HashLease(TensorLease<byte> content)
    {
        var whole = await content.GetRegion(new[] { 0 }, new[] { (int)content.Head.Shape[0] });
        return Describe(whole.Span);
    }

    /// <summary>An upload with a small limit.</summary>
    [Export]
    public async AsyncReply<string> Small([MaximumBytes(1024)] TensorLease<byte> content)
    {
        var whole = await content.GetRegion(new[] { 0 }, new[] { (int)content.Head.Shape[0] });
        return Describe(whole.Span);
    }

    /// <summary><c>sha256:length</c> of a file.</summary>
    public static string Describe(string path)
    {
        using var file = File.OpenRead(path);
        var hash = Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
        return $"{hash}:{file.Length}";
    }

    /// <summary><c>sha256:length</c> of bytes in memory.</summary>
    public static string Describe(ReadOnlySpan<byte> bytes)
        => $"{Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()}:{bytes.Length}";
}

[Export]
public class BrokenFileRecord : IRecord
{
    [Export("content")]
    public TensorSource Content { get; set; } = null!;

    [Export("name")]
    public string Name => throw new InvalidOperationException("The name cannot be read.");
}

/// <summary>A stream whose reads throw an exception that names a path, which must not reach a peer.</summary>
public sealed class FailingStream : Stream
{
    readonly long length;

    public FailingStream(long length) => this.length = length;

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get; set; }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count)
        => throw new IOException(@"C:\secret\mail\attachment.bin could not be read.");
    public override long Seek(long offset, SeekOrigin origin) => Position = offset;
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

// Files as arguments and return values (docs/file-transfer.md) between a client and a node over
// loopback TCP. Files of 50 MiB are written to the test's own folder under the temp path and
// deleted when the test ends.
[Collection("Integration")]
public class FileTransferIntegrationTests
{
    const int MiB = FileTransferModel.MiB;

    internal sealed class FileNode : IAsyncDisposable
    {
        public IntegrationCluster Cluster { get; init; } = null!;
        public FileTransferModel Model { get; init; } = null!;
        public EpResource Remote { get; init; } = null!;
        public EpConnection Server { get; init; } = null!;
        public string Folder { get; init; } = "";

        public EpConnection Client => Cluster.Connection;

        public ushort Index(string function) => Remote.Instance.Definition.GetFunctionDefByName(function).Index;

        public AsyncReply Call(string function, params object[] arguments) => Remote._Invoke(Index(function), arguments);

        public async ValueTask DisposeAsync()
        {
            await Cluster.DisposeAsync();

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    if (Directory.Exists(Folder))
                        Directory.Delete(Folder, true);
                    return;
                }
                catch (IOException) when (attempt < 50)
                {
                    await Task.Delay(100);
                }
            }
        }
    }

    internal static async Task<FileNode> StartFileNode(bool encrypted = false)
    {
        FileTransferModel? model = null;
        var folder = Path.Combine(Path.GetTempPath(), "esiur-file-transfer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);

        var cluster = await IntegrationCluster.StartAsync(
            async warehouse =>
            {
                warehouse.GetLocalTypeDefByType(typeof(BrokenFileRecord));
                model = await warehouse.Put("sys/files", new FileTransferModel { Folder = folder });
            },
            encrypted: encrypted,
            populateClient: warehouse =>
            {
                warehouse.GetLocalTypeDefByType(typeof(BrokenFileRecord));
                return Task.CompletedTask;
            }).WaitAsync(TensorCallIntegrationTests.Timeout);

        await WaitUntil(() => cluster.Server.Connections.Count == 1
            && cluster.Server.Connections.First().IsLeaseSessionOpen
            && cluster.Connection.IsLeaseSessionOpen, "the node's end");

        var remote = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/files"))
            .WaitAsync(TensorCallIntegrationTests.Timeout);

        return new FileNode
        {
            Cluster = cluster,
            Model = model!,
            Remote = remote,
            Server = cluster.Server.Connections.First(),
            Folder = folder,
        };
    }

    /// <summary>Bytes that are not all alike, so a region read at the wrong offset changes the hash.</summary>
    internal static byte[] Pattern(int length, int seed = 1)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    internal static Tensor<byte> FileTensor(byte[] bytes) => new Tensor<byte>(bytes, new[] { bytes.Length });

    // ---- decision 2: today's path ------------------------------------------------------------

    [Fact]
    public async Task A50MiBUpload_ReachesATensorLeaseParameter_RegionByRegion_AndMatchesByHash()
    {
        await using var node = await StartFileNode();
        var bytes = Pattern(50 * MiB);
        var reads = CountReads(node.Server);

        var watch = Stopwatch.StartNew();
        var result = (string)(await Await(node.Call("Upload", "a.bin", FileTensor(bytes))))!;
        watch.Stop();

        Assert.Equal(FileTransferModel.Describe(bytes), result);
        Assert.Equal(result, FileTransferModel.Describe(Path.Combine(node.Folder, "a.bin")));
        Assert.Equal(50, reads.Value);
        Assert.Null(Assert.Single(node.Model.Ended));

        // The call's end ended the lease on both sides.
        Assert.Equal(0, node.Client.LeaseTables.OwnedCount);
        await WaitUntil(() => node.Server.LeaseTables.HeldCount == 0, "the node to end its argument handle");

        Console.WriteLine($"Upload of 50 MiB, region loop: {watch.ElapsedMilliseconds} ms, " +
                          $"{50.0 / watch.Elapsed.TotalSeconds:F0} MiB/s");
    }

    [Fact]
    public async Task AnUploadOneByteAboveMaximumBytes_IsRefusedBeforeAnyRead()
    {
        await using var node = await StartFileNode();
        var reads = CountReads(node.Server);

        var error = await Failure(node.Call("Upload", "too-large.bin",
            FileTensor(new byte[FileTransferModel.UploadLimit + 1])));

        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.ParserLimitExceeded, error.Code);
        Assert.Equal(0, reads.Value);
        Assert.Equal(0, node.Model.Uploads);
        Assert.False(File.Exists(Path.Combine(node.Folder, "too-large.bin")));
        Assert.Equal(0, node.Client.LeaseTables.OwnedCount);
    }

    [Fact]
    public async Task AnInlineArgumentAboveMaximumBytes_IsRefusedToo_AndOneAtTheMaximumIsAccepted()
    {
        // Under MaximumAllocationSize a tensor travels inline, with no head to check: the
        // declared maximum still holds, before the function runs.
        await using var node = await StartFileNode();
        var reads = CountReads(node.Server);

        var accepted = (string)(await Await(node.Call("Small", FileTensor(Pattern(1024)))))!;
        Assert.Equal(FileTransferModel.Describe(Pattern(1024)), accepted);

        var error = await Failure(node.Call("Small", FileTensor(Pattern(1025))));
        Assert.Equal(ErrorType.Management, error.Type);
        Assert.Equal(ExceptionCode.ParserLimitExceeded, error.Code);
        Assert.Contains("declared at most 1024 bytes", error.Message);
        Assert.Equal(0, reads.Value);
    }

    [Fact]
    public async Task ACallerThatGivesUpHalfWay_GivesTheFunctionTransferFailed_AndItDeletesThePartialFile()
    {
        await using var node = await StartFileNode();
        var half = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        node.Model.AfterRegion = async written =>
        {
            if (written == 25L * MiB)
            {
                half.SetResult();
                await resume.Task;
            }
        };

        var cancel = new CancellationTokenSource();
        var call = node.Remote._Invoke(node.Index("Upload"), new object[] { "half.bin", FileTensor(Pattern(50 * MiB)) },
            new EpCallOptions { CancellationToken = cancel.Token });

        await half.Task.WaitAsync(TensorCallIntegrationTests.Timeout);
        cancel.Cancel();
        Assert.Equal(ExceptionCode.Cancelled, (await Failure(call)).Code);
        Assert.Equal(0, node.Client.LeaseTables.OwnedCount);

        resume.SetResult();
        await WaitUntil(() => { lock (node.Model.Ended) return node.Model.Ended.Count == 1; }, "the upload to end");

        var error = Assert.IsAssignableFrom<AsyncException>(node.Model.Ended[0]);
        Assert.Equal(ExceptionCode.TransferFailed, error.Code);
        Assert.False(Assert.Single(node.Model.PartialLeft));
        Assert.False(File.Exists(Path.Combine(node.Folder, "half.bin")));
        await WaitUntil(() => node.Server.LeaseTables.HeldCount == 0, "the node to end its argument handle");
        Assert.True(node.Client.IsConnected);
    }

    [Fact]
    public async Task AConnectionThatClosesHalfWay_GivesTheFunctionTransferFailed_AndItDeletesThePartialFile()
    {
        await using var node = await StartFileNode();
        var half = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        node.Model.AfterRegion = async written =>
        {
            if (written == 25L * MiB)
            {
                half.SetResult();
                await resume.Task;
            }
        };

        var call = node.Call("Upload", "closed.bin", FileTensor(Pattern(50 * MiB)));

        await half.Task.WaitAsync(TensorCallIntegrationTests.Timeout);
        node.Client.Close();
        Assert.Equal(ErrorType.Management, (await Failure(call)).Type);

        resume.SetResult();
        await WaitUntil(() => { lock (node.Model.Ended) return node.Model.Ended.Count == 1; }, "the upload to end");

        var error = Assert.IsAssignableFrom<AsyncException>(node.Model.Ended[0]);
        Assert.Equal(ExceptionCode.TransferFailed, error.Code);
        Assert.False(Assert.Single(node.Model.PartialLeft));
        Assert.False(File.Exists(Path.Combine(node.Folder, "closed.bin")));
        await WaitUntil(() => node.Server.LeaseTables.HeldCount == 0, "the node to clear its table");
        Assert.Equal(0, node.Client.LeaseTables.OwnedCount);
    }

    [Fact]
    public async Task ATensorLeaseParameter_IsNotCountedInMaximumArgumentLoad()
    {
        await using var node = await StartFileNode();
        node.Server.MaximumArgumentLoad = MiB;
        long admitted = -1;
        node.Model.AfterRegion = written =>
        {
            if (written == 10L * MiB)
                admitted = node.Server.LeaseTables.AdmittedArgumentLoad;
            return Task.CompletedTask;
        };

        var bytes = Pattern(20 * MiB);
        Assert.Equal(FileTransferModel.Describe(bytes), (string)(await Await(node.Call("Upload", "b.bin", FileTensor(bytes))))!);
        Assert.Equal(0, admitted);
    }
}
