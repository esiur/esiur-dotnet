using System.Collections;
using System.Runtime.InteropServices;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Protocol;
using Esiur.Resource;

namespace Esiur.Tests.Unit;

[Export]
public class SeveralTensorsRecord : IRecord
{
    public string? Label { get; set; }

    [TensorShape(600)]
    public Tensor<byte>? Fixed600 { get; set; }

    [TensorShape(255)]
    public Tensor<byte>? Fixed255 { get; set; }

    [TensorShape(256)]
    public Tensor<float>? Fixed256 { get; set; }

    [TensorShape(65535)]
    public Tensor<byte>? Fixed65535 { get; set; }

    [TensorShape(65536)]
    public Tensor<byte>? Fixed65536 { get; set; }

    public Tensor<float>? Free { get; set; }

    public Tensor<float>[]? Batch { get; set; }

    public Tensor<float>[][]? Batches { get; set; }

    public RaggedTensor<int>? Ragged { get; set; }

    public QuantizedTensor? Quantized { get; set; }

    public SeveralTensorsRecord? Inner { get; set; }

    public Map<string, Tensor<float>>? Named { get; set; }

    public object? Any { get; set; }

    public float[,]? Grid { get; set; }
}

/// <summary>A record whose getter gives one tensor, changed on every read.</summary>
[Export]
public class SeveralTensorsReusing : IRecord
{
    static readonly Tensor<int> scratch = new(400);

    static int reads;

    public static void Reset() => reads = 0;

    public Tensor<int> First { get => Next(); set { } }

    public Tensor<int> Second { get => Next(); set { } }

    static Tensor<int> Next()
    {
        scratch.Span.Fill(++reads);
        return scratch;
    }
}

[Export]
public class SeveralTensorsVirtual : IRecord
{
    public virtual Tensor<int>? A { get; set; }

    public virtual Tensor<int>? B { get; set; }
}

/// <summary>The properties are automatic where they are declared, and computed here.</summary>
public class SeveralTensorsOverride : SeveralTensorsVirtual
{
    readonly Tensor<int> scratch = new(400);

    public override Tensor<int>? A { get => Fill(1); set { } }

    public override Tensor<int>? B { get => Fill(2); set { } }

    Tensor<int> Fill(int value)
    {
        scratch.Span.Fill(value);
        return scratch;
    }
}

/// <summary>A getter that changes the tensor of the field before it.</summary>
[Export]
public class SeveralTensorsSibling : IRecord
{
    public Tensor<int> A { get; set; } = new(400);

    public int B
    {
        get
        {
            A.Span.Fill(7);
            return 1;
        }
        set { }
    }
}

[Export]
public sealed class SeveralTensorsPlain : IRecord
{
    public Tensor<int>? A { get; set; }
}

public sealed class SeveralTensorsScratchList { }

public sealed class SeveralTensorsUserType : IUserType
{
    public Func<object> Value = null!;

    public object Get() => Value();

    public void Set(object value) { }

    public object SetAndGet(object value) => value;
}

/// <summary>
/// Tensors inside other values are written once, straight into the final buffer
/// (docs/tensor-type.md, "Several tensors in one call"). That changes nothing on the wire: every
/// value here composes to the bytes <see cref="ReferenceComposer"/> gives, which builds each item
/// and copies it into the next container as the library used to.
/// </summary>
public class SeveralTensorsTests
{
    static readonly Warehouse warehouse = new();

    static byte[] Compose(object? value, EpConnection? connection = null)
        => Codec.Compose(value!, warehouse, connection!);

    static byte[] Same(object? value)
    {
        var actual = Compose(value);
        AssertSame(ReferenceComposer.Compose(value, warehouse), actual);
        return actual;
    }

    static void AssertSame(byte[] expected, byte[] actual)
    {
        if (expected.AsSpan().SequenceEqual(actual))
            return;

        var at = expected.AsSpan().CommonPrefixLength(actual);
        Assert.Fail($"The bytes differ at {at}: {expected.Length} bytes expected, {actual.Length} composed; " +
            $"expected {Around(expected, at)}, composed {Around(actual, at)}.");
    }

    static string Around(byte[] bytes, int at)
        => Convert.ToHexString(bytes.AsSpan(Math.Min(at, bytes.Length), Math.Min(16, bytes.Length - Math.Min(at, bytes.Length))));

    static int seed;

    static Tensor Of(TruIdentifier element, params int[] shape)
    {
        var bytes = new byte[shape.Aggregate(1L, (a, b) => a * b) * Tensor.GetElementSize(element)];
        new Random(Interlocked.Increment(ref seed)).NextBytes(bytes);
        if (element == TruIdentifier.Bool)
            for (var i = 0; i < bytes.Length; i++)
                bytes[i] &= 1;
        return Tensor.FromBytes(element, shape, bytes);
    }

    static Tensor<byte> Bytes(int size) => (Tensor<byte>)Of(TruIdentifier.UInt8, size);

    static Tensor<float> Floats(params int[] shape) => (Tensor<float>)Of(TruIdentifier.Float32, shape);

    static RaggedTensor<int> Ragged(params int[] lengths)
        => RaggedTensor<int>.FromRows(lengths.Select(x => Enumerable.Range(x, x).ToArray()).ToArray());

    static byte[] ElementsOf(Tensor tensor)
    {
        var bytes = new byte[tensor.ByteLength];
        tensor.CopyBytesTo(bytes);
        return bytes;
    }

    static Map<K, V> MapOf<K, V>(params (K, V)[] items) where K : notnull
    {
        var map = new Map<K, V>();
        foreach (var (key, value) in items)
            map[key] = value;
        return map;
    }

    // Every way a value holds a tensor.
    static IEnumerable<object> Holders(Tensor<byte> t)
    {
        yield return t;
        yield return new object[] { t };
        yield return new object?[] { 1, t, null, "x" };
        yield return new List<object> { t, t };                              // TypeContinuation
        yield return new object[] { t, 7, t, Bytes(3), t };
        yield return new[] { t, t };
        yield return new List<Tensor<byte>?> { null, t, null, t };
        yield return new[] { new[] { t }, new[] { t, t } };                  // TypeOfTarget around a list
        yield return new object[] { new[] { t }, new[] { t, t }, 5 };        // TypeContinuation around a list
        yield return new object[] { new object[] { new object[] { t } } };
        yield return MapOf<string, Tensor<byte>>(("a", t), ("bc", t));
        yield return MapOf<string, object>(("a", t), ("b", 1), ("c", t));
        yield return MapOf<object, object>(("a", t), (2, t));
        yield return MapOf<byte, object>((1, t), (9, "x"));
        yield return new Dictionary<bool, Tensor<byte>> { [true] = t, [false] = t };
        yield return new Dictionary<string, object> { ["a"] = t, ["b"] = new[] { t } };
        yield return (t, 5);
        yield return (1, t, "x", t);
        yield return ((t, t), new[] { t });
        yield return new SeveralTensorsRecord { Label = "r", Any = t };
        yield return new SeveralTensorsRecord { Any = new object[] { t, new SeveralTensorsRecord { Any = t } }, Inner = new SeveralTensorsRecord { Any = t } };
        yield return new IRecord[] { new SeveralTensorsRecord { Any = t }, new SeveralTensorsRecord { Any = t } };
        yield return new LeasedTuple(new Tru[] { TruTensor.ForValue(t), TruTensor.ForValue(Bytes(1)) }, t, t); // TypeOfTarget
        yield return new[] { new PropertyValue(t, 3, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)), new PropertyValue(null!, null, null) };
        yield return MapOf<ushort, PropertyValue>((4, new PropertyValue(t, 3, null)));
    }

    // ---- the bytes do not change -------------------------------------------------------------

    public static TheoryData<int, int> Boundaries() => new()
    {
        { 0, 8 },
        { 230, 262 },
        { 490, 530 },          // the size from which a tensor is written once
        { 1000, 1030 },
        { 65490, 65540 },
    };

    [Theory]
    [MemberData(nameof(Boundaries))]
    public void Holders_ComposeToTheSameBytes_AroundEveryLengthPrefix(int from, int to)
    {
        for (var size = from; size <= to; size++)
            foreach (var value in Holders(Bytes(size)))
                Same(value);
    }

    [Fact]
    public void Holders_ComposeToTheSameBytes_AroundTheThreeByteLengthPrefix()
    {
        for (var size = 0xFF_FF_FF - 24; size <= 0xFF_FF_FF + 1; size++)
        {
            var t = Bytes(1);
            t = new Tensor<byte>(new byte[size], size);
            t.Span[0] = 1;
            t.Span[size - 1] = 2;

            // Two each: in full, in full inside a list, continued, and declared.
            var value = (size % 4) switch
            {
                0 => (object)new object[] { t },
                1 => new[] { t },
                2 => MapOf<string, Tensor<byte>>(("a", t)),
                _ => new LeasedTuple(new Tru[] { TruTensor.ForValue(t), TruTensor.ForValue(t) }, t, null),
            };

            Same(value);
        }

        // The edge exactly, in full and framed again.
        foreach (var size in new[] { 0xFF_FF_FF - 7, 0xFF_FF_FF - 6, 0xFF_FF_FF - 5, 0xFF_FF_FF, 0x1_00_00_00 })
        {
            var t = new Tensor<byte>(new byte[size], size);
            Same(new object[] { t, t });
            Same((1, t));
        }
    }

    [Fact]
    public void EveryElementType_InEveryHolder()
    {
        foreach (TruIdentifier element in Enum.GetValues(typeof(TruIdentifier)))
        {
            if (!Tensor.IsElementType(element))
                continue;

            foreach (var shape in new[] { Array.Empty<int>(), new[] { 3 }, new[] { 0, 5 }, new[] { 16, 4, 16 }, new[] { 700 } })
            {
                var t = Of(element, shape);
                var other = Of(element, 2, 400);
                var array = Array.CreateInstance(t.GetType(), 3);
                array.SetValue(t, 0);
                array.SetValue(other, 1);
                array.SetValue(t, 2);

                Same(t);
                Same(new object[] { t, other, t, t });
                Same(array);
                Same(MapOf<string, object>(("a", t), ("b", other)));
                Same(new SeveralTensorsRecord { Any = t });
            }
        }
    }

    [Fact]
    public void Records_WithFixedAndFreeFields()
    {
        Same(new SeveralTensorsRecord());
        Same(new SeveralTensorsRecord { Fixed255 = Bytes(255), Fixed600 = Bytes(600), Fixed256 = Floats(256) });
        Same(new SeveralTensorsRecord { Fixed65535 = Bytes(65535), Fixed65536 = Bytes(65536) });
        Same(new SeveralTensorsRecord { Fixed65535 = Bytes(65536), Fixed65536 = Bytes(65535), Fixed600 = Bytes(601) });
        Same(new SeveralTensorsRecord
        {
            Label = "all",
            Fixed600 = Bytes(600),
            Free = Floats(20, 20),
            Batch = new[] { Floats(300), Floats(2), Floats(300) },
            Batches = new[] { new[] { Floats(300), Floats(300) }, new Tensor<float>[0], new[] { Floats(1) } },
            Ragged = Ragged(400, 0, 3),
            Quantized = new QuantizedTensor { Scale = Floats(300), Values = Of(TruIdentifier.Int8, 1000) },
            Named = MapOf<string, Tensor<float>>(("a", Floats(300)), ("b", Floats(1))),
            Any = new Dictionary<string, Tensor<float>> { ["x"] = Floats(300) },
            Grid = new float[20, 20],
            Inner = new SeveralTensorsRecord { Fixed600 = Bytes(600), Inner = new SeveralTensorsRecord { Free = Floats(500) } },
        });
        Same(new[] { new SeveralTensorsRecord { Fixed600 = Bytes(600) }, new SeveralTensorsRecord { Fixed600 = Bytes(600) } });
    }

    [Fact]
    public void RaggedQuantizedAndRectangular()
    {
        var ragged = Ragged(400, 0, 3);
        var quantized = new QuantizedTensor { Scale = Floats(300), Values = Of(TruIdentifier.Int8, 1000) };

        Same(ragged);
        Same(new object[] { ragged, Ragged(1, 2), Ragged(300), Ragged(300) });
        Same(new[] { ragged, Ragged(1), ragged });
        Same((ragged, quantized));
        Same(new object[] { quantized, quantized, new float[30, 30], new float[30, 30], new short[5, 5, 100] });
        Same(MapOf<string, object>(("r", ragged), ("q", quantized), ("g", new double[10, 20])));
        Same(new LeasedTuple(new Tru[] { ragged.Descriptor, ragged.Descriptor }, ragged, Ragged(1)));
    }

    [Fact]
    public void HeadsAndLeases_InACallAndAReply()
    {
        var t = Floats(300);
        var ragged = Ragged(400, 2);
        var lease = new LeaseRef(2, TensorHead.Of(t));
        var raggedLease = new LeaseRef(4, TensorHead.Of(ragged));
        var definition = warehouse.GetLocalTypeDefByType(typeof(SeveralTensorsRecord));
        var options = new CallComposeOptions { Warehouse = warehouse };
        var target = new object[] { 70_000u, (byte)3 };

        LeasedRecord Record(object? lease) => new(definition,
            definition.Properties.Select(x => x.Name switch
            {
                "Any" => t,
                "Fixed600" => Bytes(600),
                "Free" => lease,
                _ => null,
            }).ToArray());

        var tuple = new LeasedTuple(new Tru[] { TruTensor.ForValue(t), TruTensor.ForValue(t), TruTensor.ForValue(t) }, t, lease, t);

        foreach (var arguments in new object[]
        {
            Array.Empty<object>(),
            new object?[] { null },
            new object[] { t, t, t },
            new object[] { t, lease, t, t },
            new object[] { lease, t },
            new object[] { t, 5, raggedLease, ragged, ragged },
            new object[] { Record(lease), t },
            new object[] { tuple, t, (t, t) },
            new object[] { new object[] { t, t }, new[] { t }, new[] { t } },
            new object[] { new SeveralTensorsRecord { Any = t, Fixed600 = Bytes(600) } },
            new object[] { Enumerable.Repeat(t, 1000).ToArray() },
            MapOf<byte, object>((0, t), (1, lease), (2, t)),
            MapOf<byte, object>((0, t), (1, t), (2, "x")),
        })
        {
            var composed = Leases.ComposeCallRequest(target, arguments, options);
            AssertSame(ReferenceComposer.ComposeCall(target, arguments, warehouse), composed.Value);
        }

        foreach (var result in new object[] { lease, raggedLease, Record(lease), tuple })
            AssertSame(ReferenceComposer.ComposeLeasedReply(result, warehouse), Leases.ComposeLeasedReply(result, options).Value);

        Same(new object[] { t, new TensorHead(TruIdentifier.Float32, 300), t, t });
        Same(new object[] { TensorHead.Of(ragged), ragged, ragged });

        // A list whose declared element fixes every size: the heads in full, the rest without a type.
        var declared = TruTensor.ForValue(t);
        var mixed = new object[] { t, TensorHead.Of(t), t, Floats(3), Floats(3), t };
        AssertSame(ReferenceComposer.Array(mixed, declared, warehouse), DataSerializer.TypedArrayComposer(mixed, declared, warehouse, null!));

        Same(new LeasedTuple(new Tru[] { TruTensor.ForValue(t), TruTensor.ForValue(t), TruTensor.ForValue(t) }, t, TensorHead.Of(t), t));
    }

    [Fact]
    public void RandomValues()
    {
        var random = new Random(20261209);

        for (var i = 0; i < 4000; i++)
            Same(Value(0));

        object? Value(int depth)
        {
            var choice = random.Next(depth > 3 ? 10 : 20);
            switch (choice)
            {
                case 0: return null;
                case 1: return random.Next(-100000, 100000);
                case 2: return new string('s', random.Next(0, 600));
                case 3: return new byte[random.Next(0, 600)];
                case 4: return Bytes(random.Next(0, 300));
                case 5: return Bytes(random.Next(480, 1200));
                case 6: return Floats(random.Next(1, 30), random.Next(1, 30));
                case 7: return Ragged(Enumerable.Range(0, random.Next(1, 5)).Select(_ => random.Next(0, 200)).ToArray());
                case 8: return new int[random.Next(0, 30), 10];
                case 9: return new TensorHead(TruIdentifier.Float32, 4, 5);
                case 10: case 11: return Values(depth).ToArray();
                case 12: return Values(depth);
                case 13: return Values(depth).OfType<Tensor<float>>().Append(Floats(200)).ToArray();
                case 14: return MapOf<object, object>(Values(depth).Select((x, i) => ((object)i, x!)).ToArray());
                case 15: return MapOf<string, object>(Values(depth).Select((x, i) => ("k" + i, x!)).ToArray());
                case 16: return Values(depth).Select((x, i) => (x, i)).ToDictionary(x => "k" + x.i, x => x.x!);
                case 17: return (Value(depth + 1), Value(depth + 1), Value(depth + 1));
                case 18: return new[] { Values(depth).ToArray(), Values(depth).ToArray() };
                default:
                    return new SeveralTensorsRecord
                    {
                        Any = Value(depth + 1),
                        Fixed600 = random.Next(2) == 0 ? Bytes(600) : null,
                        Free = random.Next(2) == 0 ? Floats(random.Next(100, 400)) : null,
                        Batch = random.Next(2) == 0 ? new[] { Floats(200), Floats(1) } : null,
                    };
            }
        }

        List<object> Values(int depth)
            => Enumerable.Range(0, random.Next(0, 6)).Select(_ => Value(depth + 1)!).ToList();
    }

    [Fact]
    public void TensorsOverPartOfABuffer_ComposeTheirOwnElements()
    {
        var buffer = Enumerable.Range(0, 5000).Select(x => (float)x).ToArray();
        var view = new Tensor<float>(buffer.AsMemory(1000, 800), 40, 20);
        var back = (object[])Codec.ParseSync(Same(new object[] { view, view }), 0, warehouse).Item2;

        Assert.Equal(buffer.Skip(1000).Take(800), ((Tensor<float>)back[0]).ToArray());
        Assert.Equal(buffer.Skip(1000).Take(800), ((Tensor<float>)back[1]).ToArray());
    }

    [Fact]
    public void RoundTrips()
    {
        var t = Floats(8, 100);
        var small = Floats(3);
        var ragged = Ragged(400, 0, 3);

        var list = (object[])Codec.ParseSync(Compose(new object?[] { t, small, t, t, null, ragged, 5 }), 0, warehouse).Item2;
        Assert.Equal(ElementsOf(t), ElementsOf((Tensor)list[0]));
        Assert.Equal(ElementsOf(small), ElementsOf((Tensor)list[1]));
        Assert.Equal(ElementsOf(t), ElementsOf((Tensor)list[3]));
        Assert.Null(list[4]);
        Assert.Equal(ragged.Compose(), ((RaggedTensor)list[5]).Compose());
        Assert.Equal(5, Convert.ToInt32(list[6]));

        var record = Assert.IsType<SeveralTensorsRecord>(Codec.ParseSync(Compose(new SeveralTensorsRecord
        {
            Fixed600 = Bytes(600),
            Free = t,
            Batch = new[] { t, small },
            Ragged = ragged,
            Any = t,
        }), 0, warehouse).Item2);

        Assert.Equal(600, record.Fixed600!.Length);
        Assert.Equal(ElementsOf(t), ElementsOf(record.Free!));
        Assert.Equal(ElementsOf(small), ElementsOf(record.Batch![1]));
        Assert.Equal(ragged.Compose(), record.Ragged!.Compose());
        Assert.Equal(ElementsOf(t), ElementsOf((Tensor)record.Any!));

        var tuple = ((Tensor<float>, int, Tensor<float>))Codec.ParseSync(Compose((t, 5, small)), 0, warehouse).Item2;
        Assert.Equal(ElementsOf(t), ElementsOf(tuple.Item1));
        Assert.Equal(ElementsOf(small), ElementsOf(tuple.Item3));
    }

    // ---- when the elements are copied --------------------------------------------------------

    sealed class LazyCollection(IEnumerable<object> items) : ICollection<object>, ICollection
    {
        public int Count => 3;
        public bool IsReadOnly => true;
        public bool IsSynchronized => false;
        public object SyncRoot => this;
        public IEnumerator<object> GetEnumerator() => items.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => items.GetEnumerator();
        public void Add(object item) => throw new NotSupportedException();
        public void Clear() => throw new NotSupportedException();
        public bool Contains(object item) => throw new NotSupportedException();
        public void CopyTo(object[] array, int arrayIndex) => throw new NotSupportedException();
        public void CopyTo(Array array, int index) => throw new NotSupportedException();
        public bool Remove(object item) => throw new NotSupportedException();
    }

    [Fact]
    public void ASourceThatReusesOneTensor_GivesEachOfItsStates()
    {
        IEnumerable<object> Reusing(Func<Tensor<int>, object> wrap)
        {
            var scratch = new Tensor<int>(400);
            for (var i = 1; i <= 3; i++)
            {
                scratch.Span.Fill(i);
                yield return wrap(scratch);
            }
            scratch.Span.Fill(9);
        }

        foreach (var wrap in new Func<Tensor<int>, object>[] { x => x, x => new object[] { x }, x => (1, x) })
        {
            var expected = ReferenceComposer.Dynamic(Reusing(wrap), warehouse);
            AssertSame(expected, DataSerializer.DynamicArrayComposer(Reusing(wrap), warehouse, null!));
            AssertSame(expected, DataSerializer.DynamicArrayComposer(new LazyCollection(Reusing(wrap)), warehouse, null!));
        }

        // The list an iterator fills as it is enumerated, its element type declared.
        IEnumerable<Tensor<int>> Typed()
        {
            foreach (Tensor<int> t in Reusing(x => x))
                yield return t;
        }

        var tru = Tru.FromType(typeof(Tensor<int>), warehouse);
        var first = DataSerializer.TypedArrayComposer(Typed(), tru, warehouse, null!);
        var states = Enumerable.Range(1, 3).Select(i => { var t = new Tensor<int>(400); t.Span.Fill(i); return t; }).ToArray();
        AssertSame(DataSerializer.TypedArrayComposer(states, tru, warehouse, null!), first);

        // A record whose getters do the same, and a value an IUserType gives.
        SeveralTensorsReusing.Reset();
        var record = new SeveralTensorsReusing();
        var expectedRecord = ReferenceComposer.Compose(record, warehouse);
        SeveralTensorsReusing.Reset();
        AssertSame(expectedRecord, Compose(record));

        object[] Users()
        {
            var scratch = new Tensor<int>(400);
            return new object[]
            {
                new SeveralTensorsUserType { Value = () => { scratch.Span.Fill(1); return scratch; } },
                new SeveralTensorsUserType { Value = () => { scratch.Span.Fill(2); return new object[] { scratch }; } },
            };
        }

        AssertSame(Compose(new object[] { states[0], new object[] { states[1] } }), Compose(Users()));
    }

    [Fact]
    public void ARecordWhoseGettersComputeTheirValues_GivesEachOfThem()
    {
        // Automatic properties that a derived type overrides. The derived type itself, and the
        // definition of the base with the derived object.
        var derived = new SeveralTensorsOverride();
        var definition = warehouse.GetLocalTypeDefByType(typeof(SeveralTensorsVirtual));
        Assert.All(definition.Properties, x => Assert.False(x.StoresValue));
        AssertSame(ReferenceComposer.Compose(derived, warehouse), Compose(derived));

        // A field changed by the getter after it.
        AssertSame(ReferenceComposer.Compose(new SeveralTensorsSibling(), warehouse), Compose(new SeveralTensorsSibling()));

        // Automatic properties are stored, and those of a built-in record.
        Assert.All(warehouse.GetLocalTypeDefByType(typeof(SeveralTensorsPlain)).Properties, x => Assert.True(x.StoresValue));
        Assert.All(((TruTypeDef)Tru.FromType(typeof(QuantizedTensor), warehouse)).TypeDef.Properties, x => Assert.True(x.StoresValue));
    }

    [Fact]
    public void AComposerOfTheApplication_MayUseTheComposersOfContainers()
    {
        // One scratch tensor composed twice through the public table, as bytes.
        Codec.Composers[typeof(SeveralTensorsScratchList)] = (_, warehouse, connection) =>
        {
            var scratch = new Tensor<int>(400);
            var parts = new Tdu[2];

            for (var i = 0; i < 2; i++)
            {
                scratch.Span.Fill(i + 1);
                parts[i] = Codec.Composers[typeof(object[])](new object[] { scratch }, warehouse, connection);
            }

            var content = parts[0].Composed.Concat(parts[1].Composed).ToArray();
            return new Tdu(TduIdentifier.List, content, (ulong)content.Length, null, null);
        };

        // One that has nothing to say.
        Codec.Composers[typeof(SeveralTensorsTests)] = (_, _, _) => default;

        try
        {
            var states = Enumerable.Range(1, 2).Select(i =>
            {
                var t = new Tensor<int>(400);
                t.Span.Fill(i);
                return (object)new object[] { t };
            }).ToArray();

            AssertSame(Compose(states), Compose(new SeveralTensorsScratchList()));
            AssertSame(Compose(new object[] { states }), Compose(new object[] { new SeveralTensorsScratchList() }));

            // default(Tdu) is refused, not left out.
            Assert.Throws<ArgumentNullException>(() => Compose(new object[] { 1, this, 2 }));
        }
        finally
        {
            Codec.Composers.Remove(typeof(SeveralTensorsScratchList));
            Codec.Composers.Remove(typeof(SeveralTensorsTests));
        }
    }

    [Fact]
    public void TheElementsAreThoseOfTheCall_WhateverHappensToTheTensorAfterwards()
    {
        var t = Floats(1000);
        var before = ElementsOf(t);
        var values = new Func<byte[]>[]
        {
            () => Compose(new object[] { t }),
            () => DataSerializer.TensorComposer(t, warehouse, null!).Composed,
            () => Leases.ComposeCallRequest(new object[] { 1u }, new object[] { t }, new CallComposeOptions { Warehouse = warehouse }).Value,
        };

        // A public composer too gives a Tdu that holds the elements, not the tensor.
        var tdus = new[]
        {
            DataSerializer.TensorComposer(t, warehouse, null!),
            DataSerializer.ListComposer(new object[] { t }, warehouse, null!),
            DataSerializer.TypedListComposer(new[] { t }, typeof(Tensor<float>), warehouse, null!),
            DataSerializer.TupleComposer((t, 1), warehouse, null!),
            DataSerializer.RecordComposer(new SeveralTensorsRecord { Free = t }, warehouse, null!),
            DataSerializer.RecordListComposer(new IRecord[] { new SeveralTensorsRecord { Free = t } }, warehouse, null!),
            DataSerializer.MapComposer(MapOf<object, object>((1, t)), warehouse, null!),
            DataSerializer.TypedMapComposer(MapOf<int, object>((1, t)), typeof(int), typeof(object), warehouse, null!),
            DataSerializer.TypedDictionaryComposer(new Dictionary<string, object> { ["a"] = t }, typeof(string), typeof(object), warehouse, null!),
            DataSerializer.PropertyValueArrayComposer(new[] { new PropertyValue(t, 1, null) }, warehouse, null!),
            DataSerializer.RaggedComposer(new RaggedTensor<float>(new[] { 1, RaggedTensor.RaggedSize }, new[] { new uint[] { 0, 1000 } }, t), warehouse, null!),
        };
        var composed = values.Select(x => x()).ToArray();

        t.Span.Fill(float.NaN);

        foreach (var bytes in composed.Concat(tdus.Select(x => x.Composed)))
            Assert.True(bytes.AsSpan().IndexOf(before) > 0);
    }

    [Fact]
    public void ADeferredTduReadsAsAnyOther()
    {
        var t = Floats(1000);
        var tdu = Codec.ComposeInternal(t, warehouse, null!);
        var offset = tdu.ContentOffset;
        var length = tdu.Composed.Length;

        Assert.Equal(TduClass.Typed, tdu.Class);
        Assert.Equal(TduIdentifier.Typed, tdu.Identifier);
        Assert.Equal((uint)(length - 4000), offset);
        Assert.Equal(ElementsOf(t), tdu.Composed[(int)offset..]);
        Assert.Same(tdu.Composed, tdu.Composed);
    }

    // ---- limits and cost ---------------------------------------------------------------------

    [Fact]
    public void AValueThePeerRefuses_AllocatesNoBuffer()
    {
        var connection = new EpConnection();
        connection.Session.RemoteHeaders.MaximumPacketSize = 1 << 20;

        var value = new SeveralTensorsRecord { Free = Floats(1 << 20), Any = new object[] { Floats(1 << 20) } };
        var call = new CallComposeOptions { Warehouse = warehouse, Connection = connection };

        Assert.Throws<RemoteParserLimitException>(() => Compose(value, connection));

        var before = GC.GetAllocatedBytesForCurrentThread();
        var error = Assert.Throws<RemoteParserLimitException>(() => Compose(value, connection));
        Assert.Throws<RemoteParserLimitException>(() => Leases.ComposeCallRequest(new object[] { 1u }, new object[] { value }, call));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 200_000);

        // The size in the message is the size that would have been sent.
        Assert.Contains(ReferenceComposer.Compose(value, warehouse).Length.ToString(), error.Message);

        // The limit is inclusive.
        var fits = new object[] { Bytes(5000) };
        connection.Session.RemoteHeaders.MaximumPacketSize = (uint)Compose(fits).Length;
        Assert.NotNull(Compose(fits, connection));
        connection.Session.RemoteHeaders.MaximumPacketSize--;
        Assert.Throws<RemoteParserLimitException>(() => Compose(fits, connection));
    }

    [Fact]
    public void AValueTooLargeForOneArray_IsRefusedClearly()
    {
        // 2.4 GB on the wire, over a 400 MB array.
        var big = new Tensor<byte>(new byte[400_000_000], 400_000_000);
        Assert.Throws<ArgumentOutOfRangeException>(() => Compose(new object[] { big, big, big, big, big, big }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Compose(((big, big, big), (big, big, big))));
        Assert.Throws<ArgumentOutOfRangeException>(() => Leases.ComposeCallRequest(new object[] { 1u },
            new object[] { big, big, big, big, big, big }, new CallComposeOptions { Warehouse = warehouse }));
    }

    static long Allocated(Action action)
    {
        action();
        action();
        var before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [Fact]
    public void ManyTensors_AllocateLittleMoreThanTheirBytes()
    {
        var tensors = Enumerable.Range(0, 1000).Select(_ => Floats(768)).ToArray();
        const double Elements = 1000 * 768 * 4;

        var values = new (string, Func<byte[]>)[]
        {
            ("array", () => Compose(tensors)),
            ("list", () => Compose(tensors.Cast<object>().ToList())),
            ("jagged", () => Compose(tensors.Chunk(100).ToArray())),
            ("call", () => Leases.ComposeCallRequest(new object[] { 1u }, new object[] { tensors }, new CallComposeOptions { Warehouse = warehouse }).Value),
        };

        foreach (var (name, compose) in values)
            Assert.True(Allocated(() => compose()) < 1.3 * Elements, name);
    }

    [Fact]
    public void ThreeTensors_AllocateLittleMoreThanTheirBytes()
    {
        var (ids, mask, pixels) = (Of(TruIdentifier.Int64, 8, 128), Of(TruIdentifier.Int64, 8, 128), Floats(8, 3, 224, 224));
        var total = ids.ByteLength + mask.ByteLength + pixels.ByteLength;
        var options = new CallComposeOptions { Warehouse = warehouse };

        var values = new (string, Func<byte[]>)[]
        {
            ("tuple", () => Compose(((Tensor<long>)ids, (Tensor<long>)mask, pixels))),
            ("map", () => Compose(MapOf<string, object>(("a", ids), ("b", mask), ("c", pixels)))),
            ("record", () => Compose(new SeveralTensorsRecord { Free = pixels, Any = new object[] { ids, mask } })),
            ("arguments", () => Leases.ComposeCallRequest(new object[] { 1u }, new object[] { ids, mask, pixels }, options).Value),
            ("leased", () => Leases.ComposeCallRequest(new object[] { 1u }, new object[]
            {
                new LeasedTuple(new[] { TruTensor.ForValue(ids), TruTensor.ForValue(mask), TruTensor.ForValue(pixels) },
                    ids, new LeaseRef(2, TensorHead.Of(mask)), pixels),
            }, options).Value),
        };

        foreach (var (name, compose) in values)
            Assert.True(Allocated(() => compose()) < 1.05 * total, name);
    }
}
