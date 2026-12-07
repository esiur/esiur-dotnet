using Esiur.Data;
using Esiur.Resource;
using System.Runtime.InteropServices;

namespace Esiur.Tests.Tensor;

/// <summary>
/// The codecs and workloads that need the tensor type (docs/tensor-type.md).
/// </summary>
public static class TensorCodecs
{
    public static void Add(List<FloatCodec> codecs, Warehouse warehouse)
    {
        codecs.Add(new FloatCodec(
            "Esiur tensor",
            values => Codec.Compose(new Tensor<float>(values, values.Length), warehouse, null),
            bytes => Codec.ParseSync(bytes, 0, warehouse).Item2,
            (expected, actual) => actual is Tensor<float> tensor && tensor.Span.SequenceEqual(expected)));
    }

    /// <summary>
    /// Checks the two targets of the specification, then measures the shapes a float list
    /// cannot express.
    /// </summary>
    public static void RunExtra(Warehouse warehouse)
    {
        Console.WriteLine();
        Console.WriteLine("### Targets");
        Console.WriteLine();
        Console.WriteLine("Parse within 2x of a raw copy, and no allocation beyond the elements and a fixed overhead.");
        Console.WriteLine();
        Console.WriteLine("| Workload | Codec | Parse vs raw | Parse alloc over elements | Compose alloc over elements | Result |");
        Console.WriteLine("|---|---|---:|---:|---:|---|");

        var random = new Random(20261205);

        foreach (var count in new[] { 768, 768_000, 1_048_576 })
        {
            var values = new float[count];
            for (var i = 0; i < count; i++)
                values[i] = (float)(random.NextDouble() * 2 - 1);

            var elementBytes = (long)count * sizeof(float);
            var rawBytes = new byte[elementBytes];
            MemoryMarshal.AsBytes(values.AsSpan()).CopyTo(rawBytes);

            var raw = Bench.Measure(() =>
            {
                var copy = new float[count];
                rawBytes.AsSpan().CopyTo(MemoryMarshal.AsBytes(copy.AsSpan()));
            });

            Report("tensor", Codec.Compose(new Tensor<float>(values, count), warehouse, null),
                () => Codec.Compose(new Tensor<float>(values, count), warehouse, null));
            Report("float list", Codec.Compose(values, warehouse, null),
                () => Codec.Compose(values, warehouse, null));

            void Report(string name, byte[] bytes, Action compose)
            {
                var parse = Bench.Measure(() => Codec.ParseSync(bytes, 0, warehouse));
                var composed = Bench.Measure(compose);
                var ratio = parse.Nanoseconds / raw.Nanoseconds;
                var parseOverhead = parse.AllocatedBytes - elementBytes;
                var composeOverhead = composed.AllocatedBytes - elementBytes;

                // The overhead is the tensor object, its shape, the descriptor and the boxes the
                // parser returns: a few hundred bytes whatever the element count. The runtime's
                // accounting of multi-megabyte arrays varies by a few hundred bytes between runs,
                // so the bound allows a thousandth of the elements on top; an allocation per
                // element would be a thousand times that.
                var bound = 1024 + elementBytes / 1000;
                var pass = ratio <= 2.0 && parseOverhead <= bound && composeOverhead <= bound;

                Console.WriteLine(
                    $"| {count:N0} Float32 | {name} | {ratio:F2}x | {parseOverhead:N0} B | " +
                    $"{composeOverhead:N0} B | {(pass ? "pass" : "FAIL")} |");
            }
        }

        Console.WriteLine();
        Console.WriteLine("### A batch of 1,000 embeddings of 768 Float32");
        Console.WriteLine();
        Console.WriteLine("| Form | Bytes | Compose | Compose alloc | Parse | Parse alloc |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|");

        const int rows = 1000, columns = 768;
        var batch = new float[rows * columns];
        for (var i = 0; i < batch.Length; i++)
            batch[i] = (float)(random.NextDouble() * 2 - 1);

        var matrix = new Tensor<float>(batch, rows, columns);

        var vectors = new Tensor<float>[rows];
        var arrays = new float[rows][];
        for (var r = 0; r < rows; r++)
        {
            arrays[r] = batch.AsSpan(r * columns, columns).ToArray();
            vectors[r] = new Tensor<float>(arrays[r], columns);
        }

        Row("one Tensor[1000,768]", matrix);
        Row("list of 1,000 Tensor[768]", vectors);
        Row("list of 1,000 float lists", arrays);

        void Row(string name, object value)
        {
            var bytes = Codec.Compose(value, warehouse, null);
            var compose = Bench.Measure(() => Codec.Compose(value, warehouse, null));
            var parse = Bench.Measure(() => Codec.ParseSync(bytes, 0, warehouse));

            Console.WriteLine(
                $"| {name} | {bytes.Length:N0} | {Bench.Time(compose.Nanoseconds)} | " +
                $"{Bench.Bytes(compose.AllocatedBytes)} | {Bench.Time(parse.Nanoseconds)} | " +
                $"{Bench.Bytes(parse.AllocatedBytes)} |");
        }
    }
}
