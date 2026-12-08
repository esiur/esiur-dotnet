using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Protocol;
using Esiur.Resource;

namespace Esiur.Tests.Unit;

[Export]
public class TensorRecord : IRecord
{
    public string? Label { get; set; }

    [TensorShape(4)]
    public Tensor<float>? Fixed { get; set; }

    public Tensor<float>? Free { get; set; }
}

[Resource]
public partial class TensorDeclarations
{
    [Export]
    [TensorShape(-1, 768)]
    public Tensor<float>? Embeddings { get; set; }

    [Export]
    public Tensor<byte>? Image { get; set; }

    [Export]
    [return: TensorShape(2)]
    public Tensor<double> Pair([TensorShape(3, -1)] Tensor<short> input) => new Tensor<double>(2);

    [Export]
    [TensorShape(16)]
    public event ResourceEventHandler<Tensor<Float16>>? Sample;

    public void Raise(Tensor<Float16> value) => Sample?.Invoke(value);
}

// docs/tensor-type.md. The exact bytes are pinned twice: here from the specification, and in
// TensorConformanceFixtureTests against the vectors the TypeScript implementation produced.
public class TensorTypeTests
{
    static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    static byte[] Compose(object value, Warehouse? warehouse = null)
        => Codec.Compose(value, warehouse ?? Warehouse.Default, null);

    static object Parse(byte[] bytes, Warehouse? warehouse = null)
    {
        var (consumed, parsed) = Codec.ParseSync(bytes, 0, warehouse ?? Warehouse.Default);
        Assert.Equal((uint)bytes.Length, consumed);
        return parsed;
    }

    static T RoundTrip<T>(T value) where T : notnull
        => Assert.IsType<T>(Parse(Compose(value)));

    static TruTensor ParseDescriptor(byte[] bytes)
    {
        var result = Tru.Parse(bytes, 0, Warehouse.Default);
        Assert.Equal((uint)bytes.Length, result.Size);
        return Assert.IsType<TruTensor>(result.Value);
    }

    // ---- descriptor ---------------------------------------------------------------------

    [Fact]
    public void Descriptor_ComposesElementRankAndLittleEndianSizes()
    {
        var declared = new TruTensor(TruIdentifier.Float32, false, new[] { TruTensor.FreeSize, 768u });

        Assert.Equal("490a02ffffffff00030000", Hex(declared.Compose(null!)));
        Assert.Equal("Tensor<Float32>[*,768]", declared.ToString());
        Assert.False(declared.IsFixed);
    }

    [Fact]
    public void Descriptor_AnyRankIsThreeBytes()
    {
        var declared = new TruTensor(TruIdentifier.UInt8, true);

        Assert.Equal("c903ff", Hex(declared.Compose(null!)));
        Assert.Equal("Tensor<UInt8>?", declared.ToString());

        var parsed = ParseDescriptor(declared.Compose(null!));
        Assert.True(parsed.AnyRank);
        Assert.True(parsed.Nullable);
        Assert.Equal(TruIdentifier.UInt8, parsed.ElementType);
    }

    [Fact]
    public void Descriptor_RankZeroIsAScalar()
    {
        var scalar = new TruTensor(TruIdentifier.Float64, false, Array.Empty<uint>());

        Assert.Equal("490d00", Hex(scalar.Compose(null!)));
        Assert.True(scalar.IsFixed);
        Assert.Equal(8ul, scalar.ByteLength);
    }

    [Theory]
    [InlineData(TruIdentifier.Bool, 1)]
    [InlineData(TruIdentifier.UInt8, 1)]
    [InlineData(TruIdentifier.Int8, 1)]
    [InlineData(TruIdentifier.UInt16, 2)]
    [InlineData(TruIdentifier.Int16, 2)]
    [InlineData(TruIdentifier.Float16, 2)]
    [InlineData(TruIdentifier.BFloat16, 2)]
    [InlineData(TruIdentifier.UInt32, 4)]
    [InlineData(TruIdentifier.Int32, 4)]
    [InlineData(TruIdentifier.Float32, 4)]
    [InlineData(TruIdentifier.UInt64, 8)]
    [InlineData(TruIdentifier.Int64, 8)]
    [InlineData(TruIdentifier.Float64, 8)]
    public void Descriptor_RoundTripsEveryElementType(TruIdentifier element, int size)
    {
        var declared = new TruTensor(element, false, new uint[] { 3, TruTensor.FreeSize, 5 });
        var parsed = ParseDescriptor(declared.Compose(null!));

        Assert.True(declared.Match(parsed));
        Assert.Equal(element, parsed.ElementType);
        Assert.Equal(new uint[] { 3, TruTensor.FreeSize, 5 }, parsed.Sizes);
        Assert.Equal(size, Tensor.GetElementSize(element));
        Assert.Equal(typeof(Tensor<>).MakeGenericType(Tensor.GetElementClrType(element)), parsed.RuntimeType);
    }

    [Theory]
    [InlineData("498a00", "nullable")]            // nullable element type
    [InlineData("491200", "element type")]        // String is not an element type
    [InlineData("490500", "element type")]        // Char is not an element type
    [InlineData("490a09", "rank")]                // rank above 8
    [InlineData("490a", "truncated")]             // no rank
    [InlineData("490a0204000000", "truncated")]   // one size missing
    [InlineData("18", "Float16")]                 // Float16 outside a tensor
    [InlineData("19", "BFloat16")]                // BFloat16 outside a tensor
    [InlineData("4819", "BFloat16")]              // a list of BFloat16
    public void Descriptor_RejectsMalformedInput(string hex, string reason)
    {
        var bytes = Convert.FromHexString(hex);
        var exception = Assert.Throws<ParserLimitException>(() => Tru.Parse(bytes, 0, Warehouse.Default));
        Assert.Contains(reason, exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Descriptor_ByteLengthSaturatesInsteadOfWrapping()
    {
        var sizes = Enumerable.Repeat(0xFFFFFFFEu, 8).ToArray();
        var hostile = new TruTensor(TruIdentifier.Float64, false, sizes);

        Assert.Equal(ulong.MaxValue, hostile.ByteLength);
    }

    [Fact]
    public void Descriptor_AcceptsIsTheDeclarationRule()
    {
        var declared = new TruTensor(TruIdentifier.Float32, false, new[] { TruTensor.FreeSize, 4u });

        Assert.True(declared.Accepts(new Tensor<float>(7, 4)));
        Assert.True(declared.Accepts(new Tensor<float>(0, 4)));
        Assert.False(declared.Accepts(new Tensor<float>(7, 5)));   // size
        Assert.False(declared.Accepts(new Tensor<float>(4)));      // rank
        Assert.False(declared.Accepts(new Tensor<double>(7, 4)));  // element type

        var anyRank = new TruTensor(TruIdentifier.Float32, false);
        Assert.True(anyRank.Accepts(new Tensor<float>(2, 3, 4)));
        Assert.True(anyRank.Accepts(new Tensor<float>()));
        Assert.False(anyRank.Accepts(new Tensor<int>(2)));
    }

    // ---- value ----------------------------------------------------------------------------

    [Fact]
    public void Tensor_IsOneDescriptorAndOneLittleEndianBlock()
    {
        var tensor = new Tensor<float>(new float[] { 1, 2, 3, 4 }, 2, 2);

        // Typed TDU with a one-byte length (27 = 11 of descriptor + 16 of elements).
        Assert.Equal(
            "881b" + "490a020200000002000000" + "0000803f" + "00000040" + "00004040" + "00008040",
            Hex(Compose(tensor)));
    }

    [Fact]
    public void Tensor_IsRowMajor()
    {
        var tensor = new Tensor<int>(2, 3);
        tensor[0, 0] = 1; tensor[0, 1] = 2; tensor[0, 2] = 3;
        tensor[1, 0] = 4; tensor[1, 1] = 5; tensor[1, 2] = 6;

        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, tensor.ToArray());

        var parsed = RoundTrip(tensor);
        Assert.Equal(new[] { 2, 3 }, parsed.Shape);
        Assert.Equal(6, parsed[1, 2]);
        Assert.Equal(2, parsed[0, 1]);
    }

    [Fact]
    public void Tensor_RoundTripsEveryElementType()
    {
        AssertRoundTrip(new Tensor<bool>(new[] { true, false, true }, 3));
        AssertRoundTrip(new Tensor<byte>(new byte[] { 0, 1, 254, 255 }, 2, 2));
        AssertRoundTrip(new Tensor<sbyte>(new sbyte[] { sbyte.MinValue, -1, 0, sbyte.MaxValue }, 4));
        AssertRoundTrip(new Tensor<ushort>(new ushort[] { 0, 1, ushort.MaxValue }, 3));
        AssertRoundTrip(new Tensor<short>(new short[] { short.MinValue, -1, short.MaxValue }, 3));
        AssertRoundTrip(new Tensor<uint>(new uint[] { 0, 1, uint.MaxValue }, 3));
        AssertRoundTrip(new Tensor<int>(new[] { int.MinValue, -1, int.MaxValue }, 3));
        AssertRoundTrip(new Tensor<ulong>(new ulong[] { 0, 1, ulong.MaxValue }, 3));
        AssertRoundTrip(new Tensor<long>(new[] { long.MinValue, -1, long.MaxValue }, 3));
        AssertRoundTrip(new Tensor<float>(new[] { 1.5f, -2.25f, float.MaxValue, float.Epsilon }, 2, 2));
        AssertRoundTrip(new Tensor<double>(new[] { 0.1, -0.2, double.MaxValue, double.Epsilon }, 4, 1));
        AssertRoundTrip(new Tensor<Float16>(
            new[] { (Float16)1f, (Float16)(-2f), Float16.FromBits(0x0001), Float16.FromBits(0x7BFF) }, 1, 4));
    }

    static void AssertRoundTrip<T>(Tensor<T> tensor) where T : unmanaged
    {
        var bytes = Compose(tensor);
        var parsed = Assert.IsType<Tensor<T>>(Parse(bytes));

        Assert.Equal(tensor.Shape, parsed.Shape);
        Assert.True(tensor.Span.SequenceEqual(parsed.Span));
        Assert.Equal(bytes, Compose(parsed));
    }

    [Fact]
    public void Tensor_KeepsFloatBitPatterns()
    {
        // A quiet NaN with a payload, a signalling NaN, both infinities, negative zero and the
        // smallest subnormal. The scalar float encoding collapses some of these; a tensor must not.
        var bits32 = new uint[] { 0x7FC12345, 0x7F800001, 0x7F800000, 0xFF800000, 0x80000000, 0x00000001 };
        var floats = bits32.Select(BitConverter.UInt32BitsToSingle).ToArray();
        var parsed32 = RoundTrip(new Tensor<float>(floats, floats.Length));
        Assert.Equal(bits32, parsed32.ToArray().Select(BitConverter.SingleToUInt32Bits));

        var bits64 = new ulong[]
        {
            0x7FF8000000ABCDEF, 0x7FF0000000000001, 0x7FF0000000000000,
            0xFFF0000000000000, 0x8000000000000000, 0x0000000000000001,
        };
        var doubles = bits64.Select(BitConverter.UInt64BitsToDouble).ToArray();
        var parsed64 = RoundTrip(new Tensor<double>(doubles, doubles.Length));
        Assert.Equal(bits64, parsed64.ToArray().Select(BitConverter.DoubleToUInt64Bits));

        var bits16 = new ushort[] { 0x7E01, 0x7C01, 0x7C00, 0xFC00, 0x8000, 0x0001 };
        var halves = bits16.Select(Float16.FromBits).ToArray();
        var parsed16 = RoundTrip(new Tensor<Float16>(halves, halves.Length));
        Assert.Equal(bits16, parsed16.ToArray().Select(x => x.Bits));
    }

    [Fact]
    public void Tensor_EmptyAndScalarShapesRoundTrip()
    {
        var empty = RoundTrip(new Tensor<float>(0));
        Assert.Equal(new[] { 0 }, empty.Shape);
        Assert.Equal(0, empty.Length);

        var emptyColumns = RoundTrip(new Tensor<float>(3, 0));
        Assert.Equal(new[] { 3, 0 }, emptyColumns.Shape);
        Assert.Equal(0, emptyColumns.Length);

        // The descriptor is the whole value: no element bytes follow it.
        Assert.Equal("880b" + "490a020300000000000000", Hex(Compose(new Tensor<float>(3, 0))));

        var scalar = new Tensor<double>();
        scalar[Array.Empty<int>()] = 42.5;
        var parsedScalar = RoundTrip(scalar);
        Assert.Equal(0, parsedScalar.Rank);
        Assert.Equal(1, parsedScalar.Length);
        Assert.Equal(42.5, parsedScalar.Span[0]);
    }

    [Fact]
    public void Tensor_WrapsMemoryWithoutCopying()
    {
        var data = new float[] { 1, 2, 3, 4, 5, 6 };
        var tensor = new Tensor<float>(data, 3, 2);

        tensor[2, 1] = 60;
        Assert.Equal(60f, data[5]);

        var slice = new Tensor<float>(data.AsMemory(2, 4), 2, 2);
        Assert.Equal(new float[] { 3, 4, 5, 60 }, RoundTrip(slice).ToArray());
    }

    [Fact]
    public void Tensor_ConstructorValidatesTheShape()
    {
        Assert.Throws<ArgumentException>(() => new Tensor<float>(new float[5], 2, 3));
        Assert.Throws<ArgumentException>(() => new Tensor<float>(-1));
        Assert.Throws<ArgumentException>(() => new Tensor<float>(1, 1, 1, 1, 1, 1, 1, 1, 1));
        Assert.Throws<ArgumentException>(() => new Tensor<float>(65536, 65536));
        Assert.Throws<NotSupportedException>(() => new Tensor<decimal>(2));

        var tensor = new Tensor<float>(2, 2);
        Assert.Throws<IndexOutOfRangeException>(() => tensor[2, 0]);
        Assert.Throws<ArgumentException>(() => tensor[0]);
    }

    [Fact]
    public void Tensor_BoolBytesAboveOneParseAsTrue()
    {
        // header, length 10 = 7 of descriptor + 3 of elements, Tensor<Bool>[3], then 00 02 ff.
        var parsed = Assert.IsType<Tensor<bool>>(Parse(Convert.FromHexString("880a" + "49020103000000" + "0002ff")));

        Assert.Equal(new[] { false, true, true }, parsed.ToArray());
        Assert.Equal("880a" + "49020103000000" + "000101", Hex(Compose(parsed)));
    }

    [Theory]
    [InlineData("880b" + "490a0102000000" + "0000803f", "requires")]                 // 4 bytes for 2 floats
    [InlineData("880f" + "490a0101000000" + "0000803f00000040", "requires")]         // 8 bytes for 1 float
    [InlineData("8807" + "490a01ffffffff", "fixed")]                                 // free size in a value
    [InlineData("8803" + "490aff", "fixed")]                                         // free rank in a value
    public void Tensor_RejectsContentThatDoesNotMatchTheShape(string hex, string reason)
    {
        var exception = Assert.Throws<ParserLimitException>(() => Parse(Convert.FromHexString(hex)));
        Assert.Contains(reason, exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ---- limits ---------------------------------------------------------------------------

    [Fact]
    public void Limits_ATensorCountsAsOneObjectNotAsACollection()
    {
        var warehouse = new Warehouse();
        warehouse.Configuration.Parser.MaximumCollectionItems = 16;

        var tensor = new Tensor<float>(1000);
        tensor.Span.Fill(0.5f);

        var parsed = Assert.IsType<Tensor<float>>(Parse(Compose(tensor, warehouse), warehouse));
        Assert.Equal(1000, parsed.Length);

        // The same elements as a list are a collection, and are refused.
        var list = Compose(tensor.ToArray(), warehouse);
        Assert.Throws<ParserLimitException>(() => Parse(list, warehouse));
    }

    [Fact]
    public void Limits_TheAllocationLimitAppliesToATensor()
    {
        var sender = new Warehouse();
        var receiver = new Warehouse();
        receiver.Configuration.Parser.MaximumAllocationSize = 1024;

        var fits = Compose(new Tensor<byte>(1024), sender);
        var tooLarge = Compose(new Tensor<byte>(1025), sender);

        Assert.IsType<Tensor<byte>>(Parse(fits, receiver));
        Assert.Throws<ParserLimitException>(() => Parse(tooLarge, receiver));
    }

    // ---- Float16 --------------------------------------------------------------------------

    [Theory]
    [InlineData(0f, 0x0000)]
    [InlineData(1f, 0x3C00)]
    [InlineData(-2f, 0xC000)]
    [InlineData(0.5f, 0x3800)]
    [InlineData(65504f, 0x7BFF)]                  // largest finite
    [InlineData(65520f, 0x7C00)]                  // rounds up to infinity
    [InlineData(65519.99f, 0x7BFF)]               // just below the midpoint
    [InlineData(1e10f, 0x7C00)]
    [InlineData(-1e10f, 0xFC00)]
    [InlineData(6.1035156e-5f, 0x0400)]           // smallest normal, 2^-14
    [InlineData(5.9604645e-8f, 0x0001)]           // smallest subnormal, 2^-24
    [InlineData(2.9802322e-8f, 0x0000)]           // 2^-25 is a tie; even is zero
    [InlineData(8.940697e-8f, 0x0002)]            // 1.5 * 2^-24 is a tie; even is 2
    [InlineData(1e-10f, 0x0000)]
    [InlineData(1.0004883f, 0x3C00)]              // 1 + 2^-11 is a tie; even is 1
    [InlineData(1.0014648f, 0x3C02)]              // 1 + 3 * 2^-11 is a tie; even is 1 + 2^-9
    [InlineData(float.PositiveInfinity, 0x7C00)]
    [InlineData(float.NegativeInfinity, 0xFC00)]
    public void Float16_ConvertsWithRoundToNearestEven(float value, int bits)
    {
        Assert.Equal((ushort)bits, ((Float16)value).Bits);
    }

    [Fact]
    public void Float16_NegativeZeroAndNaNSurvive()
    {
        Assert.Equal((ushort)0x8000, ((Float16)(-0f)).Bits);
        Assert.True(((Float16)float.NaN).IsNaN);
        Assert.True(float.IsNaN(Float16.NaN));

        // A NaN whose payload sits only in the low bits must stay a NaN, not become infinity.
        var lowPayload = BitConverter.UInt32BitsToSingle(0x7F800001);
        Assert.True(((Float16)lowPayload).IsNaN);
    }

    [Fact]
    public void Float16_EveryBitPatternSurvivesTheTripThroughSingle()
    {
        for (var bits = 0; bits <= ushort.MaxValue; bits++)
        {
            var half = Float16.FromBits((ushort)bits);
            float single = half;
            Assert.Equal((ushort)bits, ((Float16)single).Bits);
        }
    }

    [Fact]
    public void Float16_MatchesTheRuntimeHalfType()
    {
        var random = new Random(16);

        for (var i = 0; i < 200_000; i++)
        {
            var single = BitConverter.Int32BitsToSingle(random.Next(int.MinValue, int.MaxValue));
            if (float.IsNaN(single))
                continue;

            Assert.Equal(BitConverter.HalfToUInt16Bits((Half)single), ((Float16)single).Bits);
        }

        for (var bits = 0; bits <= ushort.MaxValue; bits++)
        {
            // The runtime quiets a signalling NaN when it widens it; Float16 keeps the bits.
            if (Float16.FromBits((ushort)bits).IsNaN)
                continue;

            var expected = (float)BitConverter.UInt16BitsToHalf((ushort)bits);
            float actual = Float16.FromBits((ushort)bits);
            Assert.Equal(BitConverter.SingleToUInt32Bits(expected), BitConverter.SingleToUInt32Bits(actual));
        }
    }

    // ---- BFloat16 -------------------------------------------------------------------------

    [Theory]
    [InlineData(0f, 0x0000)]
    [InlineData(1f, 0x3F80)]
    [InlineData(-2f, 0xC000)]
    [InlineData(0.5f, 0x3F00)]
    [InlineData(3.3895314e38f, 0x7F7F)]           // largest finite, (2 - 2^-7) * 2^127
    [InlineData(3.4028235e38f, 0x7F80)]           // float.MaxValue is above the midpoint: infinity
    [InlineData(1.1754944e-38f, 0x0080)]          // smallest normal, 2^-126
    [InlineData(9.18355e-41f, 0x0001)]            // smallest subnormal, 2^-133
    [InlineData(1.00390625f, 0x3F80)]             // 1 + 2^-8 is a tie; even is 1
    [InlineData(1.01171875f, 0x3F82)]             // 1 + 3 * 2^-8 is a tie; even is 1 + 2^-6
    [InlineData(1.0039064f, 0x3F81)]              // the single just above the first tie
    [InlineData(float.PositiveInfinity, 0x7F80)]
    [InlineData(float.NegativeInfinity, 0xFF80)]
    public void BFloat16_ConvertsWithRoundToNearestEven(float value, int bits)
    {
        Assert.Equal((ushort)bits, ((BFloat16)value).Bits);
    }

    [Theory]
    [InlineData(1.00390625, 0x3F80)]              // the tie itself
    [InlineData(1.0039062500000002, 0x3F81)]      // above the tie by less than a single can tell
    [InlineData(1.0039062499999998, 0x3F80)]
    [InlineData(3.39617752923046e38, 0x7F80)]     // 2^128 - 2^119, halfway to 2^128: infinity
    [InlineData(3.3961775292304597e38, 0x7F7F)]   // the double below it
    [InlineData(-1e300, 0xFF80)]
    [InlineData(1e-300, 0x0000)]
    [InlineData(-1e-300, 0x8000)]
    public void BFloat16_FromDouble_RoundsOnce(double value, int bits)
    {
        Assert.Equal((ushort)bits, ((BFloat16)value).Bits);
    }

    [Fact]
    public void BFloat16_NegativeZeroAndNaNSurvive()
    {
        Assert.Equal((ushort)0x8000, ((BFloat16)(-0f)).Bits);
        Assert.True(((BFloat16)float.NaN).IsNaN);
        Assert.True(float.IsNaN(BFloat16.NaN));

        // The sign and the top seven bits of the payload are kept.
        Assert.Equal((ushort)0xFFC1, ((BFloat16)BitConverter.UInt32BitsToSingle(0xFFC12345)).Bits);

        // A NaN whose payload sits only in the low bits must stay a NaN, not become infinity. (The
        // runtime may quiet the signalling NaN on the way in, so only NaN-ness is checked.)
        var lowPayload = BitConverter.UInt32BitsToSingle(0x7F800001);
        Assert.True(((BFloat16)lowPayload).IsNaN);
    }

    [Theory]
    [InlineData(0x7FF8000000000000UL, 0x7FC0)]
    [InlineData(0xFFFA000000000000UL, 0xFFD0)]     // sign and the top seven fraction bits
    [InlineData(0x7FF4000000000000UL, 0x7FA0)]     // a signalling NaN is not quieted
    [InlineData(0x7FF0000000000001UL, 0x7F81)]     // top seven bits zero: the lowest is set
    public void BFloat16_FromDouble_KeepsTheNaNPayload(ulong bits, int expected)
    {
        Assert.Equal((ushort)expected, ((BFloat16)BitConverter.Int64BitsToDouble((long)bits)).Bits);
    }

    [Fact]
    public void BFloat16_ListOfTheOtherHalfTypeCastsThroughFloat()
    {
        var toBrain = (Tensor<BFloat16>)RuntimeCaster.Cast(new List<object> { (Float16)1.5f, 2.0 }, typeof(Tensor<BFloat16>))!;
        Assert.Equal(new[] { (BFloat16)1.5f, (BFloat16)2f }, toBrain.Span.ToArray());

        var toHalf = (Tensor<Float16>)RuntimeCaster.Cast(new List<object> { (BFloat16)1.5f }, typeof(Tensor<Float16>))!;
        Assert.Equal((Float16)1.5f, toHalf.Span[0]);
    }

    [Fact]
    public void BFloat16_EveryBitPatternSurvivesTheTripThroughSingle()
    {
        for (var bits = 0; bits <= ushort.MaxValue; bits++)
        {
            var brain = BFloat16.FromBits((ushort)bits);
            float single = brain;
            Assert.Equal((uint)bits << 16, BitConverter.SingleToUInt32Bits(single));
            Assert.Equal((ushort)bits, ((BFloat16)single).Bits);
        }
    }

    [Fact]
    public void BFloat16_IsTheNearestValueTiesToEven()
    {
        var random = new Random(19);

        for (var i = 0; i < 200_000; i++)
        {
            var bits = (uint)random.Next(int.MinValue, int.MaxValue);
            var single = BitConverter.UInt32BitsToSingle(bits);
            if (float.IsNaN(single) || float.IsInfinity(single))
                continue;

            // The two neighbours, as doubles, where the distances are exact.
            var below = (ushort)(bits >> 16);
            var above = (ushort)(below + 1);
            double low = BFloat16.FromBits(below), high = BFloat16.FromBits(above);
            var toLow = Math.Abs(single - low);
            var toHigh = Math.Abs(high - single);
            var expected = toLow < toHigh || (toLow == toHigh && (below & 1) == 0) ? below : above;

            Assert.Equal(expected, ((BFloat16)single).Bits);
        }
    }

    [Fact]
    public void BFloat16_TensorRoundTrip()
    {
        var tensor = new Tensor<BFloat16>(new[]
        {
            (BFloat16)1f, (BFloat16)(-2f), BFloat16.FromBits(0x7FC1), BFloat16.FromBits(0x0001),
        }, 4);

        Assert.Equal(TruIdentifier.BFloat16, tensor.ElementType);
        Assert.Equal("80-3F-00-C0-C1-7F-01-00", BitConverter.ToString(tensor.Compose()[^8..]));

        var back = (Tensor<BFloat16>)Tensor.Parse(tensor.Compose());
        Assert.Equal(tensor.Span.ToArray(), back.Span.ToArray());
    }

    // ---- packed float lists ---------------------------------------------------------------

    [Fact]
    public void FloatList_IsOneBlockOfElements()
    {
        // Whole numbers used to shrink to one-byte integers, element by element.
        Assert.Equal("880a" + "480a" + "0000803f" + "00000040", Hex(Compose(new float[] { 1, 2 })));
        Assert.Equal("8812" + "480d" + "000000000000f03f" + "9a9999999999b93f", Hex(Compose(new[] { 1.0, 0.1 })));
        Assert.Equal("8802" + "480a", Hex(Compose(Array.Empty<float>())));
    }

    [Fact]
    public void FloatList_RoundTripsArraysAndLists()
    {
        var floats = new[] { 1f, 2f, -0f, 0.1f, float.NaN, float.PositiveInfinity, float.MinValue };
        var parsedFloats = Assert.IsType<float[]>(Parse(Compose(floats)));
        Assert.Equal(
            floats.Select(BitConverter.SingleToUInt32Bits),
            parsedFloats.Select(BitConverter.SingleToUInt32Bits));

        var doubles = new[] { 1d, 2d, -0d, 0.1, double.NaN, double.NegativeInfinity };
        var parsedDoubles = Assert.IsType<double[]>(Parse(Compose(doubles)));
        Assert.Equal(
            doubles.Select(BitConverter.DoubleToUInt64Bits),
            parsedDoubles.Select(BitConverter.DoubleToUInt64Bits));

        // A List<float> has the same descriptor, so the same bytes.
        Assert.Equal(Compose(new float[] { 3, 4.5f }), Compose(new List<float> { 3, 4.5f }));
        Assert.Equal(Compose(new[] { 3, 4.5 }), Compose(new List<double> { 3, 4.5 }));
    }

    [Fact]
    public void FloatList_NullableElementsKeepThePerElementForm()
    {
        var values = new float?[] { 1.5f, null, 3f };
        var bytes = Compose(values);

        // Three elements cannot be 12 bytes of raw floats: one of them is a Null.
        Assert.NotEqual(2 + 12, bytes.Length - 2);

        var parsed = Assert.IsAssignableFrom<System.Collections.IList>(Parse(bytes));
        Assert.Equal(3, parsed.Count);
        Assert.Equal(1.5f, Convert.ToSingle(parsed[0]));
        Assert.Null(parsed[1]);
        Assert.Equal(3f, Convert.ToSingle(parsed[2]));
    }

    [Theory]
    [InlineData("8805" + "480a" + "0000c0")]                // 3 bytes of Float32
    [InlineData("880c" + "480d" + "000000000000f03f0000")]  // 10 bytes of Float64
    public void FloatList_RejectsABlockThatIsNotWholeElements(string hex)
    {
        var exception = Assert.Throws<ParserLimitException>(() => Parse(Convert.FromHexString(hex)));
        Assert.Contains("multiple", exception.Message);
    }

    [Fact]
    public void FloatList_MapBlocksArePackedToo()
    {
        var map = new Map<string, float> { ["a"] = 1f, ["b"] = 2.5f };
        var bytes = Compose(map);

        Assert.Contains("0000803f" + "00002040", Hex(bytes));

        var parsed = Assert.IsType<Map<string, float>>(Parse(bytes));
        Assert.Equal(1f, parsed["a"]);
        Assert.Equal(2.5f, parsed["b"]);

        var keyed = new Map<double, float> { [1d] = 10f, [0.5] = 20f };
        var parsedKeyed = Assert.IsType<Map<double, float>>(Parse(Compose(keyed)));
        Assert.Equal(10f, parsedKeyed[1d]);
        Assert.Equal(20f, parsedKeyed[0.5]);
    }

    // ---- tensors inside other values ------------------------------------------------------

    const string FloatVector4 = "490a0104000000";

    static int Count(byte[] bytes, string hexPattern)
    {
        var hex = Hex(bytes);
        var count = 0;
        for (var i = hex.IndexOf(hexPattern, StringComparison.Ordinal);
             i >= 0;
             i = hex.IndexOf(hexPattern, i + hexPattern.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    [Fact]
    public void Nested_AListOfTensorsKeepsEveryShape()
    {
        var tensors = new[]
        {
            new Tensor<float>(new float[] { 1, 2, 3, 4 }, 4),
            new Tensor<float>(new float[] { 5, 6, 7, 8 }, 4),
            new Tensor<float>(new float[] { 9, 10, 11, 12, 13, 14 }, 2, 3),
        };

        var bytes = Compose(tensors);
        var parsed = Assert.IsType<Tensor<float>[]>(Parse(bytes));

        Assert.Equal(3, parsed.Length);
        Assert.Equal(new[] { 4 }, parsed[0].Shape);
        Assert.Equal(new[] { 4 }, parsed[1].Shape);
        Assert.Equal(new[] { 2, 3 }, parsed[2].Shape);
        Assert.Equal(new float[] { 5, 6, 7, 8 }, parsed[1].ToArray());
        Assert.Equal(new float[] { 9, 10, 11, 12, 13, 14 }, parsed[2].ToArray());

        // The list declares Tensor<Float32> with a free rank, which does not say what the shape
        // is. The first element carries its descriptor and the second, equal to it, continues it.
        Assert.Equal(1, Count(bytes, FloatVector4));
        Assert.Equal(1, Count(bytes, "490a020200000003000000"));
        Assert.Equal(bytes, Compose(parsed));
    }

    [Fact]
    public void Nested_ARecordElidesOnlyAFullyDeclaredShape()
    {
        var record = new TensorRecord
        {
            Label = "x",
            Fixed = new Tensor<float>(new float[] { 1, 2, 3, 4 }, 4),
            Free = new Tensor<float>(new float[] { 5, 6, 7, 8 }, 4),
        };

        var bytes = Compose(record);

        // Both fields hold a Tensor<Float32>[4]. Fixed is declared with that exact shape, so its
        // descriptor is left out; Free is declared with a free rank, so its descriptor travels.
        Assert.Equal(1, Count(bytes, FloatVector4));

        var parsed = Assert.IsType<TensorRecord>(Parse(bytes));
        Assert.Equal("x", parsed.Label);
        Assert.Equal(new float[] { 1, 2, 3, 4 }, parsed.Fixed!.ToArray());
        Assert.Equal(new[] { 4 }, parsed.Fixed.Shape);
        Assert.Equal(new float[] { 5, 6, 7, 8 }, parsed.Free!.ToArray());
        Assert.Equal(bytes, Compose(parsed));
    }

    [Fact]
    public void Nested_ARecordFieldThatBreaksItsDeclarationStillCarriesItsShape()
    {
        // The codec does not enforce a record field's declaration; it must then not pretend the
        // value has the declared shape.
        var record = new TensorRecord
        {
            Fixed = new Tensor<float>(new float[] { 1, 2, 3, 4, 5, 6 }, 2, 3),
        };

        var parsed = Assert.IsType<TensorRecord>(Parse(Compose(record)));

        Assert.Equal(new[] { 2, 3 }, parsed.Fixed!.Shape);
        Assert.Equal(new float[] { 1, 2, 3, 4, 5, 6 }, parsed.Fixed.ToArray());
        Assert.Null(parsed.Free);
        Assert.Null(parsed.Label);
    }

    [Fact]
    public void Nested_TuplesAndMapsCarryTheShape()
    {
        var tuple = (new Tensor<short>(new short[] { 1, 2, 3, 4, 5, 6 }, 3, 2), 7);
        var tupleBytes = Compose(tuple);
        var parsedTuple = Assert.IsType<ValueTuple<Tensor<short>, int>>(Parse(tupleBytes));
        Assert.Equal(new[] { 3, 2 }, parsedTuple.Item1.Shape);
        Assert.Equal(new short[] { 1, 2, 3, 4, 5, 6 }, parsedTuple.Item1.ToArray());
        Assert.Equal(7, parsedTuple.Item2);
        Assert.Equal(tupleBytes, Compose(parsedTuple));

        var map = new Map<string, Tensor<double>>
        {
            ["a"] = new Tensor<double>(new[] { 1.5, 2.5 }, 2),
            ["b"] = new Tensor<double>(new[] { 3.5, 4.5, 5.5, 6.5 }, 2, 2),
        };
        var parsedMap = Assert.IsType<Map<string, Tensor<double>>>(Parse(Compose(map)));
        Assert.Equal(new[] { 2 }, parsedMap["a"].Shape);
        Assert.Equal(new[] { 2, 2 }, parsedMap["b"].Shape);
        Assert.Equal(new[] { 3.5, 4.5, 5.5, 6.5 }, parsedMap["b"].ToArray());
    }

    [Fact]
    public void Nested_ADynamicListCarriesATensor()
    {
        var values = new object[] { "label", new Tensor<byte>(new byte[] { 1, 2, 3 }, 3), 5 };
        var parsed = Assert.IsAssignableFrom<System.Collections.IList>(Parse(Compose(values)));

        Assert.Equal("label", parsed[0]);
        var tensor = Assert.IsType<Tensor<byte>>(parsed[1]);
        Assert.Equal(new byte[] { 1, 2, 3 }, tensor.ToArray());
        Assert.Equal(5, Convert.ToInt32(parsed[2]));
    }

    // ---- declarations ---------------------------------------------------------------------

    [Fact]
    public void Declaration_TensorShapeReachesTheTypeDef()
    {
        var warehouse = new Warehouse();
        var definition = new LocalTypeDef(typeof(TensorDeclarations), warehouse);

        var embeddings = Assert.IsType<TruTensor>(
            definition.GetPropertyDefByName(nameof(TensorDeclarations.Embeddings)).ValueType);
        Assert.Equal(TruIdentifier.Float32, embeddings.ElementType);
        Assert.Equal(new[] { TruTensor.FreeSize, 768u }, embeddings.Sizes);

        var image = Assert.IsType<TruTensor>(
            definition.GetPropertyDefByName(nameof(TensorDeclarations.Image)).ValueType);
        Assert.True(image.AnyRank);
        Assert.Equal(TruIdentifier.UInt8, image.ElementType);

        var pair = definition.GetFunctionDefByName(nameof(TensorDeclarations.Pair));
        var returned = Assert.IsType<TruTensor>(pair.ReturnType);
        Assert.Equal(TruIdentifier.Float64, returned.ElementType);
        Assert.Equal(new[] { 2u }, returned.Sizes);

        var argument = Assert.IsType<TruTensor>(Assert.Single(pair.Arguments).Type);
        Assert.Equal(TruIdentifier.Int16, argument.ElementType);
        Assert.Equal(new[] { 3u, TruTensor.FreeSize }, argument.Sizes);

        var sample = Assert.IsType<TruTensor>(
            definition.GetEventDefByName(nameof(TensorDeclarations.Sample)).ArgumentType);
        Assert.Equal(TruIdentifier.Float16, sample.ElementType);
        Assert.Equal(new[] { 16u }, sample.Sizes);
    }

    [Fact]
    public void Declaration_SurvivesTheSerializedTypeDef()
    {
        var warehouse = new Warehouse();
        var definition = new LocalTypeDef(typeof(TensorDeclarations), warehouse);
        var bytes = Codec.Compose(TypeDefInfo.FromTypeDef(definition), warehouse, null);
        var (_, info) = Codec.ParseIndexedType<TypeDefInfo>(bytes, 0, warehouse);

        var property = Assert.Single(info.Properties!, x => x.Name == nameof(TensorDeclarations.Embeddings));
        var declared = Assert.IsType<TruTensor>(property.ValueType);

        Assert.Equal(TruIdentifier.Float32, declared.ElementType);
        Assert.Equal(new[] { TruTensor.FreeSize, 768u }, declared.Sizes);
    }

    [Fact]
    public void Declaration_TensorShapeOnAnotherTypeIsRefused()
    {
        var exception = Assert.ThrowsAny<Exception>(
            () => new LocalTypeDef(typeof(MisplacedTensorShape), new Warehouse()));

        Assert.Contains(nameof(MisplacedTensorShape.Count), exception.ToString());
    }

    [Fact]
    public void Mismatch_NamesTheDeclaredAndTheActualShape()
    {
        var declared = new TruTensor(TruIdentifier.Float32, true, new[] { TruTensor.FreeSize, 768u });

        Assert.Null(TruTensor.DescribeMismatch(declared, new Tensor<float>(3, 768)));
        Assert.Null(TruTensor.DescribeMismatch(declared, null));
        Assert.Null(TruTensor.DescribeMismatch(declared, "not a tensor"));
        Assert.Null(TruTensor.DescribeMismatch(null, new Tensor<float>(3)));

        Assert.Equal(
            "is declared Tensor<Float32>[*,768] and cannot hold Tensor<Float32>[3,512].",
            TruTensor.DescribeMismatch(declared, new Tensor<float>(3, 512)));
        Assert.Equal(
            "is declared Tensor<Float32>[*,768] and cannot hold Tensor<Float64>[3,768].",
            TruTensor.DescribeMismatch(declared, new Tensor<double>(3, 768)));
    }

    [Theory]
    [InlineData(null, 1L)]
    [InlineData((byte)2, 2L)]
    [InlineData((sbyte)2, 2L)]
    [InlineData(3, 3L)]
    [InlineData(4L, 4L)]
    [InlineData((ulong)5, 5L)]
    [InlineData("2", -1L)]
    [InlineData(2.0, -1L)]
    public void ProtocolVersion_AMissingHeaderIsVersionOne(object? header, long expected)
    {
        Assert.Equal(expected, EpConnection.ReadProtocolVersion(header!));
        Assert.Equal(2, EpConnection.ProtocolVersion);
    }
}

[Resource]
public partial class MisplacedTensorShape
{
    [Export]
    [TensorShape(4)]
    public int Count { get; set; }
}
