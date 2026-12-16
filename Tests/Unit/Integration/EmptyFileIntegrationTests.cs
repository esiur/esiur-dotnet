namespace Esiur.Tests.Unit.Integration;

using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Protocol;
using Esiur.Resource;
using static Esiur.Tests.Unit.Integration.TensorCallIntegrationTests;

/// <summary>A file in an argument: the node declares the tensor, the caller gives any file.</summary>
[Export]
public class AttachedFile : IRecord
{
    public string? Name { get; set; }
    public Tensor<byte>? Content { get; set; }
}

/// <summary>A file in a result.</summary>
[Export]
public class FileRecord : IRecord
{
    public string? Name { get; set; }
    public TensorSource? Content { get; set; }
}

[Resource]
public partial class EmptyFileModel
{
    public readonly List<TensorSource> Made = new();

    TensorSource Keep(int length)
    {
        var source = TensorLease.FromStream(new MemoryStream(FileTransferIntegrationTests.Pattern(length)), length);
        Made.Add(source);
        return source;
    }

    [Export]
    public async AsyncReply<string> Limited([MaximumBytes(1024)] TensorLease<byte> content) => await Describe(content);

    [Export]
    public string Loaded(Tensor<byte> content) => FileTransferModel.Describe(content.Span);

    [Export]
    public TensorLease<byte> Echo(TensorLease<byte> content) => content;

    [Export]
    public TensorSource File(int length) => Keep(length);

    [Export]
    public FileRecord Record(int length) => new() { Name = "n" + length, Content = Keep(length) };

    [Export]
    public (string, TensorSource) Pair(int length) => ("n" + length, Keep(length));

    [Export]
    public string Attach(AttachedFile file) => file.Name + ":" + FileTransferModel.Describe(file.Content!.Span);

    static async Task<string> Describe(TensorLease<byte> content)
    {
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy);
        var whole = await content.Load();
        var region = await content.GetRegion(new[] { 0 }, new[] { content.Head.Shape[0] });
        using var stream = content.AsStream();
        Xunit.Assert.Equal(content.Head.Shape[0] == 0 ? -1 : whole.Span[0], stream.ReadByte());
        Xunit.Assert.Equal(whole.Span.ToArray(), copy.ToArray());
        Xunit.Assert.Equal(whole.Span.ToArray(), region.Span.ToArray());
        return FileTransferModel.Describe(whole.Span);
    }
}

/// <summary>
/// An empty file is a file (docs/file-transfer.md): it travels inline, as a tensor of no elements,
/// and arrives wherever one with bytes does.
/// </summary>
[Collection("Integration")]
public class EmptyFileIntegrationTests
{
    static async Task<(IntegrationCluster Cluster, EmptyFileModel Model, EpResource Remote)> Start(bool clientKnowsRecord)
    {
        EmptyFileModel model = null!;
        var cluster = await IntegrationCluster.StartAsync(
            async warehouse => model = await warehouse.Put("sys/files", new EmptyFileModel()),
            populateClient: warehouse =>
            {
                if (clientKnowsRecord)
                    warehouse.GetLocalTypeDefByType(typeof(FileRecord));
                return Task.CompletedTask;
            });
        return (cluster, model, (EpResource)(await Await(cluster.Connection.Get("sys/files")))!);
    }

    static AsyncReply Call(EpResource remote, string name, params object[] arguments)
        => remote._Invoke(remote.Instance.Definition.GetFunctionDefByName(name).Index, arguments);

    static Tensor<byte> Bytes(int length) => new(FileTransferIntegrationTests.Pattern(length), length);

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(1024)]
    public async Task AFile_IsAnArgument(int length)
    {
        var (cluster, _, remote) = await Start(false);
        await using var __ = cluster;
        var expected = FileTransferModel.Describe(Bytes(length).Span);

        foreach (var function in new[] { "Limited", "Loaded" })
        {
            Assert.Equal(expected, await Await(Call(remote, function, Bytes(length))));
            var source = TensorLease.FromStream(new MemoryStream(Bytes(length).Span.ToArray()), length);
            Assert.Equal(expected, await Await(Call(remote, function, source)));
            await WaitUntil(() => source.IsClosed, "the source to close");
        }

        Assert.Equal(length, ((Tensor<byte>)(await Await(Call(remote, "Echo", Bytes(length))))!).Length);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task AFile_IsAResult(int length)
    {
        var (cluster, model, remote) = await Start(false);
        await using var __ = cluster;

        var result = Assert.IsType<Tensor<byte>>(await Await(Call(remote, "File", length)));
        Assert.Equal(Bytes(length).Span.ToArray(), result.Span.ToArray());
        await WaitUntil(() => model.Made.Single().IsClosed, "the source to close");
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(3, false)]
    [InlineData(0, true)]
    [InlineData(3, true)]
    public async Task AFile_IsAFieldOfAResult(int length, bool clientKnowsRecord)
    {
        var (cluster, model, remote) = await Start(clientKnowsRecord);
        await using var __ = cluster;

        var record = Assert.IsAssignableFrom<Record>(await Await(Call(remote, "Record", length)));

        Assert.Equal("n" + length, record["Name"]);
        Assert.Equal(Bytes(length).Span.ToArray(), Assert.IsType<Tensor<byte>>(record["Content"]).Span.ToArray());
        await WaitUntil(() => model.Made.Single().IsClosed, "the source to close");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task AFile_IsAnElementOfATuple(int length)
    {
        var (cluster, model, remote) = await Start(false);
        await using var __ = cluster;

        var (name, content) = Assert.IsType<(string, Tensor<byte>)>(await Await(Call(remote, "Pair", length)));

        Assert.Equal("n" + length, name);
        Assert.Equal(Bytes(length).Span.ToArray(), content.Span.ToArray());
        await WaitUntil(() => model.Made.Single().IsClosed, "the source to close");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task AFile_IsAFieldOfAnArgument(int length)
    {
        var (cluster, _, remote) = await Start(false);
        await using var __ = cluster;
        var expected = "n:" + FileTransferModel.Describe(Bytes(length).Span);
        var typeDef = ((TruTypeDef)remote.Instance.Definition.GetFunctionDefByName("Attach").Arguments[0].Type).TypeDef;
        var source = TensorLease.FromStream(new MemoryStream(Bytes(length).Span.ToArray()), length);

        foreach (var content in new object[] { Bytes(length), source })
        {
            var record = new Record(typeDef) { ["Name"] = "n", ["Content"] = content };
            Assert.Equal(expected, await Await(Call(remote, "Attach", record)));
        }

        await WaitUntil(() => source.IsClosed, "the source to close");
    }
}
