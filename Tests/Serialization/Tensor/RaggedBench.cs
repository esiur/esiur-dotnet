using Esiur.Data;
using Esiur.Resource;
using System.Runtime.InteropServices;

namespace Esiur.Tests.Tensor;

/// <summary>
/// The token-batch case of docs/tensor-ragged.md ("Benchmark"): a batch of sequences of different
/// length as one ragged value, against the padded tensor and the mask or lengths a caller sends
/// today.
/// </summary>
public static class RaggedBench
{
    const int Sequences = 32, MaximumLength = 512, Width = 768;

    public static void Run(Warehouse warehouse)
    {
        // Lengths uniform from 1 to 512, from a fixed seed.
        var random = new Random(20261209);
        var lengths = new int[Sequences];
        var offsets = new uint[Sequences + 1];
        for (var i = 0; i < Sequences; i++)
        {
            lengths[i] = random.Next(1, MaximumLength + 1);
            offsets[i + 1] = offsets[i] + (uint)lengths[i];
        }

        var tokens = (int)offsets[Sequences];

        Console.WriteLine();
        Console.WriteLine($"### A token batch: {Sequences} sequences, {tokens:N0} tokens (mean length {tokens / (double)Sequences:F1}, padded to {MaximumLength})");
        Console.WriteLine();
        Console.WriteLine("Times are the median of five timed rounds; \"raw copy\" copies the same element bytes into a new array.");
        Console.WriteLine();
        Console.WriteLine("| Workload | Form | Bytes | Compose | Compose alloc | Parse | Parse alloc | Raw copy | Parse vs raw |");
        Console.WriteLine("|---|---|---:|---:|---:|---:|---:|---:|---:|");

        // Token ids: a deterministic id per position, 0 in the padding.
        var ids = new int[tokens];
        var paddedIds = new int[Sequences * MaximumLength];
        var mask = new bool[Sequences * MaximumLength];
        for (int s = 0, at = 0; s < Sequences; s++)
            for (var t = 0; t < lengths[s]; t++, at++)
            {
                var id = random.Next(1, 50_000);
                ids[at] = id;
                paddedIds[s * MaximumLength + t] = id;
                mask[s * MaximumLength + t] = true;
            }

        var lengthTensor = new Tensor<int>(lengths, Sequences);
        var raggedIds = new RaggedTensor<int>(new[] { Sequences, RaggedTensor.RaggedSize },
            new[] { offsets }, new Tensor<int>(ids, tokens));
        var paddedIdTensor = new Tensor<int>(paddedIds, Sequences, MaximumLength);
        var maskTensor = new Tensor<bool>(mask, Sequences, MaximumLength);

        Row("Int32 token ids", "Ragged<Int32>[32,~]", raggedIds);
        Row("Int32 token ids", "Tensor<Int32>[32,512] + Tensor<Bool>[32,512] mask", paddedIdTensor, maskTensor);
        Row("Int32 token ids", "Tensor<Int32>[32,512] + Tensor<Int32>[32] lengths", paddedIdTensor, lengthTensor);

        // Embeddings: the same lengths, 768 Float32 per token, 0 in the padding.
        var embeddings = new float[(long)tokens * Width];
        var paddedEmbeddings = new float[Sequences * MaximumLength * Width];
        for (int s = 0, at = 0; s < Sequences; s++)
            for (var t = 0; t < lengths[s]; t++, at++)
                for (var c = 0; c < Width; c++)
                {
                    var v = (float)(random.NextDouble() * 2 - 1);
                    embeddings[at * Width + c] = v;
                    paddedEmbeddings[(s * MaximumLength + t) * Width + c] = v;
                }

        var raggedEmbeddings = new RaggedTensor<float>(new[] { Sequences, RaggedTensor.RaggedSize, Width },
            new[] { offsets }, new Tensor<float>(embeddings, tokens, Width));
        var paddedEmbeddingTensor = new Tensor<float>(paddedEmbeddings, Sequences, MaximumLength, Width);

        Row("Float32 embeddings", "Ragged<Float32>[32,~,768]", raggedEmbeddings);
        Row("Float32 embeddings", "Tensor<Float32>[32,512,768] + Tensor<Int32>[32] lengths", paddedEmbeddingTensor, lengthTensor);

        void Row(string workload, string form, params object[] values)
        {
            // Each value goes as its own argument or property, as a caller sends two tensors today.
            var composed = values.Select(v => Codec.Compose(v, warehouse, null)).ToArray();

            for (var i = 0; i < values.Length; i++)
            {
                var back = Codec.ParseSync(composed[i], 0, warehouse).Item2;
                if (!Same(values[i], back))
                    throw new InvalidOperationException($"{form}: the round trip changed value {i}.");
            }

            var bytes = composed.Sum(c => (long)c.Length);
            var elementBytes = values.Sum(ElementBytes);

            var compose = Bench.Measure(() =>
            {
                foreach (var v in values)
                    Codec.Compose(v, warehouse, null);
            });

            var parse = Bench.Measure(() =>
            {
                foreach (var c in composed)
                    Codec.ParseSync(c, 0, warehouse);
            });

            var source = new byte[elementBytes];
            var raw = Bench.Measure(() =>
            {
                var copy = new byte[elementBytes];
                source.AsSpan().CopyTo(copy);
            });

            Console.WriteLine(
                $"| {workload} | {form} | {bytes:N0} | {Bench.Time(compose.MedianNanoseconds)} | " +
                $"{Bench.Bytes(compose.AllocatedBytes)} | {Bench.Time(parse.MedianNanoseconds)} | " +
                $"{Bench.Bytes(parse.AllocatedBytes)} | {Bench.Time(raw.MedianNanoseconds)} | " +
                $"{parse.MedianNanoseconds / raw.MedianNanoseconds:F2}x |");
        }
    }

    static long ElementBytes(object value) => value switch
    {
        RaggedTensor r => r.ContentLength,
        Esiur.Data.Tensor t => t.ByteLength,
        _ => throw new ArgumentException(value.GetType().Name),
    };

    static bool Same(object expected, object actual) => (expected, actual) switch
    {
        (RaggedTensor<int> a, RaggedTensor<int> b) =>
            a.Values.Span.SequenceEqual(b.Values.Span) && SameOffsets(a, b),
        (RaggedTensor<float> a, RaggedTensor<float> b) =>
            MemoryMarshal.AsBytes(a.Values.Span).SequenceEqual(MemoryMarshal.AsBytes(b.Values.Span)) && SameOffsets(a, b),
        (Tensor<int> a, Tensor<int> b) => a.Span.SequenceEqual(b.Span) && a.ShapeArray.SequenceEqual(b.ShapeArray),
        (Tensor<bool> a, Tensor<bool> b) => a.Span.SequenceEqual(b.Span) && a.ShapeArray.SequenceEqual(b.ShapeArray),
        (Tensor<float> a, Tensor<float> b) =>
            MemoryMarshal.AsBytes(a.Span).SequenceEqual(MemoryMarshal.AsBytes(b.Span)) && a.ShapeArray.SequenceEqual(b.ShapeArray),
        _ => false,
    };

    static bool SameOffsets(RaggedTensor a, RaggedTensor b) =>
        a.Shape.SequenceEqual(b.Shape) && a.Offsets.Length == b.Offsets.Length &&
        a.Offsets.Zip(b.Offsets).All(p => p.First.AsSpan().SequenceEqual(p.Second));
}
