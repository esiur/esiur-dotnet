using System.Reflection;
using Esiur.Core;
using Esiur.Data;
using Esiur.Data.Types;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Permissions;

namespace Esiur.Tests.Unit.Integration;

/// <summary>Like <see cref="Node"/>, with changes that are recorded and sent.</summary>
[Resource]
public partial class RestoredNode
{
    [Export] int number;
    [Export] RestoredNode[]? links;
}

/// <summary>
/// Restoring the attached resources after a reconnect: many at a time, each on its own
/// (docs/connection-state.md, "Restoring").
/// </summary>
[Collection("Integration")]
public class RestoreIntegrationTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task TheRequestsDoNotWaitForOneAnother()
    {
        const int count = 2 * EpConnection.RestoreWindow;
        var gate = new AttachGate();
        await using var run = await Run.StartAsync(count, gate);

        // The node answers none before a whole window has been asked for. One at a time, the
        // second request would never come.
        var asked = 0;
        gate.OnAttach = _ => SpinWait.SpinUntil(
            () => (asked = Math.Max(asked, run.Sent(EpPacketRequest.ReattachResource))) >= EpConnection.RestoreWindow,
            TimeSpan.FromSeconds(3));

        await run.DropAsync();
        for (var i = 0; i < count; i++)
            run.Nodes[i].Number = 1000 + i;
        await run.ResumedAsync();

        Assert.True(asked >= EpConnection.RestoreWindow, $"Only {asked} requests were waiting at once.");
        for (var i = 0; i < count; i++)
            Assert.Equal(1000 + i, NumberOf(run.Proxies[i]));
        Assert.Equal(count, run.Sent(EpPacketRequest.ReattachResource));
    }

    [Fact]
    public async Task NoMoreThanTheWindowIsAskedForAtOnce()
    {
        const int count = 3 * EpConnection.RestoreWindow;
        var gate = new AttachGate();
        await using var run = await Run.StartAsync(count, gate);

        var first = true;
        var asked = 0;
        gate.OnAttach = _ =>
        {
            if (!first)
                return;
            first = false;
            Thread.Sleep(500);
            asked = run.Sent(EpPacketRequest.ReattachResource);
        };

        await run.DropAsync();
        await run.ResumedAsync();

        Assert.Equal(EpConnection.RestoreWindow, asked);
        Assert.All(run.Proxies, proxy => Assert.Equal(ResourceStatus.Published, proxy.Status));
    }

    [Fact]
    public async Task ARefusedResource_DoesNotStopTheOthers_AndIsTriedAgain()
    {
        var gate = new AttachGate();
        await using var run = await Run.StartAsync(5, gate);

        gate.Denied = run.Nodes[0];
        await run.DropAsync();
        foreach (var node in run.Nodes)
            node.Number += 100;
        await run.ResumedAsync();

        Assert.Equal(new[] { 0, 101, 102, 103, 104 }, run.Proxies.Select(NumberOf));
        Assert.Equal(ResourceStatus.Suspended, run.Proxies[0].Status);

        // The next reconnect asks for it again.
        gate.Denied = null;
        await run.DropAsync();
        await run.ResumedAsync();

        Assert.Equal(new[] { 100, 101, 102, 103, 104 }, run.Proxies.Select(NumberOf));
        Assert.All(run.Proxies, proxy => Assert.Equal(ResourceStatus.Published, proxy.Status));
    }

    [Fact]
    public async Task ANodeWithALowerLimit_IsAskedAgainOneAtATime()
    {
        const int count = 20;
        var gate = new AttachGate();
        await using var run = await Run.StartAsync(count, gate);
        await run.DropAsync();
        for (var i = 0; i < count; i++)
        {
            run.Nodes[i].Number = 1000 + i;
            run.Nodes[i].Links = new[] { run.Nodes[count - 1 - i] };
        }

        // Once the first is let in, the node is full, until the client asks for one a second time.
        HashSet<uint>? pending = null;
        gate.OnAttach = _ =>
        {
            if (pending != null)
                return;
            SpinWait.SpinUntil(() => run.Sent(EpPacketRequest.ReattachResource) == count, TimeSpan.FromSeconds(5));
            pending = (HashSet<uint>)typeof(EpConnection)
                .GetField("_peerAttachmentRequests", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(run.Cluster.Server.Connections.Single())!;
            for (var i = 0u; i < 200; i++)
                pending.Add(uint.MaxValue - i);
        };
        run.Cluster.Connection.PacketSent += _ =>
        {
            if (run.Sent(EpPacketRequest.ReattachResource) == count + 1)
                pending!.Clear();
        };

        await run.ResumedAsync();

        Assert.Equal(2 * count - 1, run.Sent(EpPacketRequest.ReattachResource));
        Assert.Equal(0, run.Sent(EpPacketRequest.AttachResource));
        for (var i = 0; i < count; i++)
        {
            Assert.Equal(1000 + i, NumberOf(run.Proxies[i]));
            Assert.Same(run.Proxies[count - 1 - i], LinksOf(run.Proxies[i])[0]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReferenceToAResourceStillBeingRestored_IsTheProxyTheApplicationHolds(bool newIds)
    {
        const int count = 100;
        await using var run = await Run.StartAsync(count, new AttachGate());

        await run.DropAsync();

        // As a restart of the node does: the same links, other ids.
        if (newIds)
        {
            foreach (var node in run.Nodes)
                run.Cluster.ServerWarehouse.Remove(node);
            for (var i = count - 1; i >= 0; i--)
                run.Nodes[i] = await run.Cluster.ServerWarehouse.Put("sys/n" + i, new RestoredNode { Number = i });
        }

        // Each refers to one restored before it and one after it, so the graph has cycles.
        for (var i = 0; i < count; i++)
            run.Nodes[i].Links = new[] { run.Nodes[(i + 1) % count], run.Nodes[(i + count - 1) % count] };

        await run.ResumedAsync();

        for (var i = 0; i < count; i++)
        {
            Assert.Equal(run.Nodes[i].Instance!.Id, run.Proxies[i].ResourceInstanceId);
            var links = LinksOf(run.Proxies[i]);
            Assert.Same(run.Proxies[(i + 1) % count], links[0]);
            Assert.Same(run.Proxies[(i + count - 1) % count], links[1]);
        }

        Assert.Equal(0, run.Sent(EpPacketRequest.AttachResource));
        Assert.All(run.Proxies, proxy => Assert.Equal(ResourceStatus.Published, proxy.Status));
    }

    [Fact]
    public async Task AReferenceToAResourceTheClientDoesNotHave_IsAttached()
    {
        await using var run = await Run.StartAsync(10, new AttachGate());
        await run.DropAsync();

        // The new one refers back to one that is being restored.
        var added = await run.Cluster.ServerWarehouse.Put("sys/added", new RestoredNode { Number = 77 });
        added.Links = new[] { run.Nodes[9] };
        foreach (var node in run.Nodes)
            node.Links = new[] { added };

        await run.ResumedAsync();

        var proxy = LinksOf(run.Proxies[0])[0];
        Assert.Equal(77, NumberOf(proxy));
        Assert.Same(run.Proxies[9], LinksOf(proxy)[0]);
        Assert.All(run.Proxies, x => Assert.Same(proxy, LinksOf(x)[0]));
        Assert.Equal(1, run.Sent(EpPacketRequest.AttachResource));
    }

    [Fact]
    public async Task ChangesMadeWhileResourcesAreRestored_Arrive()
    {
        const int count = 150;
        await using var run = await Run.StartAsync(count, new AttachGate());
        await run.DropAsync();

        for (var i = 0; i < count; i++)
            run.Nodes[i].Links = new[] { run.Nodes[count - 1 - i] };

        using var stop = new CancellationTokenSource();
        var writing = Task.Run(() =>
        {
            for (var round = 1; !stop.IsCancellationRequested; round++)
            {
                foreach (var node in run.Nodes)
                    node.Number = round;
                Thread.Sleep(1);
            }
        });

        await run.ResumedAsync();
        stop.Cancel();
        await writing;

        await TensorCallIntegrationTests.WaitUntil(
            () => run.Proxies.Select(NumberOf).SequenceEqual(run.Nodes.Select(x => x.Number)), "the last values");
        Assert.Equal(0, run.Sent(EpPacketRequest.AttachResource));
    }

    [Fact]
    public async Task ASessionLostWhileResourcesAreRestored_LeavesNoneBehind()
    {
        const int count = 3 * EpConnection.RestoreWindow;
        var gate = new AttachGate();
        await using var run = await Run.StartAsync(count, gate);

        var answered = 0;
        gate.OnAttach = _ =>
        {
            if (Interlocked.Increment(ref answered) == EpConnection.RestoreWindow + 10)
                foreach (var connection in run.Cluster.Server.Connections.ToArray())
                    connection.Destroy();
        };

        await run.DropAsync();
        for (var i = 0; i < count; i++)
            run.Nodes[i].Number = 1000 + i;

        await run.ResumedAsync();

        Assert.True(answered > count, "The session was not lost on the way.");
        Assert.Equal(Enumerable.Range(1000, count), run.Proxies.Select(NumberOf));
        Assert.All(run.Proxies, proxy => Assert.Equal(ResourceStatus.Published, proxy.Status));
    }

    static object? ValueOf(EpResource proxy, string property)
    {
        proxy.TryGetPropertyValue(proxy.Instance.Definition.GetPropertyDefByName(property).Index, out var value);
        return value;
    }

    static int NumberOf(EpResource proxy) => Convert.ToInt32(ValueOf(proxy, nameof(RestoredNode.Number)));

    static EpResource[] LinksOf(EpResource proxy)
        => ((System.Collections.IEnumerable)ValueOf(proxy, nameof(RestoredNode.Links))!).Cast<EpResource>().ToArray();

    /// <summary>A node with resources `sys/n0` to `sys/nN`, and a client that has attached them.</summary>
    sealed class Run : IAsyncDisposable
    {
        public required IntegrationCluster Cluster { get; init; }
        public required RestoredNode[] Nodes { get; init; }
        public required EpResource[] Proxies { get; init; }
        List<byte[]> sent = new();
        TaskCompletionSource resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static async Task<Run> StartAsync(int count, AttachGate gate)
        {
            var nodes = new RestoredNode[count];
            var cluster = await IntegrationCluster.StartAsync(async warehouse =>
            {
                warehouse.RegisterManager(gate);
                for (var i = 0; i < count; i++)
                {
                    nodes[i] = await warehouse.Put("sys/n" + i, new RestoredNode { Number = i });
                    nodes[i].Instance!.Managers.Add(gate);
                }
            }).WaitAsync(Timeout);

            var proxies = new EpResource[count];
            for (var i = 0; i < count; i++)
                proxies[i] = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/n" + i)).WaitAsync(Timeout);

            var run = new Run { Cluster = cluster, Nodes = nodes, Proxies = proxies };
            cluster.Connection.AutoReconnect = true;
            cluster.Connection.ReconnectInterval = 1;
            cluster.Connection.OnResumed += _ => run.resumed.TrySetResult();
            return run;
        }

        public async Task DropAsync()
        {
            resumed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            sent = TensorCallIntegrationTests.Capture(Cluster.Connection);
            foreach (var connection in Cluster.Server.Connections.ToArray())
                connection.Destroy();
            await TensorCallIntegrationTests.WaitUntil(() => !Cluster.Connection.IsConnected, "the connection to drop");
        }

        public Task ResumedAsync() => resumed.Task.WaitAsync(Timeout);

        public int Sent(EpPacketRequest action)
            => TensorCallIntegrationTests.Snapshot(sent)
                .Count(packet => packet.Length > 0 && packet[0] >> 6 == 1 && (packet[0] & 0x1F) == (byte)action);

        public ValueTask DisposeAsync() => Cluster.DisposeAsync();
    }

    sealed class AttachGate : IPermissionsManager
    {
        public Action<IResource>? OnAttach { get; set; }
        public IResource? Denied { get; set; }
        public Map<string, object> Settings { get; } = new();

        public Ruling Applicable(IResource resource, Session session, ActionType action, MemberDef member,
            object inquirer = null!)
        {
            if (action != ActionType.Attach)
                return Ruling.DontCare;

            OnAttach?.Invoke(resource);
            return ReferenceEquals(resource, Denied) ? Ruling.Denied : Ruling.Allowed;
        }

        public bool Initialize(Map<string, object> settings, IResource resource) => true;
    }
}
