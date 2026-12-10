namespace Esiur.Tests.Unit;

using System.Reflection;
using System.Text.Json;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Resource;

public class QuantizedHolder : IRecord
{
    [Export]
    public QuantizedTensor Sure { get; set; } = new();

    [Export]
    public QuantizedTensor? Maybe { get; set; }
}

// docs/tensor-quantized.md: the FP8 element types, the well-known definitions and the
// QuantizedTensor record, beside the shared vectors of TensorConformanceFixtureTests.
public class QuantizedTensorTests
{
    static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    static double FromBits(ulong bits) => BitConverter.Int64BitsToDouble(unchecked((long)bits));

    static ulong BitsOf(double value) => unchecked((ulong)BitConverter.DoubleToInt64Bits(value));

    // ---- Float8E4M3 and Float8E5M2 ------------------------------------------------------------------

    [Fact]
    public void Float8E4M3_WidensEveryPatternExactly_AndNarrowsItBack()
    {
        for (var b = 0; b < 256; b++)
        {
            var value = Float8E4M3.FromBits((byte)b);
            double wide = value;

            // NaN only at S.1111.111, the quiet NaN of that sign.
            Assert.Equal((b & 0x7F) == 0x7F, double.IsNaN(wide));
            Assert.Equal((b & 0x80) != 0, BitsOf(wide) >> 63 == 1);
            Assert.Equal(value.IsNaN, double.IsNaN(wide));
            Assert.Equal(BitsOf(wide), BitsOf((float)value));

            // Every pattern narrows back to itself, NaN and the zeros included.
            Assert.Equal(b, Float8E4M3.FromDouble(wide, false).Bits);
            Assert.Equal(b, Float8E4M3.FromDouble(wide, true).Bits);
            Assert.Equal(b, ((Float8E4M3)(float)value).Bits);
        }

        Assert.Equal(448.0, (double)Float8E4M3.MaxValue);
        Assert.Equal(-448.0, (double)Float8E4M3.MinValue);
        Assert.Equal(Math.Pow(2, -6), (double)Float8E4M3.SmallestNormal);
        Assert.Equal(Math.Pow(2, -9), (double)Float8E4M3.Epsilon);
        Assert.Equal(0x80, Float8E4M3.NegativeZero.Bits);
    }

    [Fact]
    public void Float8E5M2_IsTheUpperByteOfABinary16()
    {
        for (var b = 0; b < 256; b++)
        {
            var value = Float8E5M2.FromBits((byte)b);
            float wide = value;
            float half = Float16.FromBits((ushort)(b << 8));

            Assert.Equal(BitConverter.SingleToInt32Bits(half), BitConverter.SingleToInt32Bits(wide));
            Assert.Equal(value.IsNaN, float.IsNaN(wide));
            Assert.Equal(value.IsInfinity, float.IsInfinity(wide));

            // A NaN narrows to the quiet NaN of its sign, whatever its payload.
            var back = Float8E5M2.FromDouble(value, false).Bits;
            Assert.Equal(value.IsNaN ? (b & 0x80) | 0x7E : b, back);
        }

        Assert.Equal(57344.0, (double)Float8E5M2.MaxValue);
        Assert.Equal(double.PositiveInfinity, (double)Float8E5M2.PositiveInfinity);
        Assert.Equal(double.NegativeInfinity, (double)Float8E5M2.NegativeInfinity);
        Assert.Equal(Math.Pow(2, -14), (double)Float8E5M2.SmallestNormal);
        Assert.Equal(Math.Pow(2, -16), (double)Float8E5M2.Epsilon);
    }

    [Fact]
    public void Narrowing_FollowsTheTableOfTheDesign()
    {
        // .NET's double.NaN has the sign bit set, so a cast of it gives the negative NaN.
        Assert.Equal(0xFF, ((Float8E4M3)double.NaN).Bits);
        Assert.Equal(0xFE, ((Float8E5M2)double.NaN).Bits);
        Assert.Equal(0x7F, ((Float8E4M3)FromBits(0x7FF8000000000000)).Bits);
        Assert.Equal(0x7E, ((Float8E5M2)FromBits(0x7FF4000000000000)).Bits);

        // Values of "Element types".
        Assert.Equal(0x38, ((Float8E4M3)1.0).Bits);
        Assert.Equal(0x30, ((Float8E4M3)0.5).Bits);
        Assert.Equal(0xC0, ((Float8E4M3)(-2.0)).Bits);
        Assert.Equal(0x3C, ((Float8E5M2)1.0).Bits);
        Assert.Equal(0x38, ((Float8E5M2)0.5f).Bits);
        Assert.Equal(0xC0, ((Float8E5M2)(-2f)).Bits);

        // Overflow: non-saturating by default.
        Assert.Equal(0x7E, ((Float8E4M3)464.0).Bits);
        Assert.Equal(0x7F, ((Float8E4M3)464.0001).Bits);
        Assert.Equal(0xFF, ((Float8E4M3)double.NegativeInfinity).Bits);
        Assert.Equal(0xFE, Float8E4M3.FromDouble(double.NegativeInfinity, true).Bits);
        Assert.Equal(0x7E, Float8E4M3.FromSingle(1000f, true).Bits);
        Assert.Equal(0x7C, ((Float8E5M2)61440.0).Bits);
        Assert.Equal(0x7B, ((Float8E5M2)61439.0).Bits);
        Assert.Equal(0x7B, Float8E5M2.FromDouble(double.PositiveInfinity, true).Bits);
        Assert.Equal(0xE4, ((Float8E5M2)(-1000.0)).Bits);

        // Rounded once from the double, never through float or binary16.
        Assert.Equal(0x39, ((Float8E4M3)(1.0625 + Math.Pow(2, -30))).Bits);
        Assert.Equal(0x38, ((Float8E4M3)(float)(1.0625 + Math.Pow(2, -30))).Bits);
        Assert.Equal(0x3D, ((Float8E5M2)(1.125 + Math.Pow(2, -20))).Bits);

        // Subnormals and zeros of the sign.
        Assert.Equal(0x00, ((Float8E4M3)Math.Pow(2, -10)).Bits);
        Assert.Equal(0x80, ((Float8E4M3)(-Math.Pow(2, -10))).Bits);
        Assert.Equal(0x01, ((Float8E4M3)(1.5 * Math.Pow(2, -10))).Bits);
        Assert.Equal(0x80, ((Float8E5M2)(-0.0)).Bits);
    }

    [Fact]
    public void TheFp8Types_AreTensorElementsOnly()
    {
        foreach (var element in new[] { TruIdentifier.Float8E4M3, TruIdentifier.Float8E5M2 })
        {
            Assert.Equal(1, Tensor.GetElementSize(element));
            Assert.True(TruIdentifier.IsTensorOnly(element));

            foreach (var hex in new[] { $"{(int)element:x2}", $"48{(int)element:x2}", $"51 03{(int)element:x2}".Replace(" ", "") })
            {
                var exception = Assert.Throws<ParserLimitException>(
                    () => Tru.Parse(Convert.FromHexString(hex), 0, Warehouse.Default));
                Assert.Equal($"{element} is valid only as the element type of a tensor.", exception.Message);
            }
        }

        Assert.True(TruIdentifier.IsTensorOnly(TruIdentifier.Float16));
        Assert.True(TruIdentifier.IsTensorOnly(TruIdentifier.BFloat16));
        Assert.False(TruIdentifier.IsTensorOnly(TruIdentifier.Float32));
        Assert.False(TruIdentifier.IsTensorOnly(TruIdentifier.UInt8));
    }

    [Fact]
    public void Fp8Tensors_HaveTheBytesOfTheDesign()
    {
        var e4m3 = new Tensor<Float8E4M3>(new[]
        {
            (Float8E4M3)1.0, (Float8E4M3)(-2.0), (Float8E4M3)448.0, Float8E4M3.NaN,
        }, 4);
        Assert.Equal("880b491a010400000038c07e7f", Hex(Codec.Compose(e4m3, Warehouse.Default, null!)));

        var e5m2 = new Tensor<Float8E5M2>(new[]
        {
            (Float8E5M2)1.0, (Float8E5M2)(-2.0), (Float8E5M2)57344.0, Float8E5M2.PositiveInfinity, Float8E5M2.NaN,
        }, 5);
        Assert.Equal("880c491b01050000003cc07b7c7e", Hex(Codec.Compose(e5m2, Warehouse.Default, null!)));

        var read = Assert.IsType<Tensor<Float8E5M2>>(Codec.ParseSync(Codec.Compose(e5m2, Warehouse.Default, null!), 0, Warehouse.Default).Item2);
        Assert.Equal(e5m2.ToArray(), read.ToArray());

        Assert.Equal("491a02ffffffff00100000",
            Hex(TruTensor.Declare(TruIdentifier.Float8E4M3, false, new[] { -1, 4096 }).Compose(null!)));
        Assert.Equal("Tensor<Float8E4M3>[*,768]",
            TruTensor.Declare(TruIdentifier.Float8E4M3, false, new[] { -1, 768 }).ToString());
        Assert.Equal("491bff", Hex(Tru.FromType(typeof(Tensor<Float8E5M2>), Warehouse.Default).Compose(null!)));
    }

    [Fact]
    public void Fp8Json_UsesTheDtypesOfPyTorch_AndNarrowsNestedNumbersByTheDefaultRule()
    {
        var tensor = Tensor<Float8E4M3>.FromBytes(new[] { 2, 2 }, new byte[] { 0x38, 0xC0, 0x30, 0x7E });
        Assert.Equal("{\"dtype\":\"float8_e4m3fn\",\"shape\":[2,2],\"data\":\"OMAwfg==\"}", JsonSerializer.Serialize(tensor));

        var nested = JsonSerializer.Deserialize<Tensor<Float8E4M3>>("[1000, -1000, 448, -0]")!;
        Assert.Equal(new byte[] { 0x7F, 0xFF, 0x7E, 0x80 }, nested.ToArray().Select(x => x.Bits));

        // 1.125 lies halfway between 1 and 1.25: ties go to the even pattern.
        var wide = JsonSerializer.Deserialize<Tensor<Float8E5M2>>("[-1e6, 61439, 1.125, 1.375]")!;
        Assert.Equal(new byte[] { 0xFC, 0x7B, 0x3C, 0x3E }, wide.ToArray().Select(x => x.Bits));

        Assert.Equal(TruIdentifier.Float8E5M2, TensorJsonConverter.GetElement("float8_e5m2"));
        Assert.Null(TensorJsonConverter.GetElement("float8_e4m3"));
        Assert.Null(TensorJsonConverter.GetElement("float8_e4m3fnuz"));
    }

    // ---- the well-known definitions ----------------------------------------------------------------

    [Fact]
    public void TheRecordDeclaration_IsLocalType64_NullableOrNot()
    {
        var holder = new Warehouse().GetLocalTypeDefByType(typeof(QuantizedHolder));

        // How a member's nullability is read is the reflection's business; the reference is
        // LocalType64 either way, its flag in the high bit.
        var sure = holder.GetPropertyDefByName("Sure").ValueType;
        Assert.Equal((sure.Nullable ? "c6" : "46") + "01ffffffffffffff", Hex(sure.Compose(null!)));
        Assert.Equal("c601ffffffffffffff", Hex(holder.GetPropertyDefByName("Maybe").ValueType.Compose(null!)));
        Assert.Equal("4601ffffffffffffff", Hex(new TruTypeDef(false, WellKnownTypeDefs.QuantizedTensor).Compose(null!)));
        Assert.Same(WellKnownTypeDefs.QuantizedTensor,
            Assert.IsType<TruTypeDef>(holder.GetPropertyDefByName("Sure").ValueType).TypeDef);

        // The built-in definition is never in a warehouse's own table, and no counter moved for it.
        var warehouse = new Warehouse();
        var first = warehouse.GetLocalTypeDefByType(typeof(QuantizedHolder));
        Assert.Equal(1UL, first.Id);
        Assert.Same(WellKnownTypeDefs.QuantizedTensor, warehouse.GetLocalTypeDefByType(typeof(QuantizedTensor)));
        Assert.Null(warehouse.GetLocalTypeDefByName(WellKnownTypeDefs.QuantizedTensorName));

        // The definition the record composes with, an id in the range with no built-in.
        Assert.Null(warehouse.GetLocalTypeDefById(0xFFFFFFFFFFFFFF02));
        Assert.Null(WellKnownTypeDefs.GetById(0xFFFFFFFFFFFFFF00));
        Assert.True(WellKnownTypeDefs.IsWellKnown(0xFFFFFFFFFFFFFF00));
        Assert.False(WellKnownTypeDefs.IsWellKnown(0xFFFFFFFFFFFFFEFF));
    }

    sealed class NamedTypeDef : TypeDef
    {
        public NamedTypeDef(ulong id, string name)
        {
            _typeId = id;
            _typeName = name;
            _typeDefKind = TypeDefKind.Record;
        }
    }

    [Fact]
    public void Registration_RefusesTheReservedRangeAndTheReservedName()
    {
        var warehouse = new Warehouse();

        var id = Assert.Throws<InvalidOperationException>(
            () => warehouse.RegisterDynamicTypeDef(new NamedTypeDef(0xFFFFFFFFFFFFFF01, "MyApp.Other")));
        Assert.Equal("TypeDef id 18446744073709551361 is reserved for well-known definitions.", id.Message);

        var name = Assert.Throws<InvalidOperationException>(
            () => warehouse.RegisterDynamicTypeDef(new NamedTypeDef(77, "Esiur.QuantizedTensor")));
        Assert.Equal("TypeDef name Esiur.QuantizedTensor is reserved for a well-known definition.", name.Message);

        warehouse.RegisterDynamicTypeDef(new NamedTypeDef(78, "MyApp.QuantizedTensor"));

        // A local class whose name is the well-known one.
        Assert.Equal("Esiur.QuantizedTensor", LocalTypeDef.GetTypeName(typeof(ReservedNameProbe.QuantizedTensor)));
        var impostor = typeof(ReservedNameProbe.QuantizedTensor);

        var local = Assert.Throws<InvalidOperationException>(() => warehouse.GetLocalTypeDefByType(impostor));
        Assert.Equal("TypeDef name Esiur.QuantizedTensor is reserved for a well-known definition.", local.Message);
    }

    // ---- the record ---------------------------------------------------------------------------------

    static QuantizedTensor PerChannel() => new()
    {
        Blocks = QuantizedTensor.PerAxis(2, 0),
        Scale = new Tensor<float>(new[] { 0.5f, 0.25f }, 2),
        Values = new Tensor<sbyte>(new sbyte[] { 1, -2, 3, -4, 5, -6 }, 2, 3),
    };

    [Fact]
    public void TheRecord_SerializesItsSixFieldsToJson()
    {
        Assert.Equal(
            "{\"Blocks\":[1,0],\"Packing\":0,\"Scale\":{\"dtype\":\"float32\",\"shape\":[2],\"data\":\"AAAAPwAAgD4=\"}," +
            "\"Values\":{\"dtype\":\"int8\",\"shape\":[2,3],\"data\":\"Af4D/AX6\"},\"Width\":0,\"ZeroPoint\":null}",
            JsonSerializer.Serialize(PerChannel()));

        Assert.Equal(new[] { "Blocks", "Packing", "Scale", "Values", "Width", "ZeroPoint" },
            typeof(QuantizedTensor).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name));

        Assert.StartsWith("{\"Blocks\":null,", JsonSerializer.Serialize(new QuantizedTensor()));
    }

    [Fact]
    public void TheRecord_ComposesTheBytesOfTheDesign()
    {
        Assert.Equal(
            "88364601ffffffffffffffc90201000800880f490a01020000000000003f0000803e" +
            "8811490402020000000300000001fe03fc05fa080000",
            Hex(Codec.Compose(PerChannel(), Warehouse.Default, null!)));

        // `[1, 300]`: TypeOfTarget, then the content of a TypedList<UInt32>.
        var blocked = new QuantizedTensor { Blocks = QuantizedTensor.Blocked(2, 1, 300) };
        Assert.Equal("c90401812c01", Hex(Codec.Compose(blocked, Warehouse.Default, null!)).Substring(22, 12));
    }

    [Fact]
    public void TheHelpers_GiveTheBlocksOfTheTwoCommonForms()
    {
        Assert.Equal(new uint[] { 1, 0 }, QuantizedTensor.PerAxis(2, 0));
        Assert.Equal(new uint[] { 0, 0, 1 }, QuantizedTensor.PerAxis(3, 2));
        Assert.Equal(new uint[] { 1, 4 }, QuantizedTensor.Blocked(2, 1, 4));
        Assert.Equal(new uint[] { 4294967295, 1, 1 }, QuantizedTensor.Blocked(3, 0, uint.MaxValue));

        Assert.Equal("Axis 3 is outside rank 2.",
            Assert.Throws<ArgumentOutOfRangeException>(() => QuantizedTensor.PerAxis(2, 3)).Message);
        Assert.Equal("Axis -1 is outside rank 2.",
            Assert.Throws<ArgumentOutOfRangeException>(() => QuantizedTensor.Blocked(2, -1, 4)).Message);
        Assert.Equal("Axis 0 is outside rank 0.",
            Assert.Throws<ArgumentOutOfRangeException>(() => QuantizedTensor.PerAxis(0, 0)).Message);
        Assert.Equal("Block size 0 is not from 1 to 4294967295.",
            Assert.Throws<ArgumentOutOfRangeException>(() => QuantizedTensor.Blocked(2, 1, 0)).Message);
    }

    // "The shape of `Scale`": the logical shape without the dimensions whose block is 0, and
    // ceil(D[d] / Blocks[d]) in each of the others.
    public static IEnumerable<object?[]> ScaleShapes() => new[]
    {
        new object?[] { new[] { 4, 6 }, null, new int[0] },
        new object?[] { new[] { 4, 6 }, new uint[] { 1, 0 }, new[] { 4 } },
        new object?[] { new[] { 4, 6 }, new uint[] { 0, 1 }, new[] { 6 } },
        new object?[] { new[] { 4, 6 }, new uint[] { 1, 4 }, new[] { 4, 2 } },
        new object?[] { new[] { 4, 6 }, new uint[] { 2, 3 }, new[] { 2, 2 } },
        new object?[] { new[] { 5, 7 }, new uint[] { 2, 3 }, new[] { 3, 3 } },
        new object?[] { new[] { 4, 6 }, new uint[] { 1, 8 }, new[] { 4, 1 } },
        new object?[] { new[] { 4, 6 }, new uint[] { 0, 0 }, new int[0] },
        new object?[] { new[] { 4, 6 }, new uint[] { 4294967295, 0 }, new[] { 1 } },
        new object?[] { new[] { 2, 3, 4 }, new uint[] { 0, 1, 2 }, new[] { 3, 2 } },
        new object?[] { new int[0], new uint[0], new int[0] },
    };

    [Theory]
    [MemberData(nameof(ScaleShapes))]
    public void TheScaleShape_IsOneRule(int[] shape, uint[]? blocks, int[] scaleShape)
    {
        QuantizedTensor Record(int[] scale) => new()
        {
            Blocks = blocks,
            Scale = Tensor.FromBytes(TruIdentifier.Float32, scale, new byte[4 * scale.Aggregate(1, (a, b) => a * b)]),
            Values = Tensor.FromBytes(TruIdentifier.Int8, shape, new byte[shape.Aggregate(1, (a, b) => a * b)]),
        };

        var record = Record(scaleShape);
        Assert.Null(QuantizedTensor.DescribeInvalid(record));
        Assert.Equal(shape, record.Dequantize().Shape.ToArray());

        // Any other shape is refused by rule 4, which names the one the rule gives.
        var other = Record(scaleShape.Append(2).ToArray());
        var text = blocks == null ? "null" : "[" + string.Join(",", blocks) + "]";
        Assert.Equal(
            $"QuantizedTensor `Scale` is Tensor<Float32>[{string.Join(",", scaleShape.Append(2))}]; blocks {text} of " +
            $"[{string.Join(",", shape)}] need [{string.Join(",", scaleShape)}].",
            QuantizedTensor.DescribeInvalid(other));
    }

    [Fact]
    public void Blocks_HasOneItemPerDimension()
    {
        QuantizedTensor Record(uint[] blocks) => new()
        {
            Blocks = blocks,
            Scale = new Tensor<float>(new[] { 1f }),
            Values = new Tensor<sbyte>(2, 3),
        };

        Assert.Equal("QuantizedTensor `Blocks` has 3 items and the values have rank 2.",
            QuantizedTensor.DescribeInvalid(Record(new uint[] { 1, 0, 0 })));
        Assert.Equal("QuantizedTensor `Blocks` has 1 items and the values have rank 2.",
            QuantizedTensor.DescribeInvalid(Record(new uint[] { 1 })));
        Assert.Equal("QuantizedTensor `Blocks` has 0 items and the values have rank 2.",
            QuantizedTensor.DescribeInvalid(Record(Array.Empty<uint>())));

        // The `Scale` checks come before the count.
        var record = Record(new uint[] { 1 });
        record.Scale = new Tensor<sbyte>(2);
        Assert.Equal("QuantizedTensor `Scale` must be a tensor of Float16, BFloat16, Float32 or Float64, not Tensor<Int8>[2].",
            QuantizedTensor.DescribeInvalid(record));
    }

    [Fact]
    public void AListOfZeros_MeansNull_AndIsNotRewritten()
    {
        var record = new QuantizedTensor
        {
            Blocks = new uint[] { 0, 0 },
            Scale = new Tensor<float>(new[] { 0.5f }),
            Values = new Tensor<sbyte>(new sbyte[] { 1, -2, 3, -4, 5, -6 }, 2, 3),
        };

        record.Validate();
        Assert.Equal(new[] { 0.5f, -1f, 1.5f, -2f, 2.5f, -3f }, record.Dequantize().ToArray());

        var hex = Hex(Codec.Compose(record, Warehouse.Default, null!));
        Assert.Equal("882e4601ffffffffffffffc902000008008807490a000000003f8811490402020000000300000001fe03fc05fa080000", hex);

        var read = ReadRecord(hex);
        Assert.Equal(new uint[] { 0, 0 }, read.Blocks);
        Assert.Equal(hex, Hex(Codec.Compose(read, Warehouse.Default, null!)));
    }

    [Fact]
    public void Dequantize_FindsTheScaleOfABlockInEveryDimension()
    {
        // Values [4, 6] with blocks [2, 3]: the scale at [floor(i / 2), floor(j / 3)].
        var values = new sbyte[24];
        Array.Fill(values, (sbyte)1);
        var record = new QuantizedTensor
        {
            Blocks = new uint[] { 2, 3 },
            Scale = new Tensor<float>(new[] { 1f, 2f, 3f, 4f }, 2, 2),
            Values = new Tensor<sbyte>(values, 4, 6),
            ZeroPoint = new Tensor<sbyte>(new sbyte[] { 0, 1, 0, -1 }, 2, 2),
        };

        Assert.Equal(new[]
        {
            1f, 1f, 1f, 0f, 0f, 0f,
            1f, 1f, 1f, 0f, 0f, 0f,
            3f, 3f, 3f, 8f, 8f, 8f,
            3f, 3f, 3f, 8f, 8f, 8f,
        }, record.Dequantize().ToArray());

        // A block larger than its dimension, the largest a UInt32 holds included, gives one scale along it.
        var wide = new QuantizedTensor
        {
            Blocks = new uint[] { 1, uint.MaxValue },
            Scale = new Tensor<float>(new[] { 2f, 3f }, 2, 1),
            Values = new Tensor<sbyte>(new sbyte[] { 1, 2, 3, 4 }, 2, 2),
        };
        Assert.Equal(new[] { 2f, 4f, 9f, 12f }, wide.Dequantize().ToArray());
    }

    [Fact]
    public void Scale_KeepsItsElement_AndDequantizesToFloat32()
    {
        QuantizedTensor Record(Tensor scale) => new()
        {
            Blocks = QuantizedTensor.PerAxis(1, 0),
            Scale = scale,
            Values = new Tensor<short>(new short[] { 3, -3 }, 2),
        };

        var wide = Record(new Tensor<double>(new[] { 1.0 / 3, 0.5 }, 2));
        Assert.Equal(new[] { 1f, -1.5f }, wide.Dequantize().ToArray());

        Assert.Equal(new[] { 1.5f, -0.75f },
            Record(new Tensor<Float16>(new[] { (Float16)0.5f, (Float16)0.25f }, 2)).Dequantize().ToArray());
        Assert.Equal(new[] { 1.5f, -0.75f },
            Record(new Tensor<BFloat16>(new[] { (BFloat16)0.5f, (BFloat16)0.25f }, 2)).Dequantize().ToArray());

        // The element travels: no conversion on the way.
        var read = ReadRecord(Hex(Codec.Compose(wide, Warehouse.Default, null!)));
        Assert.Equal(new[] { 1.0 / 3, 0.5 }, Assert.IsType<Tensor<double>>(read.Scale).ToArray());
        Assert.Null(read.WireFields);

        // Any other element is refused, never converted.
        Assert.Equal("QuantizedTensor `Scale` must be a tensor of Float16, BFloat16, Float32 or Float64, not Tensor<Int32>[2].",
            QuantizedTensor.DescribeInvalid(Record(new Tensor<int>(new[] { 1, 2 }, 2))));
        Assert.Equal("QuantizedTensor `Scale` must be a tensor of Float16, BFloat16, Float32 or Float64, not Tensor<Float8E4M3>[2].",
            QuantizedTensor.DescribeInvalid(Record(new Tensor<Float8E4M3>(2))));
    }

    [Fact]
    public void Validation_TakesTheElementAndShapeOfAHead()
    {
        LeasedRecord Leased(object? scale, object? values, object? zeroPoint = null)
            => new(WellKnownTypeDefs.QuantizedTensor, new uint[] { 1, 0 }, (byte)0, scale, values, (byte)0, zeroPoint);

        var valid = Leased(new TensorHead(TruIdentifier.Float32, 4096), new LeaseRef(2, new TensorHead(TruIdentifier.Int8, 4096, 4096)));
        QuantizedTensor.Validate(valid);

        // A Float64 scale is one of the four; a scale of another element is refused from its head.
        Assert.Null(
            QuantizedTensor.DescribeInvalid(Leased(new TensorHead(TruIdentifier.Float64, 4096), new TensorHead(TruIdentifier.Int8, 4096, 4096))));
        Assert.Equal("QuantizedTensor `Scale` must be a tensor of Float16, BFloat16, Float32 or Float64, not Tensor<Int8>[4096].",
            QuantizedTensor.DescribeInvalid(Leased(new LeaseRef(4, new TensorHead(TruIdentifier.Int8, 4096)), new TensorHead(TruIdentifier.Int8, 4096, 4096))));

        // A value that is not a tensor has no name that is the same in every library: no tail.
        Assert.Equal("QuantizedTensor `Values` must be a tensor of a quantized element type.",
            QuantizedTensor.DescribeInvalid(Leased(new TensorHead(TruIdentifier.Float32, 4096), "weights")));
        Assert.Equal("QuantizedTensor `Scale` must be a tensor of Float16, BFloat16, Float32 or Float64.",
            QuantizedTensor.DescribeInvalid(Leased(7, new TensorHead(TruIdentifier.Int8, 4096, 4096))));

        // The head of the values decides the shape of the scale.
        Assert.Equal("QuantizedTensor `Scale` is Tensor<Float32>[4095]; blocks [1,0] of [4096,4096] need [4096].",
            QuantizedTensor.DescribeInvalid(Leased(new TensorHead(TruIdentifier.Float32, 4095), new TensorHead(TruIdentifier.Int8, 4096, 4096))));

        // A record of another type is not this check's.
        Assert.Null(QuantizedTensor.DescribeInvalid("text"));
        Assert.Null(QuantizedTensor.DescribeInvalid(new[] { new QuantizedTensor() }));
        Assert.NotNull(QuantizedTensor.DescribeInvalid(new QuantizedTensor()));
    }

    [Fact]
    public async Task FromLeased_ReturnsTheRecordWithNoHandleLeft()
    {
        var scale = new Tensor<float>(new[] { 0.5f, 0.25f }, 2);
        var values = new Tensor<sbyte>(new sbyte[] { 1, -2, 3, -4, 5, -6 }, 2, 3);
        var leased = new LeasedRecord(WellKnownTypeDefs.QuantizedTensor, new uint[] { 1, 0 }, (byte)0, scale, values, (byte)0, null);

        var record = await QuantizedTensor.FromLeased(leased);

        Assert.Equal(new uint[] { 1, 0 }, record.Blocks);
        Assert.Same(scale, record.Scale);
        Assert.Same(values, record.Values);
        Assert.Null(record.ZeroPoint);
        Assert.Null(record.WireFields);
        Assert.Equal(new[] { 0.5f, -1f, 1.5f, -1f, 1.25f, -1.5f }, record.Dequantize().ToArray());

        // A record of another definition is refused.
        var holder = new Warehouse().GetLocalTypeDefByType(typeof(QuantizedHolder));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await QuantizedTensor.FromLeased(new LeasedRecord(holder, new QuantizedTensor(), null)));
    }

    [Fact]
    public void TheJournal_CountsTheTensorBytesOfTheRecord()
    {
        // Scale 2 x 4 bytes and Values 6 x 1 byte: 14 bytes a record, so a bound of 20 keeps one.
        var buffer = new ResourceJournalBuffer(maximumBytesPerResource: 20);
        var resource = new Esiur.Tests.Unit.Integration.TensorJournalNode();
        var generation = Guid.NewGuid();
        var start = new DateTime(2026, 12, 9, 9, 0, 0, DateTimeKind.Utc);

        ResourceJournalEntry Entry(ulong revision, object value) => new(
            new ResourceCursor(generation, revision), start.AddSeconds(revision),
            ResourceJournalEntryKind.PropertyModified, 0, value);

        buffer.AppendJournalEntry(resource, Entry(1, PerChannel()), true);
        buffer.AppendJournalEntry(resource, Entry(2, PerChannel()), true);
        var kept = buffer.QueryJournal(resource, new ResourceJournalQuery()).Entries;
        Assert.Equal(new[] { 2UL }, kept.Select(x => x.Cursor.Revision));

        // The zero point counts too: two records of 14 bytes fit a bound of 30, and two of 16 do not.
        QuantizedTensor WithZeroPoint() => new()
        {
            Blocks = QuantizedTensor.PerAxis(2, 0),
            Scale = new Tensor<float>(new[] { 0.5f, 0.25f }, 2),
            Values = new Tensor<sbyte>(new sbyte[] { 1, -2, 3, -4, 5, -6 }, 2, 3),
            ZeroPoint = new Tensor<sbyte>(new sbyte[] { 1, -1 }, 2),
        };

        var withoutZero = new ResourceJournalBuffer(maximumBytesPerResource: 30);
        withoutZero.AppendJournalEntry(resource, Entry(1, PerChannel()), true);
        withoutZero.AppendJournalEntry(resource, Entry(2, PerChannel()), true);
        Assert.Equal(2, withoutZero.QueryJournal(resource, new ResourceJournalQuery()).Entries.Length);

        var withZero = new ResourceJournalBuffer(maximumBytesPerResource: 30);
        withZero.AppendJournalEntry(resource, Entry(1, WithZeroPoint()), true);
        withZero.AppendJournalEntry(resource, Entry(2, WithZeroPoint()), true);
        Assert.Equal(new[] { 2UL }, withZero.QueryJournal(resource, new ResourceJournalQuery()).Entries.Select(x => x.Cursor.Revision));

        // A record with no tensor in it counts nothing.
        var empty = new ResourceJournalBuffer(maximumBytesPerResource: 1);
        empty.AppendJournalEntry(resource, Entry(1, new QuantizedTensor()), true);
        empty.AppendJournalEntry(resource, Entry(2, new QuantizedTensor()), true);
        Assert.Equal(2, empty.QueryJournal(resource, new ResourceJournalQuery()).Entries.Length);
    }

    [Fact]
    public void Dequantize_RefusesAPackingItDoesNotKnow()
    {
        var record = new QuantizedTensor
        {
            Packing = 9,
            Width = 5,
            Scale = new Tensor<float>(new[] { 1f }),
            Values = new Tensor<byte>(2, 3),
        };

        record.Validate();
        Assert.Equal("Packing 9 is not known here.", Assert.Throws<NotSupportedException>(() => record.Dequantize()).Message);
    }

    [Fact]
    public void Dequantize_EvaluatesInDouble_ThenRoundsOnce()
    {
        // 16777217 - 0 at scale 3: 50331648 in float throughout, 50331652 by the rule.
        var record = new QuantizedTensor
        {
            Scale = new Tensor<float>(new[] { 3f }),
            Values = new Tensor<int>(new[] { 16777217 }, 1),
        };

        Assert.Equal(50331652f, record.Dequantize().ToArray()[0]);
    }


    // ---- the fields as a peer sent them -------------------------------------------------------

    // A record TDU of the six fields, each given as the hex of its own TDU.
    static string RecordHex(params string[] fields)
    {
        var body = "4601ffffffffffffff" + string.Concat(fields);
        return "88" + (body.Length / 2).ToString("x2") + body;
    }

    const string NullField = "00";
    const string Zero8 = "0800";                         // UInt8 0
    const string ScaleZero = "8807490a0000000000";       // Tensor<Float32>[] 0
    const string OneInt8 = "88084904010100000000";       // Tensor<Int8>[1] 0

    // Composed by hand, as a peer that does not check could send them; the messages are those
    // esiur-ts gives the same bytes. All have Scale Tensor<Float32>[] and Values Tensor<Int8>[1]
    // unless the name says otherwise.
    public static IEnumerable<object[]> MalformedFields() => new[]
    {
        // An integer type out of range is named in decimal.
        new object[] { RecordHex(NullField, "102c01", ScaleZero, OneInt8, Zero8, NullField),
            "QuantizedTensor `Packing` must be an integer from 0 to 255, not 300." },
        new object[] { RecordHex(NullField, Zero8, ScaleZero, OneInt8, "09ff", NullField),
            "QuantizedTensor `Width` must be an integer from 0 to 4294967295, not -1." },
        new object[] { RecordHex(NullField, Zero8, ScaleZero, OneInt8, "200000000002000000", NullField),
            "QuantizedTensor `Width` must be an integer from 0 to 4294967295, not 8589934592." },
        // Anything else has the message with no tail: a string, a Float32 whatever its value, Null.
        new object[] { RecordHex(NullField, Zero8, ScaleZero, OneInt8, "490178", NullField),
            "QuantizedTensor `Width` must be an integer from 0 to 4294967295." },
        new object[] { RecordHex(NullField, "1a00000000", ScaleZero, OneInt8, Zero8, NullField),
            "QuantizedTensor `Packing` must be an integer from 0 to 255." },
        new object[] { RecordHex(NullField, "1a00009643", ScaleZero, OneInt8, Zero8, NullField),
            "QuantizedTensor `Packing` must be an integer from 0 to 255." },
        new object[] { RecordHex(NullField, NullField, ScaleZero, OneInt8, Zero8, NullField),
            "QuantizedTensor `Packing` must be an integer from 0 to 255." },
        // Blocks: a TypedList<Float32>, a plain List, a TypedList<Int32> with a negative item.
        new object[] { RecordHex("8806480a0000803f", Zero8, ScaleZero, OneInt8, Zero8, NullField),
            "QuantizedTensor `Blocks` must be null or a list of integers from 0 to 4294967295." },
        new object[] { RecordHex("4a020801", Zero8, ScaleZero, OneInt8, Zero8, NullField),
            "QuantizedTensor `Blocks` must be null or a list of integers from 0 to 4294967295." },
        new object[] { RecordHex("880448090201", Zero8, ScaleZero, OneInt8, Zero8, NullField),
            "QuantizedTensor `Blocks` must be null or a list of integers from 0 to 4294967295." },
        new object[] { RecordHex(NullField, Zero8, ScaleZero, OneInt8, Zero8, "490178"),
            "QuantizedTensor `ZeroPoint` must be null or a tensor of Int8 with shape []." },
        new object[] { RecordHex(NullField, Zero8, ScaleZero, OneInt8, Zero8, "0905"),
            "QuantizedTensor `ZeroPoint` must be null or a tensor of Int8 with shape []." },
        new object[] { RecordHex(NullField, Zero8, ScaleZero, "490178", Zero8, NullField),
            "QuantizedTensor `Values` must be a tensor of a quantized element type." },
        new object[] { RecordHex(NullField, Zero8, "0905", OneInt8, Zero8, NullField),
            "QuantizedTensor `Scale` must be a tensor of Float16, BFloat16, Float32 or Float64." },
        new object[] { RecordHex(NullField, Zero8, ScaleZero, OneInt8, "102c01", NullField),
            "QuantizedTensor `Width` must be 0 without a packing, not 300." },
    };

    static QuantizedTensor ReadRecord(string hex)
        => Assert.IsType<QuantizedTensor>(Codec.ParseSync(Convert.FromHexString(hex), 0, Warehouse.Default).Item2);

    [Theory]
    [MemberData(nameof(MalformedFields))]
    public void AFieldThatDoesNotFitItsProperty_IsJudgedAsItWasSent(string hex, string message)
    {
        var record = ReadRecord(hex);

        // Nothing is defaulted on the way: the rule sees what was sent.
        Assert.Equal(message, QuantizedTensor.DescribeInvalid(record));
        Assert.Equal(message, Assert.Throws<QuantizedTensorException>(() => record.Validate()).Message);
        Assert.Equal(message, Assert.Throws<QuantizedTensorException>(() => record.Dequantize()).Message);
        Assert.Equal(message, QuantizedTensor.RefusalOf(record)!.Message);

        // And a relay passes on the bytes it was given.
        Assert.Equal(hex, Hex(Codec.Compose(record, Warehouse.Default, null!)));

        // The same fields in a leased record give the same message, not a conversion error.
        var fields = record.WireFields ?? new object?[]
        {
            record.Blocks, record.Packing, record.Scale, record.Values, record.Width, record.ZeroPoint,
        };
        Assert.Equal(message, QuantizedTensor.DescribeInvalid(new LeasedRecord(WellKnownTypeDefs.QuantizedTensor, fields)));
    }

    [Fact]
    public void ARelay_WritesAFieldThatPassedInItsDeclaredType_AndARefusedOneAsItArrived()
    {
        // Width as UInt16 0 and Blocks in the complete typed form pass; Packing as Float32 does not.
        var received = RecordHex("8803480801", "1a0000803f", ScaleZero, OneInt8, "100000", NullField);
        var record = ReadRecord(received);

        Assert.NotNull(record.WireFields);
        Assert.Equal("QuantizedTensor `Packing` must be an integer from 0 to 255.", QuantizedTensor.DescribeInvalid(record));
        Assert.Equal(RecordHex("c90101", "1a0000803f", ScaleZero, OneInt8, Zero8, NullField),
            Hex(Codec.Compose(record, Warehouse.Default, null!)));
    }

    [Fact]
    public void SettingAProperty_DropsTheFieldsAsSent()
    {
        var record = ReadRecord(RecordHex(NullField, "102c01", ScaleZero, OneInt8, Zero8, NullField));
        Assert.Equal(0, record.Packing);
        Assert.NotNull(record.WireFields);

        record.Packing = 0;

        Assert.Null(record.WireFields);
        Assert.Null(QuantizedTensor.DescribeInvalid(record));
        Assert.Equal(RecordHex(NullField, Zero8, ScaleZero, OneInt8, Zero8, NullField),
            Hex(Codec.Compose(record, Warehouse.Default, null!)));
    }

    [Fact]
    public void AFieldThatFitsItsProperty_KeepsNothingAside()
    {
        // Packing 0 as Int64 and Width 0 as UInt16 are the 0 of their properties.
        var record = ReadRecord(RecordHex(NullField, "210000000000000000", "8807490a0000000040", "88084904010100000005", "100000", NullField));
        Assert.Equal(0, record.Packing);
        Assert.Equal(0u, record.Width);
        Assert.Null(record.WireFields);
        Assert.Equal(new[] { 10f }, record.Dequantize().ToArray());
    }

    [Fact]
    public async Task AValidRecordThePropertiesCannotHold_IsKeptAsSent()
    {
        // Packing 9, a code this library does not know, with a ZeroPoint that is a string: valid by
        // the reduced rules, which skip rule 5, so it is accepted and kept as sent, and only
        // Dequantize refuses it, naming the code.
        var hex = RecordHex(NullField, "0809", ScaleZero, "8809490301020000000000", "0803", "490178");
        var unknown = ReadRecord(hex);
        Assert.NotNull(unknown.WireFields);
        Assert.Null(QuantizedTensor.DescribeInvalid(unknown));
        Assert.Equal("Packing 9 is not known here.", Assert.Throws<NotSupportedException>(() => unknown.Dequantize()).Message);
        Assert.Equal(hex, Hex(Codec.Compose(unknown, Warehouse.Default, null!)));

        // FromLeased keeps such a field too, rather than failing to convert it.
        var leased = new LeasedRecord(WellKnownTypeDefs.QuantizedTensor, unknown.WireFields!);
        var loaded = await QuantizedTensor.FromLeased(leased);
        Assert.NotNull(loaded.WireFields);
        Assert.Equal("Packing 9 is not known here.", Assert.Throws<NotSupportedException>(() => loaded.Dequantize()).Message);
    }

    // Rule 0 goes by the type a field was sent as, then by value: an integer type of any width,
    // Int128 and UInt128 included, passes when its value is in range, and a float, a decimal, a
    // Bool or a string does not, whatever its value (docs/tensor-quantized.md, "Validation").
    // The refusal is null for a value that passes, the tail of the message for an integer out of
    // range, and a full stop alone for the message with no tail.
    public static IEnumerable<object?[]> IntegerFieldValues() => new[]
    {
        new object?[] { (sbyte)1, null },
        new object?[] { (byte)1, null },
        new object?[] { (short)1, null },
        new object?[] { (ushort)1, null },
        new object?[] { 1, null },
        new object?[] { 1u, null },
        new object?[] { 1L, null },
        new object?[] { 1UL, null },
        new object?[] { new Esiur.Data.Int128(1, 0), null },
        new object?[] { new Esiur.Data.UInt128(1, 0), null },
        new object?[] { (sbyte)-1, ", not -1." },
        new object?[] { 256, ", not 256." },
        new object?[] { new Esiur.Data.Int128(ulong.MaxValue, ulong.MaxValue), ", not -1." },
        new object?[] { new Esiur.Data.UInt128(0, 1), ", not 18446744073709551616." },
        new object?[] { new Esiur.Data.UInt128(ulong.MaxValue, ulong.MaxValue), ", not 340282366920938463463374607431768211455." },
        // Not sent as an integer type: the wire type is judged before the value.
        new object?[] { 1f, "." },
        new object?[] { 1d, "." },
        new object?[] { 300f, "." },
        new object?[] { 1m, "." },
        new object?[] { 1.5, "." },
        new object?[] { double.NaN, "." },
        new object?[] { float.NegativeInfinity, "." },
        new object?[] { true, "." },
        new object?[] { "1", "." },
        new object?[] { new object[] { 1 }, "." },
    };

    [Theory]
    [MemberData(nameof(IntegerFieldValues))]
    public void RuleZero_GoesByTheTypeSent_ThenByValue(object value, string? refusal)
    {
        // An accepted type carries 0 as Packing, a refused value is the Packing as it is.
        var record = QuantizedTensor.FromFields(new object?[]
        {
            null, refusal == null ? Zero(value) : value, new Tensor<float>(new[] { 2f }),
            new Tensor<sbyte>(new sbyte[] { 1, 2, 3 }, 3), 0u, null,
        });

        Assert.Equal(refusal == null ? null : "QuantizedTensor `Packing` must be an integer from 0 to 255" + refusal,
            QuantizedTensor.DescribeInvalid(record));

        if (refusal == null)
        {
            Assert.Equal(0, record.Packing);
            Assert.Null(record.WireFields);
            Assert.Equal(new[] { 2f, 4f, 6f }, record.Dequantize().ToArray());
        }
        else
        {
            Assert.Same(value, record.WireFields![1]);
        }
    }

    // The value of the same type as v, holding 0.
    static object Zero(object v) => v switch
    {
        Esiur.Data.Int128 => new Esiur.Data.Int128(0, 0),
        Esiur.Data.UInt128 => new Esiur.Data.UInt128(0, 0),
        _ => Convert.ChangeType(0, v.GetType(), System.Globalization.CultureInfo.InvariantCulture),
    };

    // `Blocks`: a typed list of an integer type decodes to an array of that type. One message for
    // every failure, and no item is named.
    public static IEnumerable<object?[]> BlocksValues() => new[]
    {
        new object?[] { new uint[] { 1, 0 }, true },
        new object?[] { new sbyte[] { 1, 0 }, true },
        new object?[] { new short[] { 1, 0 }, true },
        new object?[] { new ushort[] { 1, 0 }, true },
        new object?[] { new[] { 1, 0 }, true },
        new object?[] { new[] { 1L, 0L }, true },
        new object?[] { new[] { 1UL, 0UL }, true },
        new object?[] { new[] { new Esiur.Data.UInt128(1, 0), new Esiur.Data.UInt128(0, 0) }, true },
        new object?[] { new[] { 1f, 0f }, false },
        new object?[] { new[] { 1d, 0d }, false },
        new object?[] { new[] { 1m, 0m }, false },
        new object?[] { new[] { true, false }, false },
        new object?[] { new object[] { 1u, 0u }, false },
        new object?[] { new[] { -1, 1 }, false },
        new object?[] { new[] { 1UL, 4294967296UL }, false },
        new object?[] { "1,0", false },
        new object?[] { (byte)1, false },
        new object?[] { 1u, false },
        new object?[] { new[,] { { 1u, 0u } }, false },
    };

    [Theory]
    [MemberData(nameof(BlocksValues))]
    public void RuleZero_TakesBlocksAsATypedListOfAnyIntegerType(object value, bool accepted)
    {
        var record = QuantizedTensor.FromFields(new object?[]
        {
            value, (byte)0, new Tensor<float>(new[] { 2f, 3f }, 2),
            new Tensor<sbyte>(new sbyte[] { 1, 1, 1, 1, 1, 1 }, 2, 3), 0u, null,
        });

        if (accepted)
        {
            Assert.Null(QuantizedTensor.DescribeInvalid(record));
            Assert.Null(record.WireFields);
            Assert.Equal(new uint[] { 1, 0 }, record.Blocks);
            Assert.Equal(new[] { 2f, 2f, 2f, 3f, 3f, 3f }, record.Dequantize().ToArray());
            return;
        }

        Assert.Equal("QuantizedTensor `Blocks` must be null or a list of integers from 0 to 4294967295.",
            QuantizedTensor.DescribeInvalid(record));
        Assert.Null(record.Blocks);
        Assert.Same(value, record.WireFields![0]);
    }

    [Theory]
    [InlineData(1, "Packing", "an integer from 0 to 255")]
    [InlineData(4, "Width", "an integer from 0 to 4294967295")]
    public void RuleZero_RefusesNullOutsideBlocks(int index, string name, string range)
    {
        var fields = new object?[]
        {
            null, (byte)0, new Tensor<float>(new[] { 2f }),
            new Tensor<sbyte>(new sbyte[] { 3 }, 1), 0u, null,
        };
        Assert.Null(QuantizedTensor.DescribeInvalid(QuantizedTensor.FromFields(fields)));

        fields[index] = null;
        var record = QuantizedTensor.FromFields(fields);
        var message = $"QuantizedTensor `{name}` must be {range}.";
        Assert.NotNull(record.WireFields);
        Assert.Equal(message, QuantizedTensor.DescribeInvalid(record));
        Assert.Equal(message, QuantizedTensor.DescribeInvalid(new LeasedRecord(WellKnownTypeDefs.QuantizedTensor, fields)));
    }

    [Fact]
    public void RuleZero_ChecksPackingWidthBlocksInThatOrder()
    {
        var fields = new object?[]
        {
            new[] { 1f }, 300, new Tensor<float>(new[] { 2f }), null, "x", null,
        };
        string? Describe() => QuantizedTensor.DescribeInvalid(QuantizedTensor.FromFields(fields));

        Assert.Equal("QuantizedTensor `Packing` must be an integer from 0 to 255, not 300.", Describe());
        fields[1] = (byte)0;
        Assert.Equal("QuantizedTensor `Width` must be an integer from 0 to 4294967295.", Describe());
        fields[4] = 0u;
        Assert.Equal("QuantizedTensor `Blocks` must be null or a list of integers from 0 to 4294967295.", Describe());
        fields[0] = null;
        // Then rule 1.
        Assert.Equal("QuantizedTensor `Values` must be a tensor of a quantized element type, not Null.", Describe());
    }

    [Fact]
    public void ARecordBuiltInCode_AlwaysPassesRuleZero()
    {
        // The properties are typed: nothing a caller can set fails rule 0, so the first refusal is rule 1.
        var record = new QuantizedTensor { Blocks = new uint[] { uint.MaxValue }, Packing = 255, Width = uint.MaxValue };
        Assert.Equal("QuantizedTensor `Values` must be a tensor of a quantized element type, not Null.",
            QuantizedTensor.DescribeInvalid(record));
    }

    [Fact]
    public void AWidthPastTheRangeOfAnInt_IsCheckedWithItsRealValue()
    {
        LeasedRecord Packed(int scaleSize) => new(WellKnownTypeDefs.QuantizedTensor,
            new uint[] { 32 }, QuantizedPacking.Int4, new TensorHead(TruIdentifier.Float32, scaleSize),
            new TensorHead(TruIdentifier.UInt8, 1_100_000_000), 2_200_000_000u, null);

        // ceil(2200000000 / 32) blocks.
        Assert.Null(QuantizedTensor.DescribeInvalid(Packed(68_750_000)));
        Assert.Equal("QuantizedTensor `Scale` is Tensor<Float32>[67108864]; blocks [32] of [2200000000] need [68750000].",
            QuantizedTensor.DescribeInvalid(Packed(67_108_864)));

        // Per axis, the message names the real size.
        var perAxis = new LeasedRecord(WellKnownTypeDefs.QuantizedTensor,
            new uint[] { 1 }, QuantizedPacking.UInt4, new TensorHead(TruIdentifier.Float32, 3),
            new TensorHead(TruIdentifier.UInt8, 1_100_000_000), 2_200_000_000u, null);
        Assert.Equal("QuantizedTensor `Scale` is Tensor<Float32>[3]; blocks [1] of [2200000000] need [2200000000].",
            QuantizedTensor.DescribeInvalid(perAxis));
    }
}
