namespace Esiur.Tests.Unit.Integration;

using System.Diagnostics;
using Esiur.Data;
using Esiur.Protocol;
using Esiur.Resource;
using Xunit.Abstractions;

[Resource]
public partial class TensorSoakNode
{
    public const int Columns = 1024;

    /// <summary>Megabytes of the tensor: ESIUR_SOAK_MIB, and nothing to soak without it.</summary>
    public static readonly int MiB =
        int.TryParse(Environment.GetEnvironmentVariable("ESIUR_SOAK_MIB"), out var size) ? size : 0;

    public static int Rows => Math.Max(MiB, 1) * 1024 * 1024 / (Columns * sizeof(float));

    // Element i is i modulo a prime: a chunk in the wrong place does not go unnoticed.
    [Export]
    Tensor<float> big = Fill(new Tensor<float>(MiB > 0 ? Rows : 1, Columns));

    static Tensor<float> Fill(Tensor<float> tensor)
    {
        var span = tensor.Data.Span;
        for (var i = 0; i < span.Length; i++)
            span[i] = i % 65521;
        return tensor;
    }

    public void FillRow(int row, float value)
    {
        big.Data.Span.Slice(row * Columns, Columns).Fill(value);
        Instance!.ModifiedRegion(nameof(Big), new[] { row, 0 }, new[] { 1, Columns });
    }

    public ReadOnlySpan<float> Elements => big.Data.Span;
}

// docs/tensor-large.md at the size it is for. Runs only when ESIUR_SOAK_MIB names a size:
//   ESIUR_SOAK_MIB=256 dotnet test --filter TensorSoak --logger "console;verbosity=detailed"
[Collection("Integration")]
public class TensorSoakTests
{
    readonly ITestOutputHelper output;

    public TensorSoakTests(ITestOutputHelper output) => this.output = output;

    [Fact]
    public async Task ALargeTensor_LoadsInChunksWhileTheNodeWritesRows()
    {
        if (TensorSoakNode.MiB <= 0)
            return;

        TensorSoakNode? node = null;

        await using var cluster = await IntegrationCluster
            .StartAsync(async warehouse => node = await warehouse.Put("sys/soak", new TensorSoakNode()))
            .WaitAsync(TimeSpan.FromMinutes(2));

        var remote = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/soak"))
            .WaitAsync(TimeSpan.FromMinutes(2));

        var head = remote.GetTensorHead("Big");
        Assert.NotNull(head);
        Assert.Equal((long)TensorSoakNode.Rows * TensorSoakNode.Columns * sizeof(float), head!.ByteLength);

        // The node keeps changing rows all over the tensor for as long as the load runs.
        using var stop = new CancellationTokenSource();
        var written = 0;
        var writer = Task.Run(async () =>
        {
            var random = new Random(7);
            while (!stop.IsCancellationRequested)
            {
                node!.FillRow(random.Next(TensorSoakNode.Rows), -1 - written);
                written++;
                await Task.Delay(2);
            }
        });

        var process = Process.GetCurrentProcess();
        var before = GC.GetTotalMemory(true);
        var watch = Stopwatch.StartNew();
        var calls = 0;

        var loaded = await Task.Run(async () => await remote.LoadTensor<float>("Big", (_, _) => calls++))
            .WaitAsync(TimeSpan.FromMinutes(10));

        watch.Stop();
        stop.Cancel();
        await writer;

        // The copy catches up with the last row the node wrote, and then equals the node's tensor.
        var index = remote.Instance.Definition.GetPropertyDefByName("Big").Index;
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(1);
        while (remote.Instance.GetAge(index) != node!.Instance!.GetAge(index))
        {
            Assert.True(DateTime.UtcNow < deadline, "The copy did not catch up with the node.");
            await Task.Delay(20);
        }

        Assert.True(remote.TryGetPropertyValue(index, out var value));
        var copy = Assert.IsType<Tensor<float>>(value);
        Assert.Equal(loaded.Shape, copy.Shape);
        Assert.True(copy.Data.Span.SequenceEqual(node.Elements), "The loaded copy differs from the node's tensor.");

        process.Refresh();
        var megabytes = head.ByteLength / (1024d * 1024d);
        output.WriteLine($"SOAK size={megabytes:F0} MiB chunkSize={cluster.Connection.TensorChunkSize} " +
                         $"window={cluster.Connection.TensorFetchWindow} progressCalls={calls}");
        output.WriteLine($"SOAK seconds={watch.Elapsed.TotalSeconds:F2} MiBps={megabytes / watch.Elapsed.TotalSeconds:F0} " +
                         $"rowsWrittenDuringLoad={written}");
        output.WriteLine($"SOAK managedDeltaMiB={(GC.GetTotalMemory(true) - before) / (1024d * 1024d):F0} " +
                         $"peakWorkingSetMiB={process.PeakWorkingSet64 / (1024d * 1024d):F0}");
    }
}
