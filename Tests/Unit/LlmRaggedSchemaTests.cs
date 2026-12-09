using System.Text.Json;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Resource;
using Esiur.Schema.Llm;

namespace Esiur.Tests.Unit;

[Resource]
public partial class LlmRaggedTooling
{
    [Export]
    [TensorShape(-1, TensorShapeAttribute.Ragged)]
    public RaggedTensor<int>? Tokens { get; set; }

    [Export]
    [TensorShape(-1, TensorShapeAttribute.Ragged, 3)]
    public RaggedTensor<float>? Points { get; set; }

    [Export]
    public RaggedTensor<long>? Empty { get; set; }

    [Export]
    [return: TensorShape(-1, TensorShapeAttribute.Ragged, 768)]
    public RaggedTensor<float> Embed([TensorShape(2, TensorShapeAttribute.Ragged)] RaggedTensor<int> tokens)
        => RaggedTensor<float>.FromRows(new float[0]);
}

// docs/tensor-ragged.md, "JSON": the LLM schema writes {"dtype","shape"} for a ragged value, with
// null for each ragged dimension and without offsets or elements, and names the declaration.
public sealed class LlmRaggedSchemaTests
{
    [Fact]
    public void LlmSchema_NamesTheRaggedDeclarationAndSummarisesTheValue()
    {
        var resource = new LlmRaggedTooling
        {
            Tokens = RaggedTensor<int>.FromRows(new[] { 1, 2, 3 }, new[] { 4 }),
            Points = new RaggedTensor<float>(
                new[] { 1, RaggedTensor.RaggedSize, 3 }, new[] { new uint[] { 0, 2 } }, new Tensor<float>(2, 3)),
        };

        var model = LlmTypeModel.FromTypeDef(new LocalTypeDef(typeof(LlmRaggedTooling), new Warehouse()));
        using var document = JsonDocument.Parse(model.ToJson(resource));

        JsonElement Property(string name) => document.RootElement.GetProperty("properties")
            .EnumerateArray().Single(x => x.GetProperty("name").GetString() == name);

        var tokens = Property("Tokens");
        Assert.Equal("Ragged<Int32>[*,~]", tokens.GetProperty("type").GetString()!.TrimEnd('?'));

        var value = tokens.GetProperty("value");
        Assert.Equal("int32", value.GetProperty("dtype").GetString());
        var shape = value.GetProperty("shape").EnumerateArray().ToArray();
        Assert.Equal(2, shape.Length);
        Assert.Equal(2, shape[0].GetInt32());
        Assert.Equal(JsonValueKind.Null, shape[1].ValueKind);
        Assert.False(value.TryGetProperty("offsets", out _));
        Assert.False(value.TryGetProperty("data", out _));

        var points = Property("Points");
        Assert.Equal("Ragged<Float32>[*,~,3]", points.GetProperty("type").GetString()!.TrimEnd('?'));
        Assert.Equal("[1,null,3]", points.GetProperty("value").GetProperty("shape").GetRawText().Replace(" ", "").Replace("\n", "").Replace("\r", ""));

        Assert.Equal("Ragged<Int64>", Property("Empty").GetProperty("type").GetString()!.TrimEnd('?'));
        Assert.Equal(JsonValueKind.Null, Property("Empty").GetProperty("value").ValueKind);

        var embed = document.RootElement.GetProperty("functions").EnumerateArray()
            .Single(x => x.GetProperty("name").GetString() == "Embed");
        Assert.Equal("Ragged<Float32>[*,~,768]", embed.GetProperty("returns").GetString()!.TrimEnd('?'));
    }
}
