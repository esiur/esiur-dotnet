using Esiur.Data;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Stores;

namespace Esiur.Tests.Tensor;

[Resource]
public partial class RegionBenchNode
{
    [Export]
    Tensor<float> weights = new Tensor<float>(RegionBench.Rows, RegionBench.Columns);
}

/// <summary>
/// Region updates and their delivery (docs/tensor-type.md, "Region updates" and "Composing
/// once"): what publishing 768 changed elements of a 4 MiB tensor costs, as a whole value and as
/// a region, for one subscriber and for a hundred.
/// </summary>
public static class RegionBench
{
    public const int Rows = 1024, Columns = 1024;

    const int Subscribers = 100;

    static readonly int[] Offset = { 512, 128 };
    static readonly int[] Size = { 1, 768 };

    public static async Task RunAsync()
    {
        var warehouse = new Warehouse();
        warehouse.Configuration.Parser.MaximumAllocationSize = 0;
        warehouse.Configuration.Parser.MaximumPacketSize = 0;

        await warehouse.Put("sys", new MemoryStore());
        var node = await warehouse.Put("sys/bench", new RegionBenchNode());

        var random = new Random(20261207);
        var tensor = node.Weights;
        for (var i = 0; i < tensor.Length; i++)
            tensor.Span[i] = (float)(random.NextDouble() * 2 - 1);

        var generation = Guid.NewGuid().ToByteArray();
        var recordedAt = DateTime.UtcNow;
        var whole = new object[] { 7u, generation, 123456UL, recordedAt, (byte)0 };
        var regional = new object[] { 7u, generation, 123456UL, recordedAt, (byte)0, 123455UL, new uint[] { 512, 128 } };
        var region = tensor.CopyRegion(Offset, Size);

        Console.WriteLine();
        Console.WriteLine("### 768 changed elements of a 4 MiB tensor");
        Console.WriteLine();
        Console.WriteLine("| Operation | Bytes | Time | Allocated |");
        Console.WriteLine("|---|---:|---:|---:|");

        var wholePacket = SharedPropertyPacket.Compose(
            EpPacketNotification.PropertyModified, whole, tensor, warehouse, out _, out _);
        var regionPacket = SharedPropertyPacket.Compose(
            EpPacketNotification.PropertyRegionModified, regional, region, warehouse, out _, out _);

        Row("whole value, as it was composed for each connection", wholePacket.Length,
            () => PerConnection(whole, tensor, warehouse));
        Row("whole value, shared packet", wholePacket.Length,
            () => SharedPropertyPacket.Compose(
                EpPacketNotification.PropertyModified, whole, tensor, warehouse, out _, out _));
        Row("region, copied out of the tensor", region.ByteLength,
            () => tensor.CopyRegion(Offset, Size));
        Row("region, shared packet", regionPacket.Length,
            () => SharedPropertyPacket.Compose(
                EpPacketNotification.PropertyRegionModified, regional, region, warehouse, out _, out _));

        // The receiver: parse the arguments, then assign into the tensor it holds.
        var held = new Tensor<float>(Rows, Columns);
        Row("region, parsed and assigned by the receiver", regionPacket.Length, () =>
        {
            var arguments = (object[])Codec.ParseSync(regionPacket, 1, warehouse).Item2;
            var offset = (uint[])arguments[6];
            held.AssignRegion(new TensorRegion(
                new[] { (int)offset[0], (int)offset[1] }, (Esiur.Data.Tensor)arguments[7]));
        });

        Console.WriteLine();
        Console.WriteLine($"### The same region published to {Subscribers} connections");
        Console.WriteLine();
        Console.WriteLine("| Composition | Time | Allocated |");
        Console.WriteLine("|---|---:|---:|");

        var perConnection = Bench.Measure(() =>
        {
            for (var i = 0; i < Subscribers; i++)
                PerConnection(regional, region, warehouse);
        });

        // What a modification costs with the shared packet: every subscriber asks for the
        // packet, as every attached connection does while the modification is raised.
        var packets = new byte[Subscribers][];
        var asked = 0;

        void Subscribe(int count)
        {
            for (var i = 0; i < count; i++)
                node.Instance!.PropertyModified += info => packets[asked++ % Subscribers] = info.SharedPacket.Get();
        }

        Subscribe(1);
        var one = Bench.Measure(() => node.Instance!.ModifiedRegion("Weights", Offset, Size));

        Subscribe(Subscribers - 1);
        asked = 0;
        var hundred = Bench.Measure(() => node.Instance!.ModifiedRegion("Weights", Offset, Size));

        asked = 0;
        node.Instance!.ModifiedRegion("Weights", Offset, Size);
        var same = packets.All(packet => ReferenceEquals(packet, packets[0]));

        Console.WriteLine(
            $"| composed for each connection, as before | {Bench.Time(perConnection.Nanoseconds)} | " +
            $"{Bench.Bytes(perConnection.AllocatedBytes)} |");
        Console.WriteLine(
            $"| shared packet, 1 subscriber | {Bench.Time(one.Nanoseconds)} | {Bench.Bytes(one.AllocatedBytes)} |");
        Console.WriteLine(
            $"| shared packet, {Subscribers} subscribers | {Bench.Time(hundred.Nanoseconds)} | " +
            $"{Bench.Bytes(hundred.AllocatedBytes)} |");

        // Target: one composition per modification, whatever the number of subscribers.
        var extra = hundred.AllocatedBytes - one.AllocatedBytes;
        var pass = same && extra <= 1024;

        Console.WriteLine();
        Console.WriteLine(
            $"One composition per modification: {(same ? "every subscriber got the same packet" : "the packets differ")}, " +
            $"{extra:N0} B more allocated for {Subscribers} subscribers than for one: {(pass ? "pass" : "FAIL")}");

        void Row(string name, long bytes, Action action)
        {
            var measured = Bench.Measure(action);
            Console.WriteLine(
                $"| {name} | {bytes:N0} | {Bench.Time(measured.Nanoseconds)} | {Bench.Bytes(measured.AllocatedBytes)} |");
        }
    }

    // SendNotification before the shared packet: the general composer, the packet built from its
    // result, and the copy the socket made when it queued the packet.
    static byte[] PerConnection(object[] head, Esiur.Data.Tensor value, Warehouse warehouse)
    {
        var arguments = new object[head.Length + 1];
        head.CopyTo(arguments, 0);
        arguments[head.Length] = value;

        var composed = Codec.Compose(arguments, warehouse, null);

        var packet = new byte[1 + composed.Length];
        Buffer.BlockCopy(composed, 0, packet, 1, composed.Length);

        var queued = new byte[packet.Length];
        Buffer.BlockCopy(packet, 0, queued, 0, packet.Length);

        return queued;
    }
}
