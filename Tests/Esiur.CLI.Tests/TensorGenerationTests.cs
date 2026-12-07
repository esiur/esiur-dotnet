using System.Text.Json;
using Esiur.CLI;
using Esiur.CLI.Client;
using Esiur.CLI.Generation;
using Esiur.CLI.Rendering;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Resource;

namespace Esiur.CLI.Tests;

[Resource]
public partial class TensorStubSource
{
    [Export]
    [TensorShape(-1, 768)]
    public Tensor<float>? Embeddings { get; set; }

    [Export]
    public double[,]? Grid { get; set; }

    [Export]
    public int Count { get; set; }

    [Export]
    [return: TensorShape(768)]
    public Tensor<float> Embed(string text) => new Tensor<float>(768);

    [Export]
    public Tensor<Float16>[] Split([TensorShape(-1, 4)] Tensor<Float16> input, int parts) => Array.Empty<Tensor<Float16>>();

    [Export]
    public int Plain(int value) => value;

    [Export]
    [TensorShape(3)]
    public event ResourceEventHandler<Tensor<long>>? Sample;

    public void Raise(Tensor<long> value) => Sample?.Invoke(value);
}

// docs/tensor-type.md, "Tooling": the tensor type in `esiur generate typescript` and in the
// values the CLI prints.
public sealed class TensorGenerationTests
{
    static readonly IReadOnlyDictionary<ulong, string> NoNames = new Dictionary<ulong, string>();

    [Fact]
    public void TypeScriptType_IsTheTensorClass()
    {
        var declared = TruTensor.Declare(TruIdentifier.Float32, false, new[] { -1, 768 });

        Assert.Equal("Tensor", TypeScriptTypeMapper.Map(declared, NoNames));
        Assert.Equal("Tensor | null", TypeScriptTypeMapper.Map(declared.ToNullable(), NoNames));
        Assert.Equal("Tensor", TypeScriptTypeMapper.Map(new TruTensor(TruIdentifier.Int64, false), NoNames));

        var list = new TruComposite(TruIdentifier.TypedList, false, new Tru[] { declared }, typeof(Tensor<float>[]));
        Assert.Equal("Tensor[]", TypeScriptTypeMapper.Map(list, NoNames));

        Assert.True(TypeScriptTypeMapper.UsesTensor(list));
        Assert.False(TypeScriptTypeMapper.UsesTensor(new TruPrimitive(TruIdentifier.Int32, false, typeof(int))));
    }

    [Fact]
    public void TypeScriptStub_SaysWhichElementTypeAndShapeAMemberTakes()
    {
        var declared = TruTensor.Declare(TruIdentifier.Float32, true, new[] { -1, 768 });
        var list = new TruComposite(TruIdentifier.TypedList, true, new Tru[] { declared.ToNullable() }, typeof(Tensor<float>[]));

        Assert.Equal("Tensor<Float32>[*,768]?", TypeScriptTypeMapper.DescribeTensors(declared));
        Assert.Equal("Tensor<Float32>[*,768]?[]?", TypeScriptTypeMapper.DescribeTensors(list));
        Assert.Equal("Tensor<Int64>", TypeScriptTypeMapper.DescribeTensors(new TruTensor(TruIdentifier.Int64, false)));
        Assert.Null(TypeScriptTypeMapper.DescribeTensors(new TruPrimitive(TruIdentifier.Int32, false, typeof(int))));
        Assert.Null(TypeScriptTypeMapper.DescribeTensors(null));
    }

    [Fact]
    public void TypeScriptStub_ImportsTensorAndDocumentsEveryDeclaration()
    {
        var definition = new LocalTypeDef(typeof(TensorStubSource), new Warehouse());
        var source = TypeScriptStubGenerator.Generate(definition, "sys/encoder").Replace("\r\n", "\n");

        // Whether a member is nullable is detected apart from its type, so the text is matched
        // without the markers.
        source = source.Replace(" | null", "").Replace("?", "");

        Assert.Contains("import type { Tensor } from \"esiur\";", source);
        Assert.Contains("  /** Tensor<Float32>[*,768] */\n  Embeddings: Tensor", source);
        Assert.Contains("  /** Tensor<Float64>[*,*] */\n  Grid: Tensor", source);
        Assert.Contains("  Count: number;", source);
        Assert.Contains(
            "  /**\n   * @returns Tensor<Float32>[768]\n   */\n  Embed(text: string): PromiseLike<Tensor>;", source);
        Assert.Contains(
            "  /**\n   * @param input Tensor<Float16>[*,4]\n   * @returns Tensor<Float16>[]\n   */\n" +
            "  Split(input: Tensor, parts: number): PromiseLike<Tensor[]>;", source);
        Assert.Contains("\n  Plain(value: number): PromiseLike<number>;", source);
        Assert.DoesNotContain("*/\n  Plain", source);
        Assert.Contains("(value: Tensor) => void)", source);
        Assert.Contains("Tensor<Int64>[3]", source);
    }

    [Fact]
    public async Task PrintedValue_IsTheJsonFormOfTheTensor()
    {
        var tensor = new Tensor<float>(new float[] { 0.5f, 0.25f, 1, 2, 3, 4 }, 2, 3);

        var writer = new StringWriter();
        await new OutputRenderer(writer).RenderAsync(
            new[]
            {
                new PropertyResult("sys/encoder", "Embeddings", 0, tensor),
                new PropertyResult("sys/encoder", "Grid", 1, new double[,] { { 1 }, { 2 } }),
            },
            OutputFormat.Json, default);

        using var document = JsonDocument.Parse(writer.ToString());

        var value = document.RootElement[0].GetProperty("value");
        Assert.Equal("float32", value.GetProperty("dtype").GetString());
        Assert.Equal(new[] { 2, 3 }, value.GetProperty("shape").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal("AAAAPwAAgD4AAIA/AAAAQAAAQEAAAIBA", value.GetProperty("data").GetString());

        var grid = document.RootElement[1].GetProperty("value");
        Assert.Equal("float64", grid.GetProperty("dtype").GetString());
        Assert.Equal(new[] { 2, 1 }, grid.GetProperty("shape").EnumerateArray().Select(x => x.GetInt32()));

        // Raw output prints the same JSON, one value per line.
        var raw = new StringWriter();
        await new OutputRenderer(raw).RenderAsync(
            new[] { new PropertyResult("sys/encoder", "Embeddings", 0, tensor) }, OutputFormat.Raw, default);
        using var printed = JsonDocument.Parse(raw.ToString());
        Assert.Equal("float32", printed.RootElement.GetProperty("dtype").GetString());
    }
}
