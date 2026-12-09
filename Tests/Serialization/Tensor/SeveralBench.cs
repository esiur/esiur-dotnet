using Esiur.Data;
using Esiur.Resource;
using System.Collections;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Esiur.Tests.Tensor;

/// <summary>What a typical model takes: two small integer tensors and one large float one.</summary>
[Export]
public class ModelInput : IRecord
{
    public Tensor<long>? InputIds { get; set; }
    public Tensor<long>? AttentionMask { get; set; }
    public Tensor<float>? PixelValues { get; set; }
}

[Export]
public class SmallFields : IRecord
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public double Score { get; set; }
    public bool Active { get; set; }
    public int[]? Tags { get; set; }
}

/// <summary>
/// Several tensors in one value (docs/tensor-type.md, "Several tensors in one call"): what it costs
/// to compose them, against one block copy of the same element bytes into a new array, and the
/// containers without tensors beside them.
/// </summary>
public static class SeveralBench
{
    public static void Run(Warehouse warehouse)
    {
        Console.WriteLine();
        Console.WriteLine("### Several tensors in one value");
        Console.WriteLine();
        Console.WriteLine("Best of five rounds; \"raw\" copies the same element bytes into one new array.");
        Console.WriteLine();
        Console.WriteLine("| Value | Elements | Compose | Compose alloc | Raw | Compose vs raw | Alloc vs elements |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|");

        Three("model input", Fill(new Tensor<long>(8, 128)), Fill(new Tensor<long>(8, 128)), Fill(new Tensor<float>(8, 3, 224, 224)));
        Three("3 small", Fill(new Tensor<long>(384)), Fill(new Tensor<long>(384)), Fill(new Tensor<float>(768)));

        var embeddings = Enumerable.Range(0, 1000).Select(_ => Fill(new Tensor<float>(768))).ToArray();
        Row("1,000 Tensor[768], Tensor<float>[]", embeddings, embeddings);
        Row("1,000 Tensor[768], List<object>", embeddings.Cast<object>().ToList(), embeddings);
        Row("Tensor<float>[10][100] of Tensor[768]", embeddings.Chunk(100).ToArray(), embeddings);

        Console.WriteLine();
        Console.WriteLine("| Value without tensors | Bytes | Compose | Compose alloc |");
        Console.WriteLine("|---|---:|---:|---:|");

        Plain("10,000 ints, List<object>", Enumerable.Range(0, 10_000).Select(i => (object)(i * 7)).ToList());
        Plain("10,000 strings, string[]", Enumerable.Range(0, 10_000).Select(i => "name " + i).ToArray());
        Plain("10,000 strings, List<object>", Enumerable.Range(0, 10_000).Select(i => (object)("name " + i)).ToList());
        Plain("a record of small fields", new SmallFields { Id = 70_000, Name = "Ada", Score = 0.1, Active = true, Tags = new[] { 1, 2, 3 } });
        Plain("Map<string, int>, 100", Map(Enumerable.Range(0, 100).Select(i => ("key " + i, i * 1000))));
        Plain("(int, string, double)", (70_000, "Ada", 0.1));

        void Three(string name, Tensor<long> ids, Tensor<long> mask, Tensor<float> pixels)
        {
            var all = new Esiur.Data.Tensor[] { ids, mask, pixels };

            Row(name + ", record", new ModelInput { InputIds = ids, AttentionMask = mask, PixelValues = pixels }, all);
            Row(name + ", tuple", (ids, mask, pixels), all);
            Row(name + ", Map<string, object>", Map(("input_ids", (object)ids), ("attention_mask", mask), ("pixel_values", pixels)), all);

            var target = new object[] { 70_000u, (byte)3 };
            var options = new CallComposeOptions { Warehouse = warehouse };
            Measure(name + ", 3 arguments of a call", () => Leases.ComposeCallRequest(target, new object[] { ids, mask, pixels }, options).Value, all);

            var record = new object[] { new ModelInput { InputIds = ids, AttentionMask = mask, PixelValues = pixels } };
            Measure(name + ", record argument of a call", () => Leases.ComposeCallRequest(target, record, options).Value, all);
        }

        void Row(string name, object value, Esiur.Data.Tensor[] tensors)
            => Measure(name, () => Codec.Compose(value, warehouse, null), tensors);

        void Measure(string name, Func<byte[]> compose, Esiur.Data.Tensor[] tensors)
        {
            var back = new List<Esiur.Data.Tensor>();
            Collect(Codec.ParseSync(compose(), 0, warehouse).Item2, back);

            // The fields of a record travel in the order of their names.
            var expected = tensors.Select(Elements).Select(Convert.ToHexString).OrderBy(x => x, StringComparer.Ordinal);
            if (!expected.SequenceEqual(back.Select(Elements).Select(Convert.ToHexString).OrderBy(x => x, StringComparer.Ordinal)))
                throw new InvalidOperationException($"{name}: the round trip changed the values.");

            var blocks = tensors.Select(Elements).ToArray();
            var total = blocks.Sum(x => x.Length);

            var measured = Bench.Measure(() => compose());
            var raw = Bench.Measure(() =>
            {
                var copy = new byte[total];
                var at = 0;
                foreach (var block in blocks)
                {
                    block.AsSpan().CopyTo(copy.AsSpan(at));
                    at += block.Length;
                }
            });

            Console.WriteLine(
                $"| {name} | {Bench.Bytes(total)} | {Bench.Time(measured.Nanoseconds)} | {Bench.Bytes(measured.AllocatedBytes)} | " +
                $"{Bench.Time(raw.Nanoseconds)} | {measured.Nanoseconds / raw.Nanoseconds:F2}x | {measured.AllocatedBytes / total:F2}x |");
        }

        void Plain(string name, object value)
        {
            var bytes = Codec.Compose(value, warehouse, null);
            var measured = Bench.Measure(() => Codec.Compose(value, warehouse, null));
            Console.WriteLine($"| {name} | {bytes.Length:N0} | {Bench.Time(measured.Nanoseconds)} | {Bench.Bytes(measured.AllocatedBytes)} |");
        }
    }

    static Map<K, V> Map<K, V>(params (K Key, V Value)[] items) where K : notnull
        => Map((IEnumerable<(K, V)>)items);

    static Map<K, V> Map<K, V>(IEnumerable<(K Key, V Value)> items) where K : notnull
    {
        var map = new Map<K, V>();
        foreach (var (key, value) in items)
            map[key] = value;
        return map;
    }

    static int seed;

    static Tensor<T> Fill<T>(Tensor<T> tensor) where T : unmanaged
    {
        new Random(++seed).NextBytes(MemoryMarshal.AsBytes(tensor.Span));
        return tensor;
    }

    static byte[] Elements(Esiur.Data.Tensor tensor)
    {
        var bytes = new byte[tensor.ByteLength];
        tensor.CopyBytesTo(bytes);
        return bytes;
    }

    static void Collect(object? value, List<Esiur.Data.Tensor> into)
    {
        switch (value)
        {
            case Esiur.Data.Tensor tensor:
                into.Add(tensor);
                break;
            case ModelInput input:
                Collect(new object?[] { input.InputIds, input.AttentionMask, input.PixelValues }, into);
                break;
            case ITuple tuple:
                for (var i = 0; i < tuple.Length; i++)
                    Collect(tuple[i], into);
                break;
            case IDictionary map:
                Collect(map.Values, into);
                break;
            case string:
                break;
            case IEnumerable items:
                foreach (var item in items)
                    Collect(item, into);
                break;
        }
    }
}
