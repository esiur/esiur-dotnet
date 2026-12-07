namespace Esiur.Tests.Unit;

using System.Runtime.InteropServices;
using Esiur.Data;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;

// docs/tensor-type.md, "Region updates" and "Composing once": the parts that need no connection.
public class TensorRegionTests
{
    static Tensor<float> Counting(params int[] shape)
    {
        var tensor = new Tensor<float>(shape);
        for (var i = 0; i < tensor.Length; i++)
            tensor.Span[i] = i;
        return tensor;
    }

    static List<(int Whole, int Region, int Count)> RunsOf(int[] shape, int[] offset, int[] size)
    {
        var runs = new TensorRegion.Runs(shape, offset, size);
        var list = new List<(int, int, int)>();

        while (runs.MoveNext())
            list.Add((runs.WholeStart, runs.RegionStart, runs.Count));

        return list;
    }

    // ---- where a region lies -------------------------------------------------------------

    [Theory]
    [InlineData(new[] { 3, 4 }, new[] { 0, 0 }, new[] { 3, 4 }, true)]   // the whole tensor
    [InlineData(new[] { 3, 4 }, new[] { 0, 0 }, new[] { 1, 1 }, true)]   // at the origin
    [InlineData(new[] { 3, 4 }, new[] { 1, 1 }, new[] { 1, 2 }, true)]   // interior
    [InlineData(new[] { 3, 4 }, new[] { 2, 3 }, new[] { 1, 1 }, true)]   // touching the far edge
    [InlineData(new[] { 3, 4 }, new[] { 3, 4 }, new[] { 0, 0 }, true)]   // empty, at the end
    [InlineData(new[] { 3, 4 }, new[] { 2, 3 }, new[] { 1, 2 }, false)]  // one past the edge
    [InlineData(new[] { 3, 4 }, new[] { 3, 0 }, new[] { 1, 4 }, false)]
    [InlineData(new[] { 3, 4 }, new[] { -1, 0 }, new[] { 1, 4 }, false)]
    [InlineData(new[] { 3, 4 }, new[] { 0, 0 }, new[] { -1, 4 }, false)]
    [InlineData(new[] { 3, 4 }, new[] { 0 }, new[] { 3 }, false)]        // rank
    [InlineData(new[] { 3, 4 }, new[] { 0, 0, 0 }, new[] { 3, 4, 1 }, false)]
    [InlineData(new[] { 3, 4 }, new[] { int.MaxValue, 0 }, new[] { 1, 4 }, false)]
    [InlineData(new[] { 3, 4 }, new[] { 1, 0 }, new[] { int.MaxValue, 4 }, false)]
    [InlineData(new int[0], new int[0], new int[0], true)]               // rank 0
    public void Fits_IsExactAtEveryEdge(int[] shape, int[] offset, int[] size, bool expected)
        => Assert.Equal(expected, TensorRegion.Fits(shape, offset, size));

    [Fact]
    public void Fits_NeedsAnOffsetAndASize()
    {
        Assert.False(TensorRegion.Fits(new[] { 3, 4 }, null, new[] { 1, 1 }));
        Assert.False(TensorRegion.Fits(new[] { 3, 4 }, new[] { 0, 0 }, null));
    }

    // ---- runs ----------------------------------------------------------------------------

    [Fact]
    public void ARow_IsOneRun()
        => Assert.Equal(new[] { (4, 0, 4) }, RunsOf(new[] { 3, 4 }, new[] { 1, 0 }, new[] { 1, 4 }));

    [Fact]
    public void ABlockOfWholeRows_IsOneRun()
        => Assert.Equal(new[] { (4, 0, 8) }, RunsOf(new[] { 3, 4 }, new[] { 1, 0 }, new[] { 2, 4 }));

    [Fact]
    public void AColumn_IsOneRunPerRow()
        => Assert.Equal(
            new[] { (2, 0, 1), (6, 1, 1), (10, 2, 1) },
            RunsOf(new[] { 3, 4 }, new[] { 0, 2 }, new[] { 3, 1 }));

    [Fact]
    public void WholeTrailingDimensions_AreMergedIntoTheRun()
        => Assert.Equal(new[] { (16, 0, 8) }, RunsOf(new[] { 2, 3, 4 }, new[] { 1, 1, 0 }, new[] { 1, 2, 4 }));

    [Fact]
    public void AnInteriorBlock_IsOneRunPerLine()
        => Assert.Equal(
            new[] { (17, 0, 2), (21, 2, 2) },
            RunsOf(new[] { 2, 3, 4 }, new[] { 1, 1, 1 }, new[] { 1, 2, 2 }));

    [Fact]
    public void ARank0Tensor_IsOneElement()
        => Assert.Equal(new[] { (0, 0, 1) }, RunsOf(new int[0], new int[0], new int[0]));

    [Fact]
    public void AnEmptyRegion_HasNoRuns()
    {
        Assert.Empty(RunsOf(new[] { 3, 4 }, new[] { 1, 0 }, new[] { 0, 4 }));
        Assert.Empty(RunsOf(new[] { 3, 4 }, new[] { 1, 1 }, new[] { 2, 0 }));
        Assert.Empty(RunsOf(new[] { 0, 4 }, new[] { 0, 0 }, new[] { 0, 4 }));
    }

    // ---- copying -------------------------------------------------------------------------

    [Fact]
    public void CopyRegion_TakesTheElementsInRowMajorOrder()
    {
        var region = Counting(3, 4).CopyRegion(new[] { 1, 1 }, new[] { 2, 2 });

        Assert.Equal(new[] { 2, 2 }, region.Shape);
        Assert.Equal(new float[] { 5, 6, 9, 10 }, region.ToArray());
    }

    [Fact]
    public void CopyRegion_IsACopy()
    {
        var whole = Counting(3, 4);
        var region = whole.CopyRegion(new[] { 0, 0 }, new[] { 1, 4 });

        whole.Span[0] = 99;

        Assert.Equal(0f, region.Span[0]);
    }

    [Fact]
    public void AssignRegion_ChangesOnlyTheRegion()
    {
        var whole = Counting(3, 4);

        whole.AssignRegion(new TensorRegion(new[] { 1, 1 }, new Tensor<float>(new float[] { -1, -2, -3, -4 }, 2, 2)));

        Assert.Equal(new float[] { 0, 1, 2, 3, 4, -1, -2, 7, 8, -3, -4, 11 }, whole.ToArray());
    }

    [Fact]
    public void RegionsOfEveryRank_AgreeWithElementByElementIndexing()
    {
        var random = new Random(20261206);

        for (var round = 0; round < 300; round++)
        {
            var rank = random.Next(1, 5);
            var shape = new int[rank];
            var offset = new int[rank];
            var size = new int[rank];

            for (var i = 0; i < rank; i++)
            {
                shape[i] = random.Next(1, 6);
                size[i] = random.Next(0, shape[i] + 1);
                offset[i] = random.Next(0, shape[i] - size[i] + 1);
            }

            var whole = Counting(shape);
            var region = whole.CopyRegion(offset, size);

            // Read every element of the region by its indices in the whole tensor.
            var index = new int[rank];
            var position = 0;

            if (region.Length > 0)
            {
                while (true)
                {
                    var at = new int[rank];
                    for (var i = 0; i < rank; i++)
                        at[i] = offset[i] + index[i];

                    Assert.Equal(whole[at], region.Span[position++]);

                    var dimension = rank - 1;
                    while (dimension >= 0 && ++index[dimension] == size[dimension])
                        index[dimension--] = 0;

                    if (dimension < 0)
                        break;
                }
            }

            Assert.Equal(region.Length, position);

            // Writing the negated region back changes exactly those elements.
            var negated = new Tensor<float>(size);
            for (var i = 0; i < negated.Length; i++)
                negated.Span[i] = -1 - region.Span[i];

            var target = Counting(shape);
            target.AssignRegion(new TensorRegion(offset, negated));

            var changed = 0;
            for (var i = 0; i < target.Length; i++)
                if (target.Span[i] != i)
                {
                    Assert.Equal(-1 - i, target.Span[i]);
                    changed++;
                }

            Assert.Equal(region.Length, changed);
        }
    }

    [Fact]
    public void ARegionThatDoesNotFit_IsRefusedWithBothShapes()
    {
        var whole = Counting(2, 3);

        var copy = Assert.Throws<ArgumentException>(() => whole.CopyRegion(new[] { 1, 0 }, new[] { 1, 4 }));
        Assert.Equal("Tensor<Float32>[2,3] has no region of size [1,4] at offset [1,0].", copy.Message);

        var assign = Assert.Throws<ArgumentException>(() =>
            whole.AssignRegion(new TensorRegion(new[] { 2, 0 }, new Tensor<float>(1, 3))));
        Assert.StartsWith("Tensor<Float32>[2,3] has no region of size [1,3] at offset [2,0].", assign.Message);

        // Rank is part of where a region lies.
        Assert.Throws<ArgumentException>(() => whole.CopyRegion(new[] { 0 }, new[] { 2 }));
    }

    [Fact]
    public void AssignRegion_NeverConvertsTheElementType()
    {
        var whole = Counting(2, 3);

        var exception = Assert.Throws<ArgumentException>(() =>
            whole.AssignRegion(new TensorRegion(new[] { 0, 0 }, new Tensor<double>(1, 3))));

        Assert.Contains("the element type of a tensor is never converted", exception.Message);
    }

    [Fact]
    public void ARegion_HasTheRankOfItsValueAndNoNegativeOffset()
    {
        Assert.Throws<ArgumentException>(() => new TensorRegion(new[] { 0 }, new Tensor<float>(1, 3)));
        Assert.Throws<ArgumentException>(() => new TensorRegion(new[] { 0, -1 }, new Tensor<float>(1, 3)));

        var region = new TensorRegion(new[] { 1, 0 }, new Tensor<float>(1, 3));
        Assert.Equal(new[] { 1, 0 }, region.Offset);
        Assert.True(region.FitsInto(Counting(2, 3)));
        Assert.False(region.FitsInto(Counting(1, 3)));
        Assert.False(region.FitsInto(new Tensor<double>(2, 3)));
        Assert.Equal("Tensor<Float32>[1,3] at [1,0]", region.ToString());
    }

    [Fact]
    public void ARegionOfARectangularArray_IsCopiedWithoutCopyingTheArray()
    {
        var grid = new float[,] { { 1, 2, 3 }, { 4, 5, 6 }, { 7, 8, 9 } };

        var region = Assert.IsType<Tensor<float>>(Tensor.CopyRegionOf(grid, new[] { 1, 1 }, new[] { 2, 2 }));
        Assert.Equal(new[] { 2, 2 }, region.Shape);
        Assert.Equal(new float[] { 5, 6, 8, 9 }, region.ToArray());

        // Float16 is a struct and takes the pinned path.
        var halves = new Float16[,] { { (Float16)1f, (Float16)2f }, { (Float16)3f, (Float16)4f } };
        var column = Assert.IsType<Tensor<Float16>>(Tensor.CopyRegionOf(halves, new[] { 0, 1 }, new[] { 2, 1 }));
        Assert.Equal(new[] { 2f, 4f }, column.ToArray().Select(value => (float)value));

        var refused = Assert.Throws<ArgumentException>(() => Tensor.CopyRegionOf(grid, new[] { 3, 0 }, new[] { 1, 3 }));
        Assert.Equal("Tensor<Float32>[3,3] has no region of size [1,3] at offset [3,0].", refused.Message);
    }

    [Fact]
    public void WithSameBuffer_IsANewObjectOverTheSameElements()
    {
        var first = Counting(2, 2);
        var second = Assert.IsType<Tensor<float>>(first.WithSameBuffer());

        Assert.NotSame(first, second);
        Assert.Equal(first.Shape, second.Shape);

        Assert.True(MemoryMarshal.TryGetArray<float>(first.Data, out var a));
        Assert.True(MemoryMarshal.TryGetArray<float>(second.Data, out var b));
        Assert.Same(a.Array, b.Array);

        second.Span[0] = 42;
        Assert.Equal(42f, first.Span[0]);
    }

    // ---- composing once ------------------------------------------------------------------

    public static IEnumerable<object[]> PacketShapes()
    {
        yield return new object[] { new[] { 0 } };          // no elements
        yield return new object[] { new int[0] };           // rank 0
        yield return new object[] { new[] { 2, 3 } };       // one length byte everywhere
        yield return new object[] { new[] { 64 } };         // the list passes 255 bytes, the tensor does not
        yield return new object[] { new[] { 3, 100 } };     // two length bytes
        yield return new object[] { new[] { 256, 70 } };    // three length bytes
    }

    [Theory]
    [MemberData(nameof(PacketShapes))]
    public void TheSharedPacket_IsWhatTheGeneralComposerWrites(int[] shape)
    {
        var warehouse = new Warehouse();
        var tensor = Counting(shape);
        var generation = Guid.NewGuid().ToByteArray();
        var recordedAt = new DateTime(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);

        // A whole value.
        var whole = new object[] { 7u, generation, 12345UL, recordedAt, (byte)3 };
        var shared = SharedPropertyPacket.Compose(
            EpPacketNotification.PropertyModified, whole, tensor, warehouse, out var elementBytes, out var elementOffset);

        var general = Codec.Compose(whole.Append(tensor).ToArray(), warehouse, null);

        Assert.Equal((byte)(0x20 | (byte)EpPacketNotification.PropertyModified), shared[0]);
        Assert.Equal(general, shared.AsSpan(1).ToArray());
        Assert.Equal(tensor.ByteLength, elementBytes);
        Assert.Equal(shared.Length, elementOffset + elementBytes);

        // A region: the revision it builds on and the offset go before the value.
        var offset = SharedPropertyPacket.ToWire(new int[shape.Length]);
        var region = new object[] { 7u, generation, 12345UL, recordedAt, (byte)3, 12344UL, offset };
        var sharedRegion = SharedPropertyPacket.Compose(
            EpPacketNotification.PropertyRegionModified, region, tensor, warehouse, out _, out _);

        Assert.Equal((byte)(0x20 | (byte)EpPacketNotification.PropertyRegionModified), sharedRegion[0]);
        Assert.Equal(
            Codec.Compose(region.Append(tensor).ToArray(), warehouse, null),
            sharedRegion.AsSpan(1).ToArray());
    }

    [Fact]
    public void TheNotificationIdentifier_IsTwo()
        => Assert.Equal(0x2, (byte)EpPacketNotification.PropertyRegionModified);
}
