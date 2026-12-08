namespace Esiur.Tests.Unit;

using Esiur.Data;
using Esiur.Resource;

// The building blocks of docs/tensor-large.md and docs/tensor-reattach.md.
public class TensorLargeTests
{
    static string Text(List<(int[] Offset, int[] Size)> boxes)
        => string.Join(" ", boxes.Select(b => $"{string.Join(",", b.Offset)}+{string.Join(",", b.Size)}"));

    // ---- heads ---------------------------------------------------------------------------

    [Fact]
    public void AHead_IsTheDescriptorOfItsTensorAndNoContent()
    {
        var tensor = new Tensor<float>(2, 3);
        var whole = Codec.Compose(tensor, null, null);
        var head = Codec.Compose(TensorHead.Of(tensor), null, null);

        // The same descriptor, 24 bytes of elements fewer, and a shorter length.
        Assert.Equal(whole.Length - 24, head.Length);
        Assert.Equal(whole.AsSpan(2, head.Length - 2).ToArray(), head.AsSpan(2).ToArray());

        var parsed = ParsedTdu.ParseSync(head, 0, (uint)head.Length, null);
        Assert.True(TensorHead.TryRead(parsed, out var read));
        Assert.Equal(TruIdentifier.Float32, read!.ElementType);
        Assert.Equal(new[] { 2, 3 }, read.Shape);
        Assert.Equal(24, read.ByteLength);
        Assert.Equal("Tensor<Float32>[2,3]", read.ToString());
    }

    [Fact]
    public void AHead_IsAParseErrorWhereAValueIsExpected()
    {
        // A parse error, never a value above a limit (docs/tensor-arguments.md, "Where a head
        // is valid").
        var head = Codec.Compose(new TensorHead(TruIdentifier.Int16, 4), null, null);

        var error = Assert.ThrowsAny<Exception>(() => Codec.ParseSync(head, 0, null));
        Assert.IsNotType<ParserLimitException>(error);
        Assert.Equal("Tensor<Int16>[4] requires 8 content bytes; none follow the descriptor.", error.Message);

        // In a list, too: only the state of a property may be a head.
        var list = Codec.Compose(new object[] { 1, new TensorHead(TruIdentifier.Int16, 4) }, null, null);
        Assert.IsNotType<ParserLimitException>(Assert.ThrowsAny<Exception>(() => Codec.ParseSync(list, 0, null)));
    }

    [Fact]
    public void ATensorWithoutElements_IsNeverAHead()
    {
        Assert.Throws<ArgumentException>(() => new TensorHead(TruIdentifier.Float32, 0, 3));

        var empty = Codec.Compose(new Tensor<float>(0, 3), null, null);
        var parsed = ParsedTdu.ParseSync(empty, 0, (uint)empty.Length, null);

        Assert.False(TensorHead.TryRead(parsed, out _));
        Assert.IsType<Tensor<float>>(Codec.ParseSync(empty, 0, null).Item2);
    }

    // ---- chunks --------------------------------------------------------------------------

    [Fact]
    public void Chunks_AreSlabsOfWholeRows()
    {
        var chunks = TensorChunks.Plan(new[] { 64, 256 }, 4, 16 * 1024);
        Assert.Equal("0,0+16,256 16,0+16,256 32,0+16,256 48,0+16,256", Text(chunks));

        // The last slab takes what is left.
        Assert.Equal("0,0+3,4 3,0+3,4 6,0+1,4", Text(TensorChunks.Plan(new[] { 7, 4 }, 2, 24)));

        // Everything in one chunk when it fits.
        Assert.Equal("0,0+7,4", Text(TensorChunks.Plan(new[] { 7, 4 }, 2, 56)));
    }

    [Fact]
    public void ARowThatIsTooLarge_IsCutAlongTheNextDimension()
    {
        // Rows of 10 elements and chunks of 4.
        var chunks = TensorChunks.Plan(new[] { 2, 10 }, 4, 16);
        Assert.Equal("0,0+1,4 0,4+1,4 0,8+1,2 1,0+1,4 1,4+1,4 1,8+1,2", Text(chunks));

        // Three dimensions: a plane of 6 does not fit 4, a row of 3 does.
        Assert.Equal("0,0,0+1,1,3 0,1,0+1,1,3 1,0,0+1,1,3 1,1,0+1,1,3",
            Text(TensorChunks.Plan(new[] { 2, 2, 3 }, 1, 4)));

        // An element larger than the bound is a chunk of its own.
        Assert.Equal("0+1 1+1", Text(TensorChunks.Plan(new[] { 2 }, 8, 4)));
    }

    [Fact]
    public void Chunks_OfABoxKeepItsOffset()
    {
        var chunks = TensorChunks.Plan(new[] { 8, 2 }, new[] { 5, 3 }, 4, 24);
        Assert.Equal("8,2+2,3 10,2+2,3 12,2+1,3", Text(chunks));

        Assert.Empty(TensorChunks.Plan(new[] { 0, 0 }, new[] { 0, 3 }, 4, 24));
    }

    [Fact]
    public void Chunks_AreMadeOneAtATime_InThePlansOrder()
    {
        // The same chunks as the plan, in the same order.
        foreach (var (shape, bound) in new[] { (new[] { 2, 10 }, 16L), (new[] { 2, 2, 3 }, 4L), (new[] { 64, 256 }, 16L * 1024) })
            Assert.Equal(Text(TensorChunks.Plan(shape, 4, bound)),
                Text(TensorChunks.Enumerate(new int[shape.Length], shape, 4, bound).ToList()));

        // A load of a billion one-byte chunks keeps only the next one: the first comes at once.
        var first = TensorChunks.Enumerate(new[] { 0, 0 }, new[] { 1 << 15, 1 << 15 }, 1, 1).Take(3).ToList();
        Assert.Equal("0,0+1,1 0,1+1,1 0,2+1,1", Text(first));

        Assert.Throws<ArgumentException>(() => TensorChunks.Enumerate(new[] { 0 }, new[] { 1, 1 }, 4, 16));
    }

    // ---- the change log ------------------------------------------------------------------

    static string Text(RegionLog log)
        => string.Join(" ", log.Entries.Select(e => $"{e.Revision}:{string.Join(",", e.Offset)}+{string.Join(",", e.Size)}"));

    [Fact]
    public void TheLog_KeepsNoBoxInsideAnother()
    {
        var log = new RegionLog(10);

        log.Add(11, new[] { 0, 0 }, new[] { 1, 4 }, 64);
        log.Add(12, new[] { 2, 0 }, new[] { 1, 4 }, 64);
        Assert.Equal("11:0,0+1,4 12:2,0+1,4", Text(log));

        // The same row again: one box, at the later revision.
        log.Add(13, new[] { 0, 0 }, new[] { 1, 4 }, 64);
        Assert.Equal("12:2,0+1,4 13:0,0+1,4", Text(log));

        // A part of a box that is there: the box stays, and is newer.
        log.Add(14, new[] { 2, 1 }, new[] { 1, 2 }, 64);
        Assert.Equal("13:0,0+1,4 14:2,0+1,4", Text(log));

        // A box that covers both replaces both.
        log.Add(15, new[] { 0, 0 }, new[] { 3, 4 }, 64);
        Assert.Equal("15:0,0+3,4", Text(log));
    }

    [Fact]
    public void AboveItsMaximum_TheTwoOldestBoxesBecomeOne()
    {
        var log = new RegionLog(0);

        log.Add(1, new[] { 0, 0 }, new[] { 1, 4 }, 3);
        log.Add(2, new[] { 5, 0 }, new[] { 1, 4 }, 3);
        log.Add(3, new[] { 9, 0 }, new[] { 1, 4 }, 3);
        log.Add(4, new[] { 2, 0 }, new[] { 1, 4 }, 3);

        // Rows 0 and 5 become rows 0 to 5 at revision 2; that box holds row 2, so it takes
        // revision 4 and moves behind row 9.
        Assert.Equal("3:9,0+1,4 4:0,0+6,4", Text(log));
    }

    [Fact]
    public void Since_AnswersWithTheBoxesAfterAnAge()
    {
        var log = new RegionLog(10);

        log.Add(11, new[] { 0, 0 }, new[] { 1, 4 }, 64);
        log.Add(12, new[] { 20, 0 }, new[] { 2, 4 }, 64);
        log.Add(13, new[] { 40, 0 }, new[] { 1, 4 }, 64);

        var shape = new[] { 100, 4 };

        Assert.Equal("0,0+1,4 20,0+2,4 40,0+1,4", Text(log.Since(10, shape, 16)!));
        Assert.Equal("20,0+2,4 40,0+1,4", Text(log.Since(11, shape, 16)!));
        Assert.Equal("40,0+1,4", Text(log.Since(12, shape, 16)!));

        // Older than the floor: the log cannot say what changed before it.
        Assert.Null(log.Since(9, shape, 16));

        // Nothing after the age: the caller compares ages before it asks.
        Assert.Null(log.Since(13, shape, 16));
    }

    [Fact]
    public void Since_MergesTheNearestBoxesAndGivesUpAboveHalfOfTheTensor()
    {
        var log = new RegionLog(0);

        log.Add(1, new[] { 0, 0 }, new[] { 1, 4 }, 64);
        log.Add(2, new[] { 2, 0 }, new[] { 1, 4 }, 64);
        log.Add(3, new[] { 40, 0 }, new[] { 1, 4 }, 64);

        var shape = new[] { 100, 4 };

        // Rows 0 and 2 are the nearest pair.
        Assert.Equal("0,0+3,4 40,0+1,4", Text(log.Since(0, shape, 2)!));

        // One box would be rows 0 to 40: 41 of 100 rows, still a delta.
        Assert.Equal("0,0+41,4", Text(log.Since(0, shape, 1)!));

        // Of 80 rows it would be more than half, so the tensor is sent whole.
        Assert.Null(log.Since(0, new[] { 80, 4 }, 1));
    }
}
