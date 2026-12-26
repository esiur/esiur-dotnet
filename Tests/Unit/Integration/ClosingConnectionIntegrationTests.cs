using System.Collections.Concurrent;
using Esiur.Data;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Authority.Providers;

namespace Esiur.Tests.Unit.Integration;

[Resource]
public partial class ClosingProbe
{
    [Export] int counter;

    [Export] Tensor<float> weights = new Tensor<float>(3, 4);

    // Auto-delivered: a subscribable event is not sent to a connection that has unsubscribed, so
    // only these reach the permission check of a connection that has just closed.
    [Export]
    [AutoDelivery]
    public event ResourceEventHandler<string>? Tick;

    [Export]
    [AutoDelivery]
    public event CustomResourceEventHandler<string>? Whisper;

    public void Raise(string change)
    {
        switch (change)
        {
            case "property":
                Counter = counter + 1;
                break;
            case "region":
                Instance!.ModifiedRegion(nameof(Weights), new[] { 1, 0 }, new[] { 1, 4 });
                break;
            case "event":
                Tick?.Invoke("tick");
                break;
            case "custom event":
                Whisper?.Invoke(this, _ => true, "whisper");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(change));
        }
    }
}

/// <summary>
/// A connection that closes while a resource it is attached to is changing. A change is raised to
/// the subscribers there were when it began, so a connection removed meanwhile, whose Instance is
/// null by then, is still called. It must neither throw into the code that made the change nor
/// keep the change from the connections after it.
/// </summary>
[Collection("Integration")]
public class ClosingConnectionIntegrationTests
{
    [Theory]
    [InlineData("property")]
    [InlineData("region")]
    [InlineData("event")]
    [InlineData("custom event")]
    public async Task ConnectionRemovedWhileAChangeIsRaised_DoesNotStopIt(string change)
    {
        await RemovedWhileRaised(change, (warehouse, _, leaving) => warehouse.Remove(leaving), reachesOthers: true);
    }

    [Theory]
    [InlineData("property")]
    [InlineData("region")]
    [InlineData("event")]
    [InlineData("custom event")]
    public async Task ResourceRemovedWhileAChangeIsRaised_DoesNotThrow(string change)
    {
        await RemovedWhileRaised(change, (warehouse, probe, _) => warehouse.Remove(probe), reachesOthers: false);
    }

    static async Task RemovedWhileRaised(
        string change,
        Action<Warehouse, ClosingProbe, EpConnection> remove,
        bool reachesOthers)
    {
        var probe = new ClosingProbe();
        EpConnection? leaving = null;
        Warehouse? serverWarehouse = null;
        var removed = 0;

        // Subscribed ahead of every connection, so it runs after the list of subscribers of the
        // change is taken and before any connection is told: the moment the race needs.
        void RemoveOnce()
        {
            if (leaving != null && Interlocked.Exchange(ref removed, 1) == 0)
                remove(serverWarehouse!, probe, leaving);
        }

        await using var cluster = await IntegrationCluster.StartAsync(async warehouse =>
        {
            serverWarehouse = warehouse;
            await warehouse.Put("sys/probe", probe);
            probe.Instance!.PropertyModified += _ => RemoveOnce();
            probe.Instance.EventOccurred += _ => RemoveOnce();
            probe.Instance.CustomEventOccurred += _ => RemoveOnce();
        }).WaitAsync(TimeSpan.FromSeconds(10));

        await Attach(cluster.Connection);
        var first = Assert.Single(cluster.Server.Connections.ToArray());

        var staying = await Connect(cluster.Port);
        try
        {
            var remote = await Attach(staying);
            var received = 0;
            remote.Instance.PropertyModified += _ => Interlocked.Increment(ref received);
            remote.Instance.EventOccurred += _ => Interlocked.Increment(ref received);

            leaving = first;
            var thrown = Xunit.Record.Exception(() => probe.Raise(change));

            Assert.Null(thrown);
            Assert.Equal(1, Volatile.Read(ref removed));

            if (reachesOthers)
            {
                Assert.Null(first.Instance);
                await WaitUntil(() => Volatile.Read(ref received) == 1);
            }
        }
        finally
        {
            staying.Destroy();
        }
    }

    [Fact]
    public async Task ConnectionsClosingWhileAPropertyIsModifiedRepeatedly_LeaveThePublisherAndTheOthersAlone()
    {
        const int rounds = 12;
        const int leavingPerRound = 4;

        var probe = new ClosingProbe();
        await using var cluster = await IntegrationCluster.StartAsync(
            async warehouse => await warehouse.Put("sys/probe", probe))
            .WaitAsync(TimeSpan.FromSeconds(10));

        var failures = new ConcurrentQueue<Exception>();
        using var stop = new CancellationTokenSource();
        var publisher = Task.CompletedTask;
        EpConnection? last = null;

        try
        {
            publisher = Task.Factory.StartNew(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        probe.Raise("property");
                    }
                    catch (Exception exception)
                    {
                        failures.Enqueue(exception);
                    }

                    Thread.SpinWait(200);
                }
            }, TaskCreationOptions.LongRunning);

            for (var round = 0; round < rounds; round++)
            {
                var clients = await Task.WhenAll(
                    Enumerable.Range(0, leavingPerRound).Select(_ => Connect(cluster.Port)));
                await Task.WhenAll(clients.Select(Attach));

                // Attached after those that leave, so it is told after them.
                last?.Destroy();
                last = await Connect(cluster.Port);
                await Attach(last);

                foreach (var client in clients)
                    client.Destroy();

                await WaitUntil(() => cluster.Server.Connections.Count <= 2);
            }

            stop.Cancel();
            await publisher.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Empty(failures);

            var remote = await Attach(last!);
            var received = 0;
            remote.Instance.PropertyModified += info =>
                Interlocked.Exchange(ref received, Convert.ToInt32(info.Value));
            probe.Raise("property");
            await WaitUntil(() => Volatile.Read(ref received) == probe.Counter);
        }
        finally
        {
            stop.Cancel();
            await publisher;
            last?.Destroy();
        }
    }

    static async Task<EpConnection> Connect(int port)
    {
        var warehouse = new Warehouse();
        warehouse.RegisterAuthenticationProvider(new TestClientAuthProvider());
        return await Task.Run(async () => await warehouse.Get<EpConnection>(
            $"ep://localhost:{port}",
            new EpConnectionContext
            {
                AuthenticationMode = AuthenticationMode.InitializerIdentity,
                Identity = "tester",
                AuthenticationProtocol = PasswordAuthenticationProvider.ProtocolName,
                Domain = "test",
            })).WaitAsync(TimeSpan.FromSeconds(10));
    }

    static async Task<EpResource> Attach(EpConnection connection)
        => (EpResource)await Task.Run(async () => await connection.Get("sys/probe"))
            .WaitAsync(TimeSpan.FromSeconds(10));

    static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("The expected condition was not reached.");
            await Task.Delay(10);
        }
    }
}
