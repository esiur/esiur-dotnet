using Esiur.Core;
using Esiur.Data.Types;
using Esiur.Net.Packets;
using Esiur.Protocol;
using Esiur.Resource;

namespace Esiur.Tests.Unit.Integration;

[Resource]
public partial class RefusedChunkModel
{
    [Export]
    public int Returns(InvocationContext context)
    {
        context.Chunk(RefusedChunkIntegrationTests.Large);
        return 1;
    }
}

// A chunk the peer's limits refuse is answered with ParserLimitExceeded, which ends the call: the
// caller gets that one ending reply, whatever the function does next.
[Collection("Integration")]
public class RefusedChunkIntegrationTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    internal static readonly byte[] Large = new byte[200 * 1024];

    /// <summary>Starts a call on a connection whose client refuses <see cref="Large"/>, and checks how it ends.</summary>
    /// <param name="finish">Lets the function go on once the caller has the error.</param>
    static async Task AssertOneEndingReply(
        Func<IntegrationCluster, Task<AsyncReply>> call,
        Action? finish = null)
    {
        await using var cluster = await IntegrationCluster.StartAsync(
            async warehouse => await warehouse.Put("sys/model", new RefusedChunkModel()),
            populateClient: warehouse =>
            {
                warehouse.Configuration.Parser.MaximumAllocationSize = 64 * 1024;
                warehouse.Configuration.Parser.MaximumPacketSize = 128 * 1024;
                return Task.CompletedTask;
            }).WaitAsync(Timeout);

        var reply = await call(cluster);

        var error = await Assert.ThrowsAsync<AsyncException>(
            () => Task.Run(async () => await reply).WaitAsync(Timeout));
        Assert.Equal(ErrorType.Exception, error.Type);
        Assert.Equal(ExceptionCode.ParserLimitExceeded, error.Code);

        finish?.Invoke();
        await Task.Delay(300);

        // Nothing is sent about the call after its ending reply.
        Assert.Equal(new[] { EpPacketReply.ExecutionError }, Replies(cluster));

        // The call is over on both ends, and the connection goes on.
        cluster.Server.MapCall("after", () => 5);
        Assert.Equal(5, Convert.ToInt32(await Task.Run(async () => await cluster.Connection.Call("after")).WaitAsync(Timeout)));
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IntegrationCluster, List<EpPacketReply>> Sent = new();

    static void Capture(IntegrationCluster cluster)
    {
        var sent = Sent.GetOrCreateValue(cluster);

        cluster.Server.Connections.First().PacketSent = packet =>
        {
            if (packet.Length > 0 && packet[0] >> 6 == 2)
                lock (sent)
                    sent.Add((EpPacketReply)(packet[0] & 0x1F));
        };
    }

    static EpPacketReply[] Replies(IntegrationCluster cluster)
    {
        var sent = Sent.GetOrCreateValue(cluster);
        lock (sent)
            return sent.ToArray();
    }

    static Task AssertOneEndingReply(Delegate handler, Action? finish = null)
        => AssertOneEndingReply(cluster =>
        {
            cluster.Server.MapCall("procedure", handler);
            Capture(cluster);
            return Task.FromResult(cluster.Connection.Call("procedure"));
        }, finish);

    [Fact]
    public Task AFunctionThatReturns()
        => AssertOneEndingReply((InvocationContext context) =>
        {
            context.Chunk(Large);
            return 1;
        });

    [Fact]
    public Task AFunctionThatThrows()
        => AssertOneEndingReply(int (InvocationContext context) =>
        {
            context.Chunk(Large);
            throw new InvalidOperationException("later");
        });

    [Fact]
    public Task AFunctionOfAResource()
        => AssertOneEndingReply(async cluster =>
        {
            var remote = (EpResource)await Task.Run(async () => await cluster.Connection.Get("sys/model"));
            var index = remote.Instance!.Definition.GetFunctionDefByName("Returns").Index;
            Capture(cluster);
            return remote._Invoke(index, Array.Empty<object>());
        });

    [Fact]
    public Task ATaskThatCompletesLater()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        return AssertOneEndingReply(async (InvocationContext context) =>
        {
            context.Chunk(Large);
            await gate.Task;
            return 1;
        }, gate.SetResult);
    }

    [Fact]
    public Task ATaskThatFailsLater()
    {
        var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        return AssertOneEndingReply(async (InvocationContext context) =>
        {
            context.Chunk(Large);
            return await gate.Task;
        }, () => gate.SetException(new InvalidOperationException("later")));
    }

    [Fact]
    public Task AnAsyncReplyThatCompletesLater()
    {
        var reply = new AsyncReply<int>();

        return AssertOneEndingReply(() =>
        {
            Task.Delay(50).ContinueWith(_ => reply.TriggerChunk(Large));
            return reply;
        }, () => reply.Trigger(1));
    }

    [Fact]
    public Task AnAsyncReplyThatFailsLater()
    {
        var reply = new AsyncReply<int>();

        return AssertOneEndingReply(() =>
        {
            Task.Delay(50).ContinueWith(_ => reply.TriggerChunk(Large));
            return reply;
        }, () => reply.TriggerError(new InvalidOperationException("later")));
    }

    [Fact]
    public Task AFunctionThatGoesOnSending_SendsNothingMore()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        return AssertOneEndingReply(async (InvocationContext context) =>
        {
            context.Chunk(Large);
            await gate.Task;
            context.Chunk(Large);
            context.Chunk("small");
            context.Progress(1, 2);
            context.Warning(1, "late");
        }, gate.SetResult);
    }

    [Fact]
    public Task APushStreamThatSendsBeforeItStarts()
        => AssertOneEndingReply([Stream(StreamMode.Push)] (InvocationContext context) =>
        {
            context.Chunk(Large);
            return new AsyncReply<int>(1);
        });
}
