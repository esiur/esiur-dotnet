using Esiur.Data;
using Esiur.Resource;
using Esiur.Tests.Tensor;
using MessagePack;
using ProtoBuf;
using System.Runtime.InteropServices;

// Benchmark for docs/tensor-type.md. It measures how a block of Float32 values travels:
// bytes on the wire, and time and allocation to compose and to parse.
//
//   dotnet run -c Release --project Tests/Serialization/Tensor
//
// "raw copy" is the floor: one block copy into a new array, with no framing at all.

//   dotnet run -c Release --project Tests/Serialization/Tensor -- compression <folder>
// measures the codecs of docs/tensor-compression.md instead, on the files compression_data.py wrote.
if (args is ["compression", var folder])
{
    CompressionBench.Run(folder);
    return;
}

var warehouse = new Warehouse();

// The 3.2 typed list counts elements against MaximumCollectionItems (65,536 by default) and
// would refuse the larger workloads. The limits are lifted so the baseline can be measured.
warehouse.Configuration.Parser.MaximumCollectionItems = 0;
warehouse.Configuration.Parser.MaximumAllocationSize = 0;
warehouse.Configuration.Parser.MaximumPacketSize = 0;

MessagePackSerializer.DefaultOptions = MessagePackSerializerOptions.Standard
    .WithCompression(MessagePackCompression.None);

var codecs = new List<FloatCodec>
{
    new("raw copy",
        values =>
        {
            var bytes = new byte[values.Length * sizeof(float)];
            MemoryMarshal.AsBytes(values.AsSpan()).CopyTo(bytes);
            return bytes;
        },
        bytes =>
        {
            var values = new float[bytes.Length / sizeof(float)];
            bytes.AsSpan().CopyTo(MemoryMarshal.AsBytes(values.AsSpan()));
            return values;
        }),

    new("Esiur float list",
        values => Codec.Compose(values, warehouse, null),
        bytes => Codec.ParseSync(bytes, 0, warehouse).Item2),

    new("MessagePack",
        values => MessagePackSerializer.Serialize(values),
        bytes => MessagePackSerializer.Deserialize<float[]>(bytes)),

    new("protobuf-net (packed)",
        values =>
        {
            using var stream = new MemoryStream();
            Serializer.Serialize(stream, new FloatMessage { Values = values });
            return stream.ToArray();
        },
        bytes => Serializer.Deserialize<FloatMessage>(new ReadOnlyMemory<byte>(bytes)).Values!),
};

TensorCodecs.Add(codecs, warehouse);

// "several" alone runs the several-tensors cases.
if (args.Contains("several"))
{
    SeveralBench.Run(warehouse);
    return;
}

var workloads = new (string Name, int Count)[]
{
    ("one embedding, 768", 768),
    ("batch of 1,000 embeddings", 768_000),
    ("4 MiB of Float32", 1_048_576),
};

var random = new Random(20261205);

foreach (var (name, count) in workloads)
{
    var values = new float[count];
    for (var i = 0; i < count; i++)
        values[i] = (float)(random.NextDouble() * 2 - 1);

    Console.WriteLine();
    Console.WriteLine($"### {name} ({Bench.Bytes(count * sizeof(float))} of elements)");
    Console.WriteLine();
    Console.WriteLine("| Codec | Bytes | Compose | Compose alloc | Parse | Parse alloc | Parse vs raw |");
    Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|");

    double rawParse = 0;

    foreach (var codec in codecs)
    {
        byte[] bytes;
        try
        {
            bytes = codec.Compose(values);
            var back = codec.Parse(bytes);
            if (!codec.Verify(values, back))
                throw new InvalidOperationException("round trip changed the values");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"| {codec.Name} | failed: {ex.GetType().Name}: {ex.Message} | | | | | |");
            continue;
        }

        var compose = Bench.Measure(() => codec.Compose(values));
        var parse = Bench.Measure(() => codec.Parse(bytes));

        if (codec.Name == "raw copy")
            rawParse = parse.Nanoseconds;

        var ratio = rawParse > 0 ? $"{parse.Nanoseconds / rawParse:F1}x" : "";

        Console.WriteLine(
            $"| {codec.Name} | {bytes.Length:N0} | {Bench.Time(compose.Nanoseconds)} | " +
            $"{Bench.Bytes(compose.AllocatedBytes)} | {Bench.Time(parse.Nanoseconds)} | " +
            $"{Bench.Bytes(parse.AllocatedBytes)} | {ratio} |");
    }
}

TensorCodecs.RunExtra(warehouse);
RaggedBench.Run(warehouse);
SeveralBench.Run(warehouse);
await RegionBench.RunAsync();

/// <summary>A way to carry a block of Float32 values.</summary>
public sealed class FloatCodec
{
    public string Name { get; }
    public Func<float[], byte[]> Compose { get; }
    public Func<byte[], object> Parse { get; }
    public Func<float[], object, bool> Verify { get; }

    public FloatCodec(
        string name,
        Func<float[], byte[]> compose,
        Func<byte[], object> parse,
        Func<float[], object, bool>? verify = null)
    {
        Name = name;
        Compose = compose;
        Parse = parse;
        Verify = verify ?? ((expected, actual) =>
            actual is float[] array && array.AsSpan().SequenceEqual(expected));
    }
}

[ProtoContract]
public sealed class FloatMessage
{
    [ProtoMember(1, IsPacked = true)]
    public float[]? Values { get; set; }
}
