using System.Linq.Expressions;
using Esiur.Core;
using Esiur.Data;
using Esiur.Protocol;
using Esiur.Resource;

namespace Esiur.Tests.Unit.Integration;

[Resource]
public partial class MapCallTarget
{
    [Export] public int Value { get; set; }

    public int AddValue(int amount) => Value + amount;
}

static class MapCallHandlers
{
    internal static string Greet(string name) => $"Hello {name}";

    internal static int Twice(this MapCallTarget target, int amount) => (target.Value + amount) * 2;
}

// EpServer.MapCall: a procedure registered from any kind of delegate is called by a client.
[Collection("Integration")]
public class MapCallIntegrationTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    static Task<object> Await(AsyncReply reply)
        => Task.Run(async () => (object)await reply).WaitAsync(Timeout);

    static async Task<object> Call(Func<IntegrationCluster, Delegate> handler, params object[] arguments)
    {
        await using var cluster = await Start(handler);
        return await Await(cluster.Connection.Call("procedure", arguments));
    }

    static async Task<IntegrationCluster> Start(Func<IntegrationCluster, Delegate> handler)
    {
        var cluster = await IntegrationCluster.StartAsync(_ => Task.CompletedTask).WaitAsync(Timeout);

        try
        {
            Assert.Same(cluster.Server, cluster.Server.MapCall("procedure", handler(cluster)));
            return cluster;
        }
        catch
        {
            await cluster.DisposeAsync();
            throw;
        }
    }

    [Fact]
    public async Task ALambda_IsCalled()
        => Assert.Equal("a:2", await Call(_ => (string text, int number) => $"{text}:{number}", "a", 2));

    [Fact]
    public async Task ALambdaThatCaptures_IsCalled()
    {
        var offset = 5;
        Assert.Equal(7, Convert.ToInt32(await Call(_ => (int number) => number + offset, 2)));
    }

    [Fact]
    public async Task ALambdaWithoutArgumentsOrResult_IsCalled()
    {
        var ran = 0;
        Assert.Null(await Call(_ => () => { ran++; }));
        Assert.Equal(1, ran);
    }

    [Fact]
    public async Task AStaticMethod_IsCalled()
        => Assert.Equal("Hello you", await Call(_ => MapCallHandlers.Greet, "you"));

    [Fact]
    public async Task AMethodOfAResource_IsCalledOnIt()
    {
        var target = new MapCallTarget { Value = 40 };
        Assert.Equal(42, Convert.ToInt32(await Call(_ => target.AddValue, 2)));
    }

    [Fact]
    public async Task ADelegateThatIsNotOneMethod_IsRefused()
    {
        await using var cluster = await Start(_ => () => { });

        var target = new MapCallTarget();
        Func<int, int> extension = target.Twice;

        Expression<Func<int, int>> add = number => number + 1;

        Action several = () => { };
        several += () => { };

        foreach (var handler in new Delegate[] { extension, add.Compile(), several })
            Assert.Throws<ArgumentException>(() => cluster.Server.MapCall("refused", handler));

        Assert.Null(cluster.Server.Calls["refused"]);
    }

    [Fact]
    public async Task TheConnection_IsGivenToAHandlerThatTakesIt()
        => Assert.Equal("Hi x from tester", await Call(
            _ => (string name, EpConnection connection) => $"Hi {name} from {connection.Session.RemoteIdentity}", "x"));

    [Fact]
    public async Task TheContext_IsGivenToAHandlerThatTakesIt()
    {
        await using var cluster = await Start(_ => (int number, InvocationContext context) =>
        {
            context.Chunk("step");
            return number + 1;
        });

        var chunks = new List<object>();
        var reply = cluster.Connection.Call("procedure", 2);
        reply.Chunk(chunks.Add);

        Assert.Equal(3, Convert.ToInt32(await Await(reply)));
        Assert.Equal(new object[] { "step" }, chunks);
    }

    [Fact]
    public async Task ATask_IsAwaited()
    {
        var ran = false;
        Assert.Null(await Call(_ => async () => { await Task.Delay(20); ran = true; }));
        Assert.True(ran);
    }

    [Fact]
    public async Task ATaskWithAResult_IsAwaited()
        => Assert.Equal("done", await Call(_ => async (int delay) => { await Task.Delay(delay); return "done"; }, 20));

    [Fact]
    public async Task AnAsyncReply_IsAwaited()
        => Assert.Equal("ready", await Call(_ => () =>
        {
            var reply = new AsyncReply<string>();
            Task.Delay(20).ContinueWith(_ => reply.Trigger("ready"));
            return reply;
        }));

    [Fact]
    public async Task AnEnumerable_IsPushedAsChunks()
    {
        await using var cluster = await Start(_ => (int count) => Enumerable.Range(0, count));

        var chunks = new List<int>();
        var reply = cluster.Connection.Call("procedure", 3);
        reply.Chunk(value => chunks.Add(Convert.ToInt32(value)));

        Assert.Null(await Await(reply));
        Assert.Equal(new[] { 0, 1, 2 }, chunks);
    }

    [Fact]
    public async Task AResource_IsReturned()
    {
        await using var cluster = await Start(c =>
        {
            var target = c.ServerWarehouse.Put("sys/target", new MapCallTarget { Value = 9 }).Wait();
            return () => target;
        });

        var remote = (EpResource)await Await(cluster.Connection.Call("procedure"));
        Assert.Equal(cluster.ServerWarehouse.GetLocalTypeDefByType(typeof(MapCallTarget)).Name,
            remote.Instance!.Definition.Name);
    }

    [Fact]
    public async Task ArgumentsByIndex_AndAnOptionalOneLeftOut_AreBound()
    {
        await using var cluster = await Start(_ => Describe);

        string Describe(string text, int number = 7) => $"{text}:{number}";

        Assert.Equal("a:7", await Await(cluster.Connection.Call("procedure", "a")));
        Assert.Equal("b:7", await Await(cluster.Connection.Call("procedure",
            new Map<byte, object> { [0] = "b" })));
        Assert.Equal("c:3", await Await(cluster.Connection.Call("procedure",
            new Map<byte, object> { [1] = 3, [0] = "c" })));
    }

    [Fact]
    public async Task AHandlerThatThrows_FailsTheCall()
    {
        var error = await Assert.ThrowsAsync<AsyncException>(
            () => Call(_ => (int _) => { throw new InvalidOperationException("Not today."); }, 1));

        Assert.Equal(ErrorType.Exception, error.Type);
        Assert.Contains("Not today.", error.Message);
    }

    [Fact]
    public async Task ANameThatIsNotRegistered_IsMethodNotFound()
    {
        await using var cluster = await Start(_ => () => { });

        var error = await Assert.ThrowsAsync<AsyncException>(() => Await(cluster.Connection.Call("other")));
        Assert.Equal(ExceptionCode.MethodNotFound, error.Code);
    }

    [Fact]
    public void AServerNotInAWarehouse_IsRefusedWithTheReason()
        => Assert.Contains("warehouse", Assert.Throws<InvalidOperationException>(
            () => new EpServer().MapCall("procedure", () => 1)).Message);
}
