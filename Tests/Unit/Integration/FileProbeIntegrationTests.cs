namespace Esiur.Tests.Unit.Integration;

using System.Reflection;
using System.Security.Cryptography;
using Esiur.Core;
using Esiur.Data;
using Esiur.Interop;
using Esiur.Protocol;
using static Esiur.Tests.Unit.Integration.TensorCallIntegrationTests;

// The interop node handed to esiur-ts (docs/file-transfer.md, "Facts for the other libraries"),
// called from .NET: what the TypeScript tests will expect of it.
[Collection("Integration")]
public class FileProbeIntegrationTests
{
    const int MiB = 1024 * 1024;

    static string Describe(byte[] bytes) => FileProbe.Describe(new MemoryStream(bytes));

    [Fact]
    public async Task TheFileProbe_AnswersAsTheDocumentSays()
    {
        FileProbe? probe = null;
        await using var cluster = await IntegrationCluster.StartAsync(async warehouse =>
        {
            probe = await warehouse.Put("sys/files", new FileProbe());
        }).WaitAsync(TensorCallIntegrationTests.Timeout);

        var folder = (string)typeof(FileProbe).GetField("folder", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(probe)!;

        try
        {
            var remote = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/files")).WaitAsync(TensorCallIntegrationTests.Timeout);
            ushort Index(string name) => remote.Instance.Definition.GetFunctionDefByName(name).Index;

            // Upload: "sha256:length" of what arrived.
            var upload = FileTransferIntegrationTests.Pattern(50 * MiB);
            Assert.Equal(Describe(upload),
                (string)(await Await(remote._Invoke(Index("Upload"), new object[] { "a.bin", new Tensor<byte>(upload, upload.Length) })))!);
            Assert.True((bool)(await Await(remote._Invoke(Index("Exists"), new object[] { "a.bin" })))!);

            // Above the small limit: refused before any read, nothing written.
            var error = await Failure(remote._Invoke(Index("SmallUpload"), new object[] { "b.bin", new Tensor<byte>(new byte[1025], 1025) }));
            Assert.Equal(ExceptionCode.ParserLimitExceeded, error.Code);
            Assert.False((bool)(await Await(remote._Invoke(Index("Exists"), new object[] { "b.bin" })))!);
            Assert.Equal("", (string)(await Await(remote._Invoke(Index("LastError"), Array.Empty<object>())))!);

            // Download: a leased file, whole and in part.
            var handle = (TensorLease<byte>)(await Await(remote._InvokeLeased(Index("Download"), new object[] { 50 * MiB })))!;
            var copy = new MemoryStream();
            await handle.CopyToAsync(copy).WaitAsync(TensorCallIntegrationTests.Timeout);
            Assert.Equal(Describe(FileProbe.Content(50 * MiB)), Describe(copy.ToArray()));
            Assert.Equal(new byte[] { 250, 0, 1 }, (await Await(handle.GetRegion(new[] { 250 }, new[] { 3 }))).ToArray());
            handle.Release();

            // An empty file: inline.
            Assert.Equal(0, Assert.IsType<Tensor<byte>>(await Await(remote._InvokeLeased(Index("Download"), new object[] { 0 }))).Length);

            // DownloadStream: items of 256 KiB.
            var items = new List<byte[]>();
            await foreach (var item in remote._InvokeStream<byte[]>(Index("DownloadStream"), new object[] { MiB + 5 }))
                items.Add(item);
            Assert.Equal(new[] { 262144, 262144, 262144, 262144, 5 }, items.Select(item => item.Length));
            Assert.Equal(FileProbe.Content(MiB + 5), items.SelectMany(item => item).ToArray());
        }
        finally
        {
            await cluster.DisposeAsync();
            for (var attempt = 0; attempt < 50 && Directory.Exists(folder); attempt++)
            {
                try { Directory.Delete(folder, true); }
                catch (IOException) { await Task.Delay(100); }
            }
        }
    }
}
