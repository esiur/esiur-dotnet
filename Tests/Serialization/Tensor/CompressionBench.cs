using System.Diagnostics;
using System.IO.Compression;

namespace Esiur.Tests.Tensor;

/// <summary>
/// What a codec on the chunks of a large tensor would gain (docs/tensor-compression.md): raw
/// deflate, with and without a byte shuffle, on the files of <c>compression_data.py</c>.
/// </summary>
public static class CompressionBench
{
    /// <summary>The default TensorChunkSize: each chunk is compressed on its own.</summary>
    const int Chunk = 1 << 20;

    const double Slow = 100e6 / 8, Fast = 1e9 / 8;

    public static void Run(string folder)
    {
        Console.WriteLine("| Case | Codec | Size | Compress | Decompress | 100 Mbit | 1 Gbit | 100 Mbit, overlapped |");
        Console.WriteLine("|---|---|---:|---:|---:|---:|---:|---:|");

        foreach (var path in Directory.GetFiles(folder, "*.bin").Order(StringComparer.Ordinal))
        {
            var parts = Path.GetFileName(path).Split('.');
            var (name, element) = (parts[0], int.Parse(parts[1]));
            var data = File.ReadAllBytes(path);
            var chunks = data.Chunk(Chunk).ToArray();

            foreach (var shuffle in element > 1 ? new[] { false, true } : new[] { false })
                foreach (var level in new[] { CompressionLevel.Fastest, CompressionLevel.Optimal })
                    Measure(name, data.Length, chunks, shuffle ? element : 1, level);

            // The elements that are not zero, each with its UInt32 index: a COO record.
            var nonzero = data.Chunk(element).Count(e => e.Any(b => b != 0));
            Console.WriteLine($"| {name} | COO | {nonzero * (4.0 + element) / data.Length:P1} | | | | | |");
        }
    }

    static void Measure(string name, int total, byte[][] chunks, int element, CompressionLevel level)
    {
        var packed = chunks.Select(c => Compress(c, element, level)).ToArray();
        for (var i = 0; i < chunks.Length; i++)
            if (!Decompress(packed[i], chunks[i].Length, element).AsSpan().SequenceEqual(chunks[i]))
                throw new InvalidOperationException($"{name}: the round trip changed the bytes.");

        var compress = Seconds(() => { foreach (var c in chunks) Compress(c, element, level); });
        var decompress = Seconds(() =>
        {
            for (var i = 0; i < chunks.Length; i++)
                Decompress(packed[i], chunks[i].Length, element);
        });

        double size = packed.Sum(p => p.Length);
        // One chunk after another: nothing overlaps, so this is the least a load gains.
        double Gain(double rate) => total / rate / (compress + size / rate + decompress);
        // Chunks in flight keep every stage busy: the slowest one decides.
        var overlapped = total / Slow / Math.Max(size / Slow, Math.Max(compress, decompress));
        var codec = (element > 1 ? "shuffle + " : "") + "deflate " + level.ToString().ToLowerInvariant();

        Console.WriteLine($"| {name} | {codec} | {size / total:P1} | {total / 1e6 / compress:N0} MB/s | " +
            $"{total / 1e6 / decompress:N0} MB/s | {Gain(Slow):F2}x | {Gain(Fast):F2}x | {overlapped:F2}x |");
    }

    static byte[] Compress(byte[] chunk, int element, CompressionLevel level)
    {
        var output = new MemoryStream(chunk.Length / 2);
        using (var deflate = new DeflateStream(output, level, true))
            deflate.Write(element > 1 ? Shuffle(chunk, element) : chunk);
        return output.ToArray();
    }

    static byte[] Decompress(byte[] packed, int length, int element)
    {
        var bytes = new byte[length];
        using var deflate = new DeflateStream(new MemoryStream(packed), CompressionMode.Decompress);
        deflate.ReadExactly(bytes);
        return element > 1 ? Unshuffle(bytes, element) : bytes;
    }

    /// <summary>The first byte of every element, then the second of every one, and so on.</summary>
    static byte[] Shuffle(byte[] source, int element)
    {
        var target = new byte[source.Length];
        var count = source.Length / element;
        for (var b = 0; b < element; b++)
            for (int i = 0, from = b, to = b * count; i < count; i++, from += element)
                target[to + i] = source[from];
        return target;
    }

    static byte[] Unshuffle(byte[] source, int element)
    {
        var target = new byte[source.Length];
        var count = source.Length / element;
        for (var b = 0; b < element; b++)
            for (int i = 0, to = b, from = b * count; i < count; i++, to += element)
                target[to] = source[from + i];
        return target;
    }

    /// <summary>The median of seven runs after two to warm up.</summary>
    static double Seconds(Action action)
    {
        action();
        action();
        var runs = new double[7];
        for (var i = 0; i < runs.Length; i++)
        {
            var watch = Stopwatch.StartNew();
            action();
            runs[i] = watch.Elapsed.TotalSeconds;
        }
        Array.Sort(runs);
        return runs[3];
    }
}
