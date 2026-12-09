using System.Text.Json;
using Esiur.CLI.Client;
using Esiur.CLI.Generation;
using Esiur.CLI.Rendering;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Resource;

namespace Esiur.CLI.Tests;

[Resource]
public partial class RaggedStubSource
{
    [Export]
    [TensorShape(-1, TensorShapeAttribute.Ragged, 768)]
    public RaggedTensor<int>? Tokens { get; set; }

    [Export]
    public Tensor<float>? Weights { get; set; }

    [Export]
    [return: TensorShape(-1, TensorShapeAttribute.Ragged)]
    public RaggedTensor<float> Lengths([TensorShape(2, TensorShapeAttribute.Ragged)] RaggedTensor<long> input)
        => RaggedTensor<float>.FromRows(new float[0], new float[0]);

    [Export]
    public int Plain(int value) => value;
}

[Resource]
public partial class RaggedOnlySource
{
    [Export]
    public RaggedTensor<int>? Tokens { get; set; }
}

// docs/tensor-ragged.md, ".NET": a ragged member in `esiur generate typescript` maps to
// `RaggedTensor`, with the declaration in its comment, and `describe` prints `Ragged<...>[...]`.
public sealed class RaggedGenerationTests
{
    static readonly IReadOnlyDictionary<ulong, string> NoNames = new Dictionary<ulong, string>();

    [Fact]
    public void TypeScriptType_IsTheRaggedTensorClass()
    {
        var declared = TruRagged.Declare(TruIdentifier.Int32, false, new[] { -1, RaggedTensor.RaggedSize, 768 });

        Assert.Equal("RaggedTensor", TypeScriptTypeMapper.Map(declared, NoNames));
        Assert.Equal("RaggedTensor | null", TypeScriptTypeMapper.Map(declared.ToNullable(), NoNames));
        Assert.Equal("RaggedTensor", TypeScriptTypeMapper.Map(new TruRagged(TruIdentifier.Float32, false), NoNames));

        var list = new TruComposite(TruIdentifier.TypedList, false, new Tru[] { declared }, typeof(RaggedTensor<int>[]));
        Assert.Equal("RaggedTensor[]", TypeScriptTypeMapper.Map(list, NoNames));

        Assert.True(TypeScriptTypeMapper.UsesRaggedTensor(list));
        Assert.False(TypeScriptTypeMapper.UsesTensor(list));
        Assert.False(TypeScriptTypeMapper.UsesRaggedTensor(TruTensor.Declare(TruIdentifier.Float32, false, new[] { 2 })));
        Assert.False(TypeScriptTypeMapper.UsesRaggedTensor(null));
    }

    [Fact]
    public void TypeScriptStub_SaysWhichElementTypeAndShapeARaggedMemberTakes()
    {
        var declared = TruRagged.Declare(TruIdentifier.Int32, false, new[] { -1, RaggedTensor.RaggedSize, 768 });
        var list = new TruComposite(TruIdentifier.TypedList, true, new Tru[] { declared.ToNullable() }, typeof(RaggedTensor<int>[]));

        Assert.Equal("Ragged<Int32>[*,~,768]", TypeScriptTypeMapper.DescribeTensors(declared));
        Assert.Equal("Ragged<Int32>[*,~,768]?[]?", TypeScriptTypeMapper.DescribeTensors(list));
        Assert.Equal("Ragged<Float32>", TypeScriptTypeMapper.DescribeTensors(new TruRagged(TruIdentifier.Float32, false)));
    }

    [Fact]
    public void TypeScriptStub_ImportsRaggedTensorAndDocumentsEveryDeclaration()
    {
        var definition = new LocalTypeDef(typeof(RaggedStubSource), new Warehouse());
        var source = TypeScriptStubGenerator.Generate(definition, "sys/tokens").Replace("\r\n", "\n");

        source = source.Replace(" | null", "").Replace("?", "");

        Assert.Contains("import type { RaggedTensor, Tensor } from \"esiur\";", source);
        Assert.Contains("  /** Ragged<Int32>[*,~,768] */\n  Tokens: RaggedTensor", source);
        Assert.Contains("  /** Tensor<Float32> */\n  Weights: Tensor", source);
        Assert.Contains(
            "  /**\n   * @param input Ragged<Int64>[2,~]\n   * @returns Ragged<Float32>[*,~]\n   */\n" +
            "  Lengths(input: RaggedTensor): PromiseLike<RaggedTensor>;", source);
        Assert.DoesNotContain("*/\n  Plain", source);
    }

    [Fact]
    public void TypeScriptStub_ImportsOnlyRaggedTensorWhenNoTensorIsUsed()
    {
        var definition = new LocalTypeDef(typeof(RaggedOnlySource), new Warehouse());
        var source = TypeScriptStubGenerator.Generate(definition, "sys/tokens").Replace("\r\n", "\n");

        // Nullability is detected apart from the type, so the text is matched without the markers.
        source = source.Replace(" | null", "").Replace("?", "");

        Assert.Contains("import type { RaggedTensor } from \"esiur\";", source);
        Assert.Contains("  /** Ragged<Int32> */\n  Tokens: RaggedTensor;", source);
    }

    [Fact]
    public void Describe_PrintsTheRaggedDeclaration()
    {
        var declared = TruRagged.Declare(TruIdentifier.Int32, false, new[] { -1, RaggedTensor.RaggedSize, 768 });

        Assert.Equal("Ragged<Int32>[*,~,768]", TypeFormatter.Format(declared));
    }

    [Fact]
    public async Task PrintedValue_IsTheJsonFormOfTheRaggedTensor()
    {
        var ragged = RaggedTensor<int>.FromRows(new[] { 1, 2, 3 }, new[] { 4 });

        var writer = new StringWriter();
        await new OutputRenderer(writer).RenderAsync(
            new[] { new PropertyResult("sys/tokens", "Tokens", 0, ragged) },
            OutputFormat.Json, default);

        using var document = JsonDocument.Parse(writer.ToString());

        var value = document.RootElement[0].GetProperty("value");
        Assert.Equal("int32", value.GetProperty("dtype").GetString());

        var shape = value.GetProperty("shape").EnumerateArray().ToArray();
        Assert.Equal(2, shape[0].GetInt32());
        Assert.Equal(JsonValueKind.Null, shape[1].ValueKind);
        Assert.True(value.TryGetProperty("offsets", out _));
        Assert.True(value.TryGetProperty("data", out _));
    }
}
