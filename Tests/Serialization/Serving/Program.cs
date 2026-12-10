using System.Diagnostics;
using Esiur.Data;
using Esiur.Serving;

// The measurement of docs/serving.md ("Tests"): a model that takes 5 ms plus 0.05 ms per row,
// called by 64 callers at once, with the batcher and without it; and what the batcher adds to a
// call when nothing else runs.
//
//   dotnet run -c Release --project Tests/Serialization/Serving
//
// The model spins rather than sleeps, since a sleep on Windows lasts a timer tick, not 5 ms. It
// is one model: without the batcher its calls run one at a time, as a node runs them today.
// Targets: at least 8 times as many calls a second, and at most 0.1 ms added to an idle call. The
// results are printed; nothing fails.

const int Callers = 64;
const int Features = 16;
var duration = TimeSpan.FromSeconds(args.Length > 0 && double.TryParse(args[0], out var seconds) ? seconds : 3);

ThreadPool.GetMinThreads(out var workers, out var ports);
ThreadPool.SetMinThreads(Math.Max(workers, Callers + 8), ports);

static void Spin(double milliseconds)
{
    var until = Stopwatch.GetTimestamp() + (long)(milliseconds * Stopwatch.Frequency / 1000);
    while (Stopwatch.GetTimestamp() < until)
        Thread.SpinWait(20);
}

// [rows, 16] -> [rows, 4]: the cost of the docs, and a little arithmetic that reads every row.
static Tensor<float> Model(Tensor<float> batch, double fixedMs, double perRowMs)
{
    var rows = batch.Shape[0];
    Spin(fixedMs + perRowMs * rows);

    var result = new Tensor<float>(rows, 4);
    var input = batch.Span;
    var output = result.Span;
    for (var row = 0; row < rows; row++)
        for (var i = 0; i < Features; i++)
            output[row * 4 + i % 4] += input[row * Features + i];
    return result;
}

var one = new Tensor<float>(Enumerable.Range(0, Features).Select(x => (float)x).ToArray(), 1, Features);

Console.WriteLine($"docs/serving.md: a model of 5 ms + 0.05 ms per row, {Callers} callers, {duration.TotalSeconds:0.#} s each");
Console.WriteLine($"{Environment.ProcessorCount} logical processors, {RuntimeVersion()}");
Console.WriteLine();

// ---- throughput ------------------------------------------------------------------------------

async Task<(double PerSecond, double MeanMs)> Throughput(Func<Task> call)
{
    var stop = new CancellationTokenSource();
    var counts = new long[Callers];
    var latency = new double[Callers];
    var started = Stopwatch.GetTimestamp();

    var callers = Enumerable.Range(0, Callers).Select(i => Task.Run(async () =>
    {
        while (!stop.IsCancellationRequested)
        {
            var before = Stopwatch.GetTimestamp();
            await call();
            latency[i] += Stopwatch.GetElapsedTime(before).TotalMilliseconds;
            counts[i]++;
        }
    })).ToArray();

    await Task.Delay(duration);
    stop.Cancel();
    await Task.WhenAll(callers);
    var elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;

    var total = counts.Sum();
    return (total / elapsed, latency.Sum() / total);
}

// Without the batcher: one call at a time, each with its one row.
var model = new SemaphoreSlim(1, 1);
Func<Task> alone = async () =>
{
    await model.WaitAsync();
    try
    {
        Model(one, 5, 0.05);
    }
    finally
    {
        model.Release();
    }
};

var batcher = Batcher.ForTensors<float, float>((batch, _) => Model(batch, 5, 0.05), new BatcherOptions());
Func<Task> batched = () => batcher.RunAsync(one, CancellationToken.None);

// Warm both paths.
var warm = duration;
duration = TimeSpan.FromMilliseconds(300);
await Throughput(alone);
await Throughput(batched);
duration = warm;

var without = await Throughput(alone);
var with = await Throughput(batched);
await batcher.CloseAsync(TimeSpan.FromSeconds(5));

Console.WriteLine($"without the batcher  {without.PerSecond,9:0} calls/s   mean {without.MeanMs,7:0.00} ms a call");
Console.WriteLine($"with the batcher     {with.PerSecond,9:0} calls/s   mean {with.MeanMs,7:0.00} ms a call");
var ratio = with.PerSecond / without.PerSecond;
Console.WriteLine($"ratio {ratio:0.0}x   target >= 8x   {(ratio >= 8 ? "pass" : "FAIL")}");
Console.WriteLine();

// ---- idle latency ----------------------------------------------------------------------------

// One caller, one call at a time. The direct call runs the model on the caller's thread; the
// batched call goes through the queue, a thread of the pool and back.
static double Median(List<double> values)
{
    values.Sort();
    return values[values.Count / 2];
}

async Task<(double Direct, double Batched)> Idle(double fixedMs, double perRowMs, int calls)
{
    var idle = Batcher.ForTensors<float, float>((batch, _) => Model(batch, fixedMs, perRowMs), new BatcherOptions());
    var direct = new List<double>(calls);
    var through = new List<double>(calls);

    for (var round = 0; round < 2; round++)
    {
        direct.Clear();
        through.Clear();

        for (var i = 0; i < calls; i++)
        {
            var before = Stopwatch.GetTimestamp();
            Model(one, fixedMs, perRowMs);
            direct.Add(Stopwatch.GetElapsedTime(before).TotalMilliseconds);

            before = Stopwatch.GetTimestamp();
            await idle.RunAsync(one, CancellationToken.None);
            through.Add(Stopwatch.GetElapsedTime(before).TotalMilliseconds);
        }
    }

    await idle.CloseAsync(TimeSpan.FromSeconds(5));
    return (Median(direct), Median(through));
}

var empty = await Idle(0, 0, 20000);
Console.WriteLine($"idle, a model that does nothing:   direct {empty.Direct * 1000,7:0.0} us   batched {empty.Batched * 1000,7:0.0} us   added {(empty.Batched - empty.Direct) * 1000,6:0.0} us (median)");
var full = await Idle(5, 0.05, 400);
var added = full.Batched - full.Direct;
Console.WriteLine($"idle, the model of 5.05 ms:        direct {full.Direct,7:0.000} ms   batched {full.Batched,7:0.000} ms   added {added * 1000,6:0.0} us (median)");
Console.WriteLine($"added {Math.Max(added, empty.Batched - empty.Direct):0.000} ms   target <= 0.1 ms   {(Math.Max(added, empty.Batched - empty.Direct) <= 0.1 ? "pass" : "FAIL")}");

static string RuntimeVersion() => System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
