using Esiur.Data;
using Esiur.Serving;

namespace Esiur.Tests.Unit.Serving;

// Joining and cutting the tensors of a batch (docs/serving.md, "Two forms"), for every element type.
public class TensorBatchTests
{
    public static IEnumerable<object[]> ElementTypes()
    {
        yield return new object[] { typeof(bool) };
        yield return new object[] { typeof(byte) };
        yield return new object[] { typeof(sbyte) };
        yield return new object[] { typeof(ushort) };
        yield return new object[] { typeof(short) };
        yield return new object[] { typeof(uint) };
        yield return new object[] { typeof(int) };
        yield return new object[] { typeof(float) };
        yield return new object[] { typeof(ulong) };
        yield return new object[] { typeof(long) };
        yield return new object[] { typeof(double) };
        yield return new object[] { typeof(Float16) };
        yield return new object[] { typeof(BFloat16) };
        yield return new object[] { typeof(Float8E4M3) };
        yield return new object[] { typeof(Float8E5M2) };
    }

    [Fact]
    public void EveryElementTypeIsCovered()
    {
        var covered = ElementTypes().Select(x => Tensor.GetElementIdentifier((Type)x[0])).ToHashSet();
        var all = Enum.GetValues<TruIdentifier>().Where(Tensor.IsElementType).Cast<TruIdentifier?>().ToHashSet();
        Assert.Equal(all, covered);
    }

    [Theory]
    [MemberData(nameof(ElementTypes))]
    public void JoinSplitPadAndToRagged_KeepEveryElement(Type element)
        => typeof(TensorBatchTests).GetMethod(nameof(Check), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .MakeGenericMethod(element).Invoke(null, null);

    /// <summary>Distinct values of <typeparamref name="T"/> from their bits, so that every byte is checked.</summary>
    static T[] Values<T>(int count, int seed) where T : unmanaged
    {
        var values = new T[count];
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan());
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = typeof(T) == typeof(bool) ? (byte)((i + seed) % 2) : (byte)(i * 7 + seed + 1);
        return values;
    }

    static void Check<T>() where T : unmanaged
    {
        var a = new Tensor<T>(Values<T>(6, 1), 2, 3);
        var b = new Tensor<T>(Values<T>(3, 2), 1, 3);
        var none = new Tensor<T>(0, 3);

        var joined = TensorBatch.Join(new[] { a, none, b });
        Assert.Equal(new[] { 3, 3 }, joined.Shape);
        Assert.Equal(a.ToArray().Concat(b.ToArray()), joined.ToArray());

        var parts = TensorBatch.Split(joined, new[] { 2, 0, 1 });
        Assert.Equal(3, parts.Length);
        Assert.Equal(new[] { 2, 3 }, parts[0].Shape);
        Assert.Equal(a.ToArray(), parts[0].ToArray());
        Assert.Equal(new[] { 0, 3 }, parts[1].Shape);
        Assert.Equal(b.ToArray(), parts[2].ToArray());

        // Split copies: a part does not keep the joined rows alive.
        Assert.False(System.Runtime.InteropServices.MemoryMarshal.TryGetArray<T>(parts[0].Data, out var segment)
            && System.Runtime.InteropServices.MemoryMarshal.TryGetArray<T>(joined.Data, out var whole)
            && ReferenceEquals(segment.Array, whole.Array));

        var shorter = new Tensor<T>(Values<T>(1, 3), 1);
        var longer = new Tensor<T>(Values<T>(3, 4), 3);
        var empty = new Tensor<T>(0);
        var fill = Values<T>(1, 9)[0];

        var (values, mask) = TensorBatch.Pad(new[] { shorter, empty, longer }, fill);
        Assert.Equal(new[] { 3, 3 }, values.Shape);
        Assert.Equal(new[] { 3, 3 }, mask.Shape);
        Assert.Equal(new[] { shorter[0], fill, fill, fill, fill, fill, longer[0], longer[1], longer[2] }, values.ToArray());
        Assert.Equal(new[] { true, false, false, false, false, false, true, true, true }, mask.ToArray());

        var ragged = TensorBatch.ToRagged(new[] { shorter, empty, longer });
        Assert.Equal(new[] { 3, RaggedTensor.RaggedSize }, ragged.Shape);
        var rows = ragged.ToRows();
        Assert.Equal(shorter.ToArray(), rows[0]);
        Assert.Empty(rows[1]);
        Assert.Equal(longer.ToArray(), rows[2]);
    }

    [Fact]
    public void EmptyBatches()
    {
        var (values, mask) = TensorBatch.Pad(Array.Empty<Tensor<float>>(), 0f);
        Assert.Equal(new[] { 0, 0 }, values.Shape);
        Assert.Equal(new[] { 0, 0 }, mask.Shape);

        (values, mask) = TensorBatch.Pad(new[] { new Tensor<float>(0), new Tensor<float>(0) }, 0f);
        Assert.Equal(new[] { 2, 0 }, values.Shape);

        Assert.Equal(new[] { 0, RaggedTensor.RaggedSize }, TensorBatch.ToRagged(Array.Empty<Tensor<int>>()).Shape);
        Assert.Empty(TensorBatch.Split(new Tensor<int>(0, 4), Array.Empty<int>()));

        var nothing = TensorBatch.Join(new[] { new Tensor<int>(0, 2), new Tensor<int>(0, 2) });
        Assert.Equal(new[] { 0, 2 }, nothing.Shape);

        // A trailing size of 0.
        var flat = TensorBatch.Join(new[] { new Tensor<int>(2, 0), new Tensor<int>(3, 0) });
        Assert.Equal(new[] { 5, 0 }, flat.Shape);
        Assert.Equal(new[] { 2, 0 }, TensorBatch.Split(flat, new[] { 2, 3 })[0].Shape);
    }

    [Fact]
    public void WhatCannotBeJoinedOrCut_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => TensorBatch.Join(Array.Empty<Tensor<int>>()));
        Assert.Throws<ArgumentException>(() => TensorBatch.Join(new[] { new Tensor<int>() }));
        Assert.Throws<ArgumentException>(() => TensorBatch.Join(new[] { new Tensor<int>(1, 2), new Tensor<int>(1, 3) }));
        Assert.Throws<ArgumentException>(() => TensorBatch.Join(new[] { new Tensor<int>(1, 2), new Tensor<int>(1, 2, 1) }));
        Assert.Throws<ArgumentException>(() => TensorBatch.Split(new Tensor<int>(3, 2), new[] { 1, 1 }));
        Assert.Throws<ArgumentException>(() => TensorBatch.Split(new Tensor<int>(3, 2), new[] { 4, -1 }));
        Assert.Throws<ArgumentException>(() => TensorBatch.Split(new Tensor<int>(), new[] { 1 }));
        Assert.Throws<ArgumentException>(() => TensorBatch.Pad(new[] { new Tensor<int>(1, 2) }, 0));
        Assert.Throws<ArgumentException>(() => TensorBatch.ToRagged(new[] { new Tensor<int>() }));
    }
}
