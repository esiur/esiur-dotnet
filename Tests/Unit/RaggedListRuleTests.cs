using System.Collections;
using Esiur.Data;

namespace Esiur.Tests.Unit;

// Rule 2r of docs/tensor-ragged.md ("Casting") on the CLR forms a list can take: a rectangular
// array is a tensor, never a list, and raw data (byte[]) is a list of numbers only for UInt8.
public class RaggedListRuleTests
{
    static readonly TruRagged Rows3 = new(TruIdentifier.Float32, false,
        new[] { TruRagged.FreeSize, TruRagged.RaggedSize, 3u });

    static readonly TruRagged Rows = new(TruIdentifier.Float32, false,
        new[] { TruRagged.FreeSize, TruRagged.RaggedSize });

    [Fact]
    public void ARectangularArrayItem_IsATensorOfTheRemainingDimensions()
    {
        var list = new List<object>
        {
            new float[,] { { 1, 2, 3 }, { 4, 5, 6 } },
            new float[0, 3],
            new float[,] { { 7, 8, 9 } },
        };

        var ragged = Assert.IsType<RaggedTensor<float>>(RaggedTensor.FromList(Rows3, list));
        Assert.Equal("Ragged<Float32>[3,~,3]", ragged.ToString());
        Assert.Equal(new uint[] { 0, 2, 2, 3 }, ragged.Offsets[0]);
        Assert.Equal(new[] { 1f, 2, 3, 4, 5, 6, 7, 8, 9 }, ragged.Values.ToArray());

        // Sent as an argument: the list converts the same way.
        var sent = Assert.IsType<RaggedTensor<float>>(TensorCaster.ConformToDeclared(Rows3, list));
        Assert.Equal(new uint[] { 0, 2, 2, 3 }, sent.Offsets[0]);
    }

    [Fact]
    public void ARectangularArray_IsRefusedWithTheReasonOfRule2r()
    {
        // Of another element type, as a tensor of it would be.
        var other = Assert.Throws<RaggedListException>(() => RaggedTensor.FromList(Rows3,
            new List<object> { new int[,] { { 1, 2, 3 } } }));
        Assert.Equal("item [0] is Tensor<Int32>[1,3] where Tensor<Float32>[*,3] is needed", other.Message);

        // Where a list is needed.
        var row = Assert.Throws<RaggedListException>(() => RaggedTensor.FromList(Rows,
            new List<object> { new float[,] { { 1, 2 } } }));
        Assert.Equal("item [0] is Tensor<Float32>[1,2] where Tensor<Float32>[*] is needed", row.Message);

        var whole = Assert.Throws<RaggedListException>(() => RaggedTensor.FromList(Rows3, new float[2, 3]));
        Assert.Equal("item [] is not a list", whole.Message);

        // Of no element type.
        var objects = Assert.Throws<RaggedListException>(() => RaggedTensor.FromList(Rows3,
            new List<object> { new object[,] { { 1, 2, 3 } } }));
        Assert.Equal("item [0] does not convert to Float32", objects.Message);

        // A rectangular array for the whole value is a dense tensor, left for the shape check.
        var dense = new float[2, 3];
        Assert.Same(dense, TensorCaster.ConformToDeclared(Rows3, dense));
    }

    [Fact]
    public void RawData_IsAListOfNumbersOnlyForUInt8()
    {
        var refused = Assert.Throws<RaggedListException>(() => RaggedTensor.FromList(Rows,
            new List<object> { new float[] { 1, 2 }, new byte[] { 3, 4 } }));
        Assert.Equal("item [1] does not convert to Float32", refused.Message);

        var cast = Assert.Throws<InvalidCastException>(() => TensorCaster.ConformToDeclared(Rows,
            new List<object> { new byte[] { 3, 4 } }));
        Assert.EndsWith("item [0] does not convert to Float32.", cast.Message);

        var bytes = new TruRagged(TruIdentifier.UInt8, false, new[] { TruRagged.FreeSize, TruRagged.RaggedSize });
        var taken = Assert.IsType<RaggedTensor<byte>>(RaggedTensor.FromList(bytes,
            new List<object> { new byte[] { 3, 4 }, new byte[0] }));
        Assert.Equal(new uint[] { 0, 2, 2 }, taken.Offsets[0]);
        Assert.Equal(new byte[] { 3, 4 }, taken.Values.ToArray());
    }
}
