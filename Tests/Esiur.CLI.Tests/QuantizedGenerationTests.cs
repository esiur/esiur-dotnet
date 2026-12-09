using Esiur.CLI.Generation;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Resource;

namespace Esiur.CLI.Tests;

public static class PeerTypes
{
    // A record of the peer whose last segment is the imported name: TypeDef Esiur.CLI.Tests.QuantizedTensor.
    [Export]
    public class QuantizedTensor : IRecord
    {
        [Export]
        public int Bits { get; set; }
    }
}

[Resource]
public partial class QuantizedStubSource
{
    [Export]
    public Esiur.Data.QuantizedTensor? Weights { get; set; }

    [Export]
    public PeerTypes.QuantizedTensor? Settings { get; set; }

    [Export]
    public Tensor<Float8E4M3>? Activations { get; set; }

    [Export]
    public Esiur.Data.QuantizedTensor[] Layers(int count) => Array.Empty<Esiur.Data.QuantizedTensor>();
}

// docs/tensor-quantized.md, "Tooling": the well-known record in `esiur generate typescript`.
public sealed class QuantizedGenerationTests
{
    static readonly IReadOnlyDictionary<ulong, string> NoNames = new Dictionary<ulong, string>();

    [Fact]
    public void TypeScriptType_IsTheLibrarysClass()
    {
        var reference = new TruTypeDef(false, WellKnownTypeDefs.QuantizedTensor);

        Assert.Equal("QuantizedTensor", TypeScriptTypeMapper.Map(reference, NoNames));
        Assert.Equal("QuantizedTensor | null", TypeScriptTypeMapper.Map(new TruTypeDef(true, WellKnownTypeDefs.QuantizedTensor), NoNames));
        Assert.True(TypeScriptTypeMapper.UsesQuantizedTensor(reference));
        Assert.True(TypeScriptTypeMapper.UsesQuantizedTensor(
            new TruComposite(TruIdentifier.TypedList, false, new Tru[] { reference }, typeof(Esiur.Data.QuantizedTensor[]))));
        Assert.False(TypeScriptTypeMapper.UsesQuantizedTensor(new TruPrimitive(TruIdentifier.Int32, false, typeof(int))));

        // A declared FP8 tensor is a tensor, its element type said in the comment.
        var activations = TruTensor.Declare(TruIdentifier.Float8E5M2, false, new[] { -1, 4 });
        Assert.Equal("Tensor", TypeScriptTypeMapper.Map(activations, NoNames));
        Assert.Equal("Tensor<Float8E5M2>[*,4]", TypeScriptTypeMapper.DescribeTensors(activations));
    }

    [Fact]
    public void TypeScriptStub_ImportsTheRecord_AndGivesAPeerTypeOfTheSameNameItsFullName()
    {
        var definition = new LocalTypeDef(typeof(QuantizedStubSource), new Warehouse());
        var source = TypeScriptStubGenerator.Generate(definition, "sys/model").Replace("\r\n", "\n");
        source = source.Replace(" | null", "").Replace("?", "");

        Assert.Contains("import type { QuantizedTensor, Tensor } from \"esiur\";", source);

        // The library's class is used, never generated.
        Assert.Contains("  Weights: QuantizedTensor;", source);
        Assert.Contains("Layers(count: number): PromiseLike<QuantizedTensor[]>;", source);
        Assert.DoesNotContain("interface QuantizedTensor ", source);

        // The peer's record takes its sanitized full name.
        Assert.Contains("export interface Esiur_CLI_Tests_QuantizedTensor {", source);
        Assert.Contains("  Settings: Esiur_CLI_Tests_QuantizedTensor;", source);

        Assert.Contains("  /** Tensor<Float8E4M3> */\n  Activations: Tensor;", source);
    }
}
