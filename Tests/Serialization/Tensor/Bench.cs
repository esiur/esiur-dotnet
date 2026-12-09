using System.Diagnostics;

namespace Esiur.Tests.Tensor;

/// <summary>
/// One measured operation: time and allocation per call in the best of five rounds, and the time per
/// call in the median round.
/// </summary>
public readonly record struct Measurement(double Nanoseconds, double AllocatedBytes, double MedianNanoseconds);

public static class Bench
{
    /// <summary>
    /// Runs <paramref name="action"/> until about <paramref name="budgetMs"/> has elapsed and reports
    /// the best of five rounds, so a GC pause or a context switch in one round does not decide the
    /// result.
    /// </summary>
    public static Measurement Measure(Action action, int budgetMs = 300)
    {
        // Warm up: let the JIT reach its final tier before anything is timed.
        var warm = Stopwatch.StartNew();
        var warmCalls = 0;
        while (warm.ElapsedMilliseconds < 150 || warmCalls < 30)
        {
            action();
            warmCalls++;
        }

        var perCall = Math.Max(warm.Elapsed.TotalMilliseconds / warmCalls, 0.0001);
        var calls = (int)Math.Max(3, Math.Min(2_000_000, budgetMs / 5.0 / perCall));

        var best = double.MaxValue;
        double allocated = 0;
        var rounds = new double[5];

        for (var round = 0; round < 5; round++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            var before = GC.GetAllocatedBytesForCurrentThread();
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < calls; i++)
                action();
            watch.Stop();
            var after = GC.GetAllocatedBytesForCurrentThread();

            var ns = watch.Elapsed.TotalMilliseconds * 1_000_000.0 / calls;
            rounds[round] = ns;
            if (ns < best)
            {
                best = ns;
                allocated = (after - before) / (double)calls;
            }
        }

        Array.Sort(rounds);
        return new Measurement(best, allocated, rounds[rounds.Length / 2]);
    }

    public static string Time(double ns) => ns switch
    {
        < 1_000 => $"{ns:F0} ns",
        < 1_000_000 => $"{ns / 1_000:F1} us",
        _ => $"{ns / 1_000_000:F2} ms",
    };

    public static string Bytes(double bytes) => bytes switch
    {
        < 1024 => $"{bytes:F0} B",
        < 1024 * 1024 => $"{bytes / 1024:F1} KiB",
        _ => $"{bytes / (1024 * 1024):F2} MiB",
    };
}
