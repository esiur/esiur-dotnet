using Esiur.CLI.Generation;
using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Resource;

namespace Esiur.CLI.Tests;

[Resource]
public partial class StreamStubSource
{
    [Export]
    public async IAsyncEnumerable<int> Pulled(int count)
    {
        for (var i = 0; i < count; i++)
        {
            await Task.Yield();
            yield return i;
        }
    }

    [Export]
    [Stream(StreamMode.Push)]
    public AsyncReply<int> Pushed() => new(1);

    [Export]
    [return: TensorShape(2)]
    public async IAsyncEnumerable<Tensor<float>> Tensors()
    {
        await Task.Yield();
        yield break;
    }

    [Export]
    public int Plain(int value) => value;
}

[Resource]
public partial class PlainStubSource
{
    [Export]
    public int Plain(int value) => value;
}

// `esiur generate typescript` for functions that stream: esiur-ts returns an `AsyncStreamReply`,
// which `for await` reads, from a call of one by name.
public sealed class StreamGenerationTests
{
    static string Generate(Type type)
        => TypeScriptStubGenerator.Generate(new LocalTypeDef(type, new Warehouse()), "sys/streams")
            .Replace("\r\n", "\n").Replace(" | null", "");

    [Fact]
    public void TypeScriptStub_TypesAStreamFunctionAsAnAsyncStreamReplyOfItsItem()
    {
        var source = Generate(typeof(StreamStubSource));

        Assert.Contains("import type { AsyncStreamReply, Tensor } from \"esiur\";", source);
        Assert.Contains("  Pulled(count: number): AsyncStreamReply<number>;", source);
        Assert.Contains("  Pushed(): AsyncStreamReply<number>;", source);
        Assert.Contains("  Tensors(): AsyncStreamReply<Tensor>;", source);
        Assert.Contains("  Plain(value: number): PromiseLike<number>;", source);
    }

    [Fact]
    public void TypeScriptStub_ImportsNothingWhenNoFunctionStreams()
    {
        var source = Generate(typeof(PlainStubSource));

        Assert.DoesNotContain("import", source);
        Assert.DoesNotContain("AsyncStreamReply", source);
    }
}
