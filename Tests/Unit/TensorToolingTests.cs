using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Misc;
using Esiur.Protocol;
using Esiur.Proxy;
using Esiur.Resource;
using Esiur.Schema.Llm;
using Esiur.Stores;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Esiur.Tests.Unit;

[Resource]
public partial class TensorTooling
{
    [Export]
    [TensorShape(-1, 4)]
    public Tensor<float>? Embeddings { get; set; }

    [Export]
    public Tensor<Float16>? Halves { get; set; }

    [Export]
    [TensorShape(2, -1)]
    public float[,]? Matrix { get; set; }

    [Export]
    public int[,,]? Volume { get; set; }

    [Export]
    public string? Name { get; set; }

    [Export]
    [return: TensorShape(2)]
    public Tensor<double> Pair([TensorShape(3, -1)] Tensor<short> input, Tensor<bool>? mask = null)
        => new Tensor<double>(2);

    [Export]
    public Tensor<float>[] Split(Tensor<float> input) => new[] { input };

    [Export]
    [TensorShape(16)]
    public event ResourceEventHandler<Tensor<Float16>>? Sample;

    public void Raise(Tensor<Float16> value) => Sample?.Invoke(value);
}

[Export]
public class TensorToolingRecord : IRecord
{
    [TensorShape(3)]
    public Tensor<float>? Vector { get; set; }

    public double[,]? Grid { get; set; }
}

[Resource]
public partial class WrongRankOnArray
{
    [Export]
    [TensorShape(4)]
    public float[,]? Matrix { get; set; }
}

public class TensorJsonHolder
{
    public string? Name { get; set; }
    public Tensor<float>? Weights { get; set; }
    public Tensor? Any { get; set; }
}

// docs/tensor-type.md, "Tooling": everywhere a type is named, converted or printed.
public class TensorToolingTests
{
    static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    static byte[] Compose(object value) => Codec.Compose(value, Warehouse.Default, null);

    static object Parse(byte[] bytes)
    {
        var (consumed, parsed) = Codec.ParseSync(bytes, 0, Warehouse.Default);
        Assert.Equal((uint)bytes.Length, consumed);
        return parsed;
    }

    static string CastError(object value, Type target)
        => Assert.Throws<InvalidCastException>(() => RuntimeCaster.Cast(value, target)).Message;

    // ---- rectangular arrays -----------------------------------------------------------------

    [Fact]
    public void RectangularArray_IsDeclaredAsATensorOfItsRank()
    {
        var warehouse = new Warehouse();

        Assert.Equal("Tensor<Float32>[*,*]", Tru.FromType(typeof(float[,]), warehouse)!.ToString());
        Assert.Equal("Tensor<Int32>[*,*,*]", Tru.FromType(typeof(int[,,]), warehouse)!.ToString());
        Assert.Equal("Tensor<Float16>[*,*]", Tru.FromType(typeof(Float16[,]), warehouse)!.ToString());

        // A one-dimensional array stays a list.
        Assert.Equal(TruIdentifier.TypedList, Tru.FromType(typeof(float[]), warehouse)!.Identifier);
    }

    [Fact]
    public void RectangularArray_IsSentAsTheTensorOfItsShape()
    {
        var matrix = new float[,] { { 1, 2, 3 }, { 4, 5, 6 } };
        var tensor = new Tensor<float>(new float[] { 1, 2, 3, 4, 5, 6 }, 2, 3);

        Assert.Equal(Hex(Compose(tensor)), Hex(Compose(matrix)));

        var parsed = Assert.IsType<Tensor<float>>(Parse(Compose(matrix)));
        Assert.Equal(matrix, Assert.IsType<float[,]>(RuntimeCaster.Cast(parsed, typeof(float[,]))));
    }

    [Fact]
    public void RectangularArray_ConvertsBothWaysForEveryElementType()
    {
        Check(new bool[,] { { true, false }, { false, true } });
        Check(new byte[,] { { 1, 2 }, { 3, 255 } });
        Check(new sbyte[,] { { -1, 2 }, { 3, -128 } });
        Check(new short[,] { { -1, 2 }, { 3, short.MinValue } });
        Check(new ushort[,] { { 1, 2 }, { 3, ushort.MaxValue } });
        Check(new int[,,] { { { 1, 2 }, { 3, 4 } }, { { 5, 6 }, { 7, int.MinValue } } });
        Check(new uint[,] { { 1, 2 }, { 3, uint.MaxValue } });
        Check(new long[,] { { 1, 2 }, { 3, long.MinValue } });
        Check(new ulong[,] { { 1, 2 }, { 3, ulong.MaxValue } });
        Check(new float[,] { { 1.5f, float.NaN }, { float.NegativeInfinity, -0f } });
        Check(new double[,] { { 1.5, double.NaN }, { double.PositiveInfinity, -0d } });
        Check(new Float16[,] { { (Float16)1.5f, Float16.NaN }, { Float16.NegativeInfinity, Float16.Zero } });
        Check(new float[0, 3]);

        static void Check(Array array)
        {
            var tensor = Tensor.FromArray(array);

            var shape = new int[array.Rank];
            for (var i = 0; i < shape.Length; i++)
                shape[i] = array.GetLength(i);

            Assert.Equal(shape, tensor.Shape);

            // Row-major order is the order a rectangular array enumerates in.
            var expected = array.Cast<object>().ToArray();
            var back = tensor.ToRectangularArray();

            Assert.Equal(array.GetType(), back.GetType());
            Assert.Equal(expected, back.Cast<object>().ToArray());
            Assert.Same(tensor, RuntimeCaster.Cast(tensor, tensor.GetType()));
            Assert.Equal(expected, ((Array)RuntimeCaster.Cast(tensor, array.GetType())!).Cast<object>().ToArray());
            Assert.Equal(tensor.GetType(), RuntimeCaster.Cast(array, tensor.GetType())!.GetType());
        }
    }

    [Fact]
    public void RectangularArray_SlicedTensorCopiesOnlyItsOwnElements()
    {
        var backing = new float[] { 9, 1, 2, 3, 4, 9 };
        var tensor = new Tensor<float>(new Memory<float>(backing, 1, 4), 2, 2);

        Assert.Equal(new float[,] { { 1, 2 }, { 3, 4 } }, (float[,])tensor.ToRectangularArray());
    }

    [Fact]
    public void RectangularArray_MemberTakesItsShapeFromTheAttribute()
    {
        var definition = new LocalTypeDef(typeof(TensorTooling), new Warehouse());

        Assert.Equal("Tensor<Float32>[2,*]",
            definition.GetPropertyDefByName(nameof(TensorTooling.Matrix)).ValueType.ToString().TrimEnd('?'));
        Assert.Equal("Tensor<Int32>[*,*,*]",
            definition.GetPropertyDefByName(nameof(TensorTooling.Volume)).ValueType.ToString().TrimEnd('?'));

        var exception = Assert.ThrowsAny<Exception>(
            () => new LocalTypeDef(typeof(WrongRankOnArray), new Warehouse()));
        Assert.Contains("declares 1 dimensions; its type has 2", exception.ToString());
    }

    [Fact]
    public void RectangularArray_NestedInAListAndARecord()
    {
        var list = new[] { new double[,] { { 1, 2 } }, new double[,] { { 3 }, { 4 } } };
        var parsed = Parse(Compose(list));

        var tensors = Assert.IsType<Tensor<double>[]>(parsed);
        Assert.Equal(new[] { 1, 2 }, tensors[0].Shape);
        Assert.Equal(new[] { 2, 1 }, tensors[1].Shape);

        var back = Assert.IsType<double[][,]>(RuntimeCaster.Cast(parsed, typeof(double[][,])));
        Assert.Equal(list[1], back[1]);
    }

    [Fact]
    public void RectangularArray_AsARecordField_ButNotConvertedInsideATuple()
    {
        var record = new TensorToolingRecord
        {
            Vector = new Tensor<float>(new float[] { 1, 2, 3 }, 3),
            Grid = new double[,] { { 1, 2 }, { 3, 4 }, { 5, 6 } },
        };

        var parsed = Assert.IsType<TensorToolingRecord>(Parse(Compose(record)));
        Assert.Equal(new float[] { 1, 2, 3 }, parsed.Vector!.ToArray());
        Assert.Equal(record.Grid, parsed.Grid);

        var tuple = (new int[,] { { 1, 2 } }, "label");
        var back = Parse(Compose(tuple));
        var (matrix, label) = Assert.IsType<ValueTuple<Tensor<int>, string>>(back);
        Assert.Equal(new[] { 1, 2 }, matrix.Shape);
        Assert.Equal("label", label);

        // The caster does not convert the items of a tuple, tensors or otherwise, so a tuple
        // member that holds a matrix is declared with Tensor<T>.
        Assert.Throws<InvalidCastException>(() => RuntimeCaster.Cast(back, typeof((int[,], string))));
    }

    // ---- casting ----------------------------------------------------------------------------

    [Fact]
    public void Casting_Rule1_TheElementTypeIsNeverConverted()
    {
        var tensor = new Tensor<float>(new float[] { 1, 2 }, 2);

        Assert.Equal(
            "Cannot convert Tensor<Float32>[2] to Tensor<Float64>: the element type of a tensor is never converted.",
            CastError(tensor, typeof(Tensor<double>)));
        Assert.Contains("never converted", CastError(tensor, typeof(double[])));
        Assert.Contains("never converted", CastError(tensor, typeof(float?[])));
        Assert.Contains("never converted", CastError(tensor, typeof(object[])));
        Assert.Contains("never converted", CastError(new Tensor<float>(1, 2), typeof(double[,])));
        Assert.Contains("never converted", CastError(new float[1, 2], typeof(Tensor<double>)));
        Assert.Contains("never converted", CastError(new byte[] { 1, 2 }, typeof(Tensor<float>)));
    }

    [Fact]
    public void Casting_Rule2_AListOfNumbersBecomesARank1Tensor()
    {
        var fromObjects = Assert.IsType<Tensor<float>>(
            RuntimeCaster.Cast(new object[] { 1, 2.5, (byte)3, 4L }, typeof(Tensor<float>)));
        Assert.Equal(new[] { 4 }, fromObjects.Shape);
        Assert.Equal(new float[] { 1, 2.5f, 3, 4 }, fromObjects.ToArray());

        Assert.Equal(new long[] { 1, -2 },
            Assert.IsType<Tensor<long>>(RuntimeCaster.Cast(new[] { 1, -2 }, typeof(Tensor<long>))).ToArray());
        Assert.Equal(new double[] { 1.5, 2 },
            Assert.IsType<Tensor<double>>(RuntimeCaster.Cast(new List<float> { 1.5f, 2 }, typeof(Tensor<double>))).ToArray());
        Assert.Equal(new[] { true, false },
            Assert.IsType<Tensor<bool>>(RuntimeCaster.Cast(new object[] { true, false }, typeof(Tensor<bool>))).ToArray());
        Assert.Equal(new[] { 0 },
            Assert.IsType<Tensor<int>>(RuntimeCaster.Cast(Array.Empty<object>(), typeof(Tensor<int>))).Shape);

        var halves = Assert.IsType<Tensor<Float16>>(
            RuntimeCaster.Cast(new[] { 1.5, 65520.0, -1e-9 }, typeof(Tensor<Float16>)));
        Assert.Equal(new ushort[] { 0x3E00, 0x7C00, 0x8000 }, halves.ToArray().Select(x => x.Bits).ToArray());

        // An array of the element type is wrapped, as the constructor does; raw data is the
        // bytes it already is.
        var floats = new float[] { 1, 2, 3 };
        var wrapped = Assert.IsType<Tensor<float>>(RuntimeCaster.Cast(floats, typeof(Tensor<float>)));
        floats[0] = 7;
        Assert.Equal(7, wrapped.Span[0]);
        Assert.Equal(new byte[] { 1, 2 },
            Assert.IsType<Tensor<byte>>(RuntimeCaster.Cast(new byte[] { 1, 2 }, typeof(Tensor<byte>))).ToArray());
    }

    [Fact]
    public void Casting_Rule2_UsesTheScalarRulesPerElement()
    {
        Assert.Contains("item 1", CastError(new object[] { 1, 300 }, typeof(Tensor<byte>)));
        Assert.Contains("item 0", CastError(new object[] { -1 }, typeof(Tensor<uint>)));
        Assert.Contains("item 1 is null", CastError(new object?[] { 1, null }, typeof(Tensor<float>)));
        Assert.Contains("item 0", CastError(new object[] { new object() }, typeof(Tensor<float>)));
    }

    [Fact]
    public void Casting_Rule3_ARank1TensorBecomesAListOfTheSameElementType()
    {
        var tensor = new Tensor<float>(new float[] { 1, 2, 3 }, 3);

        Assert.Equal(new float[] { 1, 2, 3 }, Assert.IsType<float[]>(RuntimeCaster.Cast(tensor, typeof(float[]))));
        Assert.Equal(new List<float> { 1, 2, 3 },
            Assert.IsType<List<float>>(RuntimeCaster.Cast(tensor, typeof(List<float>))));
        Assert.Empty(Assert.IsType<int[]>(RuntimeCaster.Cast(new Tensor<int>(0), typeof(int[]))));
    }

    [Fact]
    public void Casting_Rule4_NothingElseConverts()
    {
        var matrix = new Tensor<float>(2, 3);

        Assert.Equal(
            "Cannot convert Tensor<Float32>[2,3] to a list of Float32: only a tensor of rank 1 converts to a list.",
            CastError(matrix, typeof(float[])));
        Assert.Contains("only a tensor of rank 1", CastError(new Tensor<float>(), typeof(List<float>)));
        Assert.Contains("rank of a tensor is never changed", CastError(matrix, typeof(float[,,])));
        Assert.Contains("rank of a tensor is never changed", CastError(new float[] { 1, 2 }, typeof(float[,])));
        Assert.Contains("rank of a tensor is never changed",
            CastError(new[] { new float[] { 1 }, new float[] { 2 } }, typeof(float[,])));
        Assert.Contains("Cannot convert", CastError(new float[1, 2], typeof(float[,,])));
        Assert.Contains("Cannot convert", CastError(new float[1, 2], typeof(float[])));
        Assert.Contains("Cannot convert", CastError(matrix, typeof(int)));
        Assert.Contains("Cannot convert", CastError("text", typeof(Tensor<float>)));
        Assert.Contains("Cannot convert", CastError(5, typeof(Tensor<float>)));
    }

    [Fact]
    public void Casting_ATensorStaysItselfWhereNoTypeIsDeclared()
    {
        var tensor = new Tensor<float>(2, 3);

        Assert.Same(tensor, RuntimeCaster.Cast(tensor, typeof(object)));
        Assert.Same(tensor, RuntimeCaster.Cast(tensor, typeof(Tensor)));
        Assert.Equal("Tensor<Float32>[2,3]", RuntimeCaster.Cast(tensor, typeof(string)));
    }

    [Fact]
    public void ShapeCheck_CoversListsAndRectangularArrays()
    {
        var declared = TruTensor.Declare(TruIdentifier.Float32, false, new[] { -1, 4 });
        var vector = TruTensor.Declare(TruIdentifier.Float32, true, new[] { 3 });
        var any = new TruTensor(TruIdentifier.Float32, false);

        // A list stands for the rank-1 tensor casting makes of it.
        Assert.Equal(
            "is declared Tensor<Float32>[*,4] and cannot hold Tensor<Float32>[3].",
            TruTensor.DescribeMismatch(declared, new object[] { 1, 2, 3 }));
        Assert.Equal(
            "is declared Tensor<Float32>[3] and cannot hold Tensor<Float32>[2].",
            TruTensor.DescribeMismatch(vector, new double[] { 1, 2 }));
        Assert.Null(TruTensor.DescribeMismatch(vector, new List<int> { 1, 2, 3 }));
        Assert.Null(TruTensor.DescribeMismatch(any, new object[] { 1, 2, 3 }));

        Assert.Null(TruTensor.DescribeMismatch(declared, new float[7, 4]));
        Assert.Equal(
            "is declared Tensor<Float32>[*,4] and cannot hold Tensor<Float32>[2,5].",
            TruTensor.DescribeMismatch(declared, new float[2, 5]));
        Assert.Equal(
            "is declared Tensor<Float32>[*,4] and cannot hold Tensor<Float64>[2,4].",
            TruTensor.DescribeMismatch(declared, new double[2, 4]));

        // Not the shape check's business.
        Assert.Null(TruTensor.DescribeMismatch(declared, null));
        Assert.Null(TruTensor.DescribeMismatch(declared, "text"));
        Assert.Null(TruTensor.DescribeMismatch(declared, new byte[] { 1 }));
    }

    [Theory]
    // Just above the tie between 1 and the next half: rounding through a float lands on the tie
    // and then on the even neighbour, which is the wrong one.
    [InlineData(1 + 1.0 / 2048 + 1.0 / (1L << 40), 0x3C01)]
    [InlineData(1 + 3.0 / 2048 - 1.0 / (1L << 40), 0x3C01)]
    [InlineData(1 + 1.0 / 2048, 0x3C00)]
    [InlineData(1 + 3.0 / 2048, 0x3C02)]
    [InlineData(65519.99, 0x7BFF)]
    [InlineData(65520.0, 0x7C00)]
    [InlineData(1e300, 0x7C00)]
    [InlineData(-1e300, 0xFC00)]
    [InlineData(1e-300, 0x0000)]
    [InlineData(2.9802322387695312e-8, 0x0000)]
    [InlineData(2.98023223876954e-8, 0x0001)]
    [InlineData(-0.0, 0x8000)]
    public void Float16_FromDouble_RoundsOnce(double value, int bits)
        => Assert.Equal((ushort)bits, ((Float16)value).Bits);

    // ---- proxy generator --------------------------------------------------------------------

    static async Task<Warehouse> CreateWarehouseAsync()
    {
        var warehouse = new Warehouse();
        await warehouse.Put("sys", new MemoryStore());
        return warehouse;
    }

    // The generator works from the definition a client receives, so the local one is sent
    // through its wire form first.
    static async Task<RemoteTypeDef> RemoteDefinitionOf(Type type)
    {
        var warehouse = await CreateWarehouseAsync();
        var local = new LocalTypeDef(type, warehouse);
        var bytes = Codec.Compose(TypeDefInfo.FromTypeDef(local), warehouse, null!);

        var connection = await warehouse.Put("sys/type-parser", new EpConnection());
        connection.RemoteDomain = "remote.test";

        return await RemoteTypeDef.Parse(
            new RemoteTypeDef(), connection.RemoteDomain, bytes, connection, Array.Empty<ulong>());
    }

    [Fact]
    public async Task ProxyGenerator_NamesTensorsAndRestatesTheirShape()
    {
        var definition = await RemoteDefinitionOf(typeof(TensorTooling));
        var source = TypeDefGenerator.GenerateClass(definition, new TypeDef[] { definition }, asyncSetters: false);

        // Whether a member is nullable is detected apart from its type, so the names are
        // matched without the marker.
        source = source.Replace("?", "");

        Assert.Contains("[Export] [TensorShape(-1, 4)] public Tensor<float> Embeddings {", source);
        Assert.Contains("[Export] public Tensor<Float16> Halves {", source);
        Assert.Contains("[Export] [TensorShape(2, -1)] public Tensor<float> Matrix {", source);
        Assert.Contains("[Export] [TensorShape(-1, -1, -1)] public Tensor<int> Volume {", source);
        Assert.Contains("[return: TensorShape(2)]", source);
        Assert.Contains(
            "public AsyncReply<Tensor<double>> Pair([TensorShape(3, -1)] Tensor<short> input,Tensor<bool> mask = null)",
            source);
        // Each argument travels under its own position.
        Assert.Contains("var args = new Map<byte, object>(){[0] = input};", source);
        Assert.Contains("if (mask != null) args[1] = mask;", source);
        Assert.Contains("public AsyncReply<Tensor<float>[]> Split(Tensor<float> input)", source);
        Assert.Contains(
            "[Export] [TensorShape(16)] public event ResourceEventHandler<Tensor<Float16>> Sample;", source);
    }

    [Fact]
    public async Task ProxyGenerator_OutputCompilesAndDeclaresTheSameTypes()
    {
        var definition = await RemoteDefinitionOf(typeof(TensorTooling));
        var source = TypeDefGenerator.GenerateClass(definition, new TypeDef[] { definition }, asyncSetters: false);

        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToList();
        references.Add(MetadataReference.CreateFromFile(typeof(Tensor).Assembly.Location));

        var compilation = CSharpCompilation.Create(
            "Generated.TensorProxy." + Guid.NewGuid().ToString("N"),
            new[] { CSharpSyntaxTree.ParseText(source) },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        using var stream = new MemoryStream();
        var emitted = compilation.Emit(stream);
        Assert.True(emitted.Success,
            string.Join(Environment.NewLine, emitted.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error))
            + Environment.NewLine + source);

        stream.Position = 0;
        var proxy = AssemblyLoadContext.Default.LoadFromStream(stream)
            .GetType(typeof(TensorTooling).FullName!, throwOnError: true)!;

        // The attributes the generator wrote say what the node declared.
        Assert.Equal(new[] { -1, 4 },
            proxy.GetProperty("Embeddings")!.GetCustomAttribute<TensorShapeAttribute>()!.Shape);
        Assert.Null(proxy.GetProperty("Halves")!.GetCustomAttribute<TensorShapeAttribute>());

        var pair = proxy.GetMethod("Pair")!;
        Assert.Equal(new[] { 3, -1 }, pair.GetParameters()[0].GetCustomAttribute<TensorShapeAttribute>()!.Shape);
        Assert.Equal(new[] { 2 },
            ((TensorShapeAttribute)pair.ReturnParameter.GetCustomAttributes(typeof(TensorShapeAttribute), false)[0]).Shape);
        Assert.Equal(new[] { 16 }, proxy.GetEvent("Sample")!.GetCustomAttribute<TensorShapeAttribute>()!.Shape);
    }

    [Fact]
    public async Task ProxyGenerator_RecordPropertiesCarryTheirShape()
    {
        var definition = await RemoteDefinitionOf(typeof(TensorToolingRecord));
        var source = TypeDefGenerator.GenerateRecord(definition, new TypeDef[] { definition });

        source = source.Replace("?", "");

        Assert.Contains("[TensorShape(3)] public Tensor<float> Vector { get; set; }", source);
        Assert.Contains("[TensorShape(-1, -1)] public Tensor<double> Grid { get; set; }", source);
    }

    [Fact]
    public void ProxyGenerator_ShapeAttributeOnlyWhereTheRankIsDeclared()
    {
        Assert.Equal("", TypeDefGenerator.GetTensorShapeAttribute(new TruTensor(TruIdentifier.Float32, false)));
        Assert.Equal("", TypeDefGenerator.GetTensorShapeAttribute(new TruPrimitive(TruIdentifier.Int32, false, typeof(int))));
        Assert.Equal("[TensorShape()] ",
            TypeDefGenerator.GetTensorShapeAttribute(new TruTensor(TruIdentifier.Float32, false, Array.Empty<uint>())));
        Assert.Equal("[return: TensorShape(-1, 768)] ",
            TypeDefGenerator.GetTensorShapeAttribute(
                new TruTensor(TruIdentifier.Float32, true, new[] { TruTensor.FreeSize, 768u }), "return"));
        // A size no .NET array can have is no constraint a .NET value could meet.
        Assert.Equal("[TensorShape(-1)] ",
            TypeDefGenerator.GetTensorShapeAttribute(new TruTensor(TruIdentifier.UInt8, false, new[] { 3000000000u })));

        Assert.Equal("Tensor<Float16>?",
            TypeDefGenerator.GetTypeName(new TruTensor(TruIdentifier.Float16, true), Array.Empty<TypeDef>()));
    }

    // ---- JSON -------------------------------------------------------------------------------

    static readonly JsonSerializerOptions Compact = new();

    static Tensor<float> Example => new(new float[] { 0.5f, 0.25f, 1, 2, 3, 4 }, 2, 3);

    const string ExampleJson = "{\"dtype\":\"float32\",\"shape\":[2,3],\"data\":\"AAAAPwAAgD4AAIA/AAAAQAAAQEAAAIBA\"}";

    [Fact]
    public void Json_WritesTheObjectFormOfTheSpecification()
    {
        Assert.Equal(ExampleJson, JsonSerializer.Serialize(Example, Compact));
        Assert.Equal(ExampleJson, JsonSerializer.Serialize<Tensor>(Example, Compact));
        Assert.Equal(ExampleJson, JsonSerializer.Serialize<object>(Example, Compact));

        Assert.Equal("{\"dtype\":\"int64\",\"shape\":[],\"data\":\"/v////////8=\"}",
            JsonSerializer.Serialize(new Tensor<long>(new long[] { -2 }), Compact));
        Assert.Equal("{\"dtype\":\"bool\",\"shape\":[0],\"data\":\"\"}",
            JsonSerializer.Serialize(new Tensor<bool>(0), Compact));
    }

    [Fact]
    public void Json_ReadsTheObjectForm()
    {
        var typed = JsonSerializer.Deserialize<Tensor<float>>(ExampleJson)!;
        Assert.Equal(new[] { 2, 3 }, typed.Shape);
        Assert.Equal(Example.ToArray(), typed.ToArray());

        // Without a declared element type the dtype decides.
        var untyped = Assert.IsType<Tensor<float>>(JsonSerializer.Deserialize<Tensor>(ExampleJson));
        Assert.Equal(Example.ToArray(), untyped.ToArray());

        // Members in any order; unknown ones are ignored.
        var reordered = JsonSerializer.Deserialize<Tensor<float>>(
            "{ \"note\": {\"a\": [1]}, \"data\": \"AACAPw==\", \"shape\": [1.0], \"dtype\": \"float32\" }")!;
        Assert.Equal(new float[] { 1 }, reordered.ToArray());

        Assert.Null(JsonSerializer.Deserialize<Tensor<float>>("null"));

        // Any nonzero byte is true.
        var flags = JsonSerializer.Deserialize<Tensor<bool>>("{\"dtype\":\"bool\",\"shape\":[3],\"data\":\"AAEC\"}")!;
        Assert.Equal(new[] { false, true, true }, flags.ToArray());
    }

    [Fact]
    public void Json_ReadsNestedArraysWhereTheElementTypeIsDeclared()
    {
        var matrix = JsonSerializer.Deserialize<Tensor<float>>("[[0.5, 0.25, 1], [2, 3, 4]]")!;
        Assert.Equal(new[] { 2, 3 }, matrix.Shape);
        Assert.Equal(Example.ToArray(), matrix.ToArray());

        Assert.Equal(new[] { 0 }, JsonSerializer.Deserialize<Tensor<int>>("[]")!.Shape);
        Assert.Equal(new[] { 2, 0 }, JsonSerializer.Deserialize<Tensor<int>>("[[],[]]")!.Shape);
        Assert.Empty(JsonSerializer.Deserialize<Tensor<double>>("3.5")!.Shape);
        Assert.Equal(new[] { 3.5 }, JsonSerializer.Deserialize<Tensor<double>>("3.5")!.ToArray());

        Assert.Equal(new[] { true, false, true, false },
            JsonSerializer.Deserialize<Tensor<bool>>("[true, false, 2, 0]")!.ToArray());
        Assert.Equal(new long[] { -9007199254740991, 100 },
            JsonSerializer.Deserialize<Tensor<long>>("[-9007199254740991, 1e2]")!.ToArray());
        Assert.Equal(new[] { 0.1f }, JsonSerializer.Deserialize<Tensor<float>>("[0.1]")!.ToArray());
        Assert.Equal(new[] { float.PositiveInfinity }, JsonSerializer.Deserialize<Tensor<float>>("[1e39]")!.ToArray());
        Assert.Equal(new ushort[] { 0x3C00, 0x3C02, 0x7C00 },
            JsonSerializer.Deserialize<Tensor<Float16>>("[1.00048828125, 1.00146484375, 65520]")!
                .ToArray().Select(x => x.Bits).ToArray());
    }

    [Theory]
    [InlineData("[[1, 2], [3]]", "not rectangular")]
    [InlineData("[[1, 2], 3]", "not rectangular")]
    [InlineData("[1, [2]]", "not rectangular")]
    [InlineData("[[[[[[[[[1]]]]]]]]]", "at most 8 dimensions")]
    [InlineData("[256]", "outside the range of uint8")]
    [InlineData("[1.5]", "must be an integer")]
    [InlineData("[\"1\"]", "must be a number")]
    [InlineData("[null]", "must be a number")]
    [InlineData("\"AAAA\"", "object or nested arrays")]
    [InlineData("{\"dtype\":\"float32\",\"shape\":[1],\"data\":\"AACAPw==\"}", "never converted")]
    [InlineData("{\"dtype\":\"complex64\",\"shape\":[1],\"data\":\"AA==\"}", "not a tensor element type")]
    [InlineData("{\"dtype\":\"uint8\",\"shape\":[1]}", "needs `dtype`, `shape` and `data`")]
    [InlineData("{\"dtype\":\"uint8\",\"data\":\"AA==\"}", "needs `dtype`, `shape` and `data`")]
    [InlineData("{\"shape\":[1],\"data\":\"AA==\"}", "needs `dtype`, `shape` and `data`")]
    [InlineData("{\"dtype\":\"uint8\",\"shape\":[2],\"data\":\"AA==\"}", "needs 2 bytes of data; 1 were given")]
    [InlineData("{\"dtype\":\"uint8\",\"shape\":[1],\"data\":\"A*==\"}", "not valid base64")]
    [InlineData("{\"dtype\":\"uint8\",\"shape\":[1],\"data\":\"AA\"}", "not valid base64")]
    [InlineData("{\"dtype\":\"uint8\",\"shape\":[1],\"data\":[0]}", "must be a base64 string")]
    [InlineData("{\"dtype\":\"uint8\",\"shape\":[-1],\"data\":\"\"}", "integer from 0 to 4294967294")]
    [InlineData("{\"dtype\":\"uint8\",\"shape\":[1.5],\"data\":\"\"}", "integer from 0 to 4294967294")]
    [InlineData("{\"dtype\":\"uint8\",\"shape\":[\"1\"],\"data\":\"AA==\"}", "must be a number")]
    [InlineData("{\"dtype\":\"uint8\",\"shape\":1,\"data\":\"AA==\"}", "must be an array of sizes")]
    [InlineData("{\"dtype\":\"uint8\",\"shape\":[1,1,1,1,1,1,1,1,1],\"data\":\"AA==\"}", "at most 8 dimensions")]
    [InlineData("{\"dtype\":8,\"shape\":[1],\"data\":\"AA==\"}", "must be a string")]
    public void Json_RefusesWhatItCannotReadExactly(string json, string reason)
    {
        var exception = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Tensor<byte>>(json));
        Assert.Contains(reason, exception.Message);
    }

    [Fact]
    public void Json_NestedArraysNeedADeclaredElementAndASafeInteger()
    {
        Assert.Contains("declares its element type",
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Tensor>("[1, 2]")).Message);
        Assert.Contains("use the object form",
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Tensor<long>>("[9007199254740992]")).Message);
        Assert.Contains("use the object form",
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Tensor<ulong>>("[9007199254740992]")).Message);
        Assert.Contains("outside the range of uint64",
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Tensor<ulong>>("[-1]")).Message);
    }

    [Fact]
    public void Json_KeepsEveryBitPatternThroughTheObjectForm()
    {
        var floats = new Tensor<float>(4);
        var bits = System.Runtime.InteropServices.MemoryMarshal.Cast<float, uint>(floats.Span);
        bits[0] = 0x7FC12345;       // NaN with a payload
        bits[1] = 0xFF800000;       // -Infinity
        bits[2] = 0x80000000;       // -0
        bits[3] = 0x00000001;       // smallest subnormal

        var back = JsonSerializer.Deserialize<Tensor<float>>(JsonSerializer.Serialize(floats))!;
        Assert.Equal(bits.ToArray(),
            System.Runtime.InteropServices.MemoryMarshal.Cast<float, uint>(back.Span).ToArray());
    }

    [Fact]
    public void Json_TensorMembersOfAnOrdinaryObject()
    {
        var holder = new TensorJsonHolder { Name = "w", Weights = Example, Any = new Tensor<byte>(new byte[] { 1, 2 }, 2) };
        var json = JsonSerializer.Serialize(holder, Compact);

        Assert.Equal(
            "{\"Name\":\"w\",\"Weights\":" + ExampleJson + ",\"Any\":{\"dtype\":\"uint8\",\"shape\":[2],\"data\":\"AQI=\"}}",
            json);

        var back = JsonSerializer.Deserialize<TensorJsonHolder>(json)!;
        Assert.Equal(Example.ToArray(), back.Weights!.ToArray());
        Assert.Equal(new byte[] { 1, 2 }, Assert.IsType<Tensor<byte>>(back.Any).ToArray());
    }

    [Fact]
    public async Task Json_ResourceOutputIncludesItsTensors()
    {
        var warehouse = await CreateWarehouseAsync();
        var resource = await warehouse.Put("sys/tooling", new TensorTooling());

        resource.Name = "encoder";
        resource.Embeddings = new Tensor<float>(new float[] { 0.5f, 0.25f, 1, 2 }, 1, 4);
        resource.Matrix = new float[,] { { 1 }, { 2 } };

        using var document = JsonDocument.Parse(JsonSerializer.Serialize<IResource>(resource, Global.SerializeOptions));
        var root = document.RootElement;

        Assert.Equal("encoder", root.GetProperty("Name").GetString());

        var embeddings = root.GetProperty("Embeddings");
        Assert.Equal("float32", embeddings.GetProperty("dtype").GetString());
        Assert.Equal(new[] { 1, 4 }, embeddings.GetProperty("shape").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal("AAAAPwAAgD4AAIA/AAAAQA==", embeddings.GetProperty("data").GetString());

        // A rectangular array is a tensor to every reader.
        var matrix = root.GetProperty("Matrix");
        Assert.Equal(new[] { 2, 1 }, matrix.GetProperty("shape").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal("AACAPwAAAEA=", matrix.GetProperty("data").GetString());

        Assert.Equal(JsonValueKind.Null, root.GetProperty("Halves").ValueKind);
    }

    // ---- LLM schema -------------------------------------------------------------------------

    [Fact]
    public async Task LlmSchema_NamesTheDeclaredTypeAndSummarisesTheValue()
    {
        var warehouse = await CreateWarehouseAsync();
        var resource = await warehouse.Put("sys/tooling", new TensorTooling());

        resource.Embeddings = new Tensor<float>(3, 4);
        resource.Matrix = new float[2, 5];

        var model = LlmTypeModel.FromTypeDef(resource.Instance!.Definition);
        using var document = JsonDocument.Parse(model.ToJson(resource));

        JsonElement Property(string name) => document.RootElement.GetProperty("properties")
            .EnumerateArray().Single(x => x.GetProperty("name").GetString() == name);

        var embeddings = Property("Embeddings");
        Assert.Equal("Tensor<Float32>[*,4]", embeddings.GetProperty("type").GetString()!.TrimEnd('?'));

        var value = embeddings.GetProperty("value");
        Assert.Equal("float32", value.GetProperty("dtype").GetString());
        Assert.Equal(new[] { 3, 4 }, value.GetProperty("shape").EnumerateArray().Select(x => x.GetInt32()));
        Assert.False(value.TryGetProperty("data", out _));

        var matrix = Property("Matrix");
        Assert.Equal("Tensor<Float32>[2,*]", matrix.GetProperty("type").GetString()!.TrimEnd('?'));
        Assert.Equal(new[] { 2, 5 }, matrix.GetProperty("value").GetProperty("shape").EnumerateArray().Select(x => x.GetInt32()));

        Assert.Equal(JsonValueKind.Null, Property("Halves").GetProperty("value").ValueKind);
    }
}
