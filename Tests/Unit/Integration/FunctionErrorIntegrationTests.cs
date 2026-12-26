using Esiur.Core;
using Esiur.Protocol;
using Esiur.Resource;

namespace Esiur.Tests.Unit.Integration;

/// <summary>
/// An exported function that throws is answered with what <c>ExceptionLevel</c> allows of the
/// error, and never with the call's arguments.
/// </summary>
[Collection("Integration")]
public class FunctionErrorIntegrationTests
{
    const string Secret = "secret-argument-value";

    [Fact]
    public async Task WithMessages_TheClientGetsTheExceptionMessage_ButNotTheArguments()
    {
        // What Esiur.AspNetCore's IncludeExceptionMessages() allows.
        var error = await CallFailing(ExceptionLevel.Code | ExceptionLevel.Message);

        Assert.Equal(ErrorType.Exception, error.Type);
        Assert.Equal("The message was not found.", error.Message);
        Assert.DoesNotContain(Secret, error.Message);
        Assert.DoesNotContain("Arguments", error.Message);
    }

    [Fact]
    public async Task WithCodesOnly_TheClientGetsNoMessage_AndNotTheArguments()
    {
        // Esiur.AspNetCore's default.
        var error = await CallFailing(ExceptionLevel.Code);

        Assert.Equal(ErrorType.Exception, error.Type);
        Assert.DoesNotContain("The message was not found.", error.Message);
        Assert.DoesNotContain(Secret, error.Message);
        Assert.DoesNotContain("Arguments", error.Message);
    }

    [Fact]
    public async Task ARaisedAsyncException_KeepsItsCode()
    {
        await using var cluster = await Start(ExceptionLevel.Code);
        var remote = (EpResource)await Get(cluster);

        var error = await Failure(remote._Invoke(Index(remote, nameof(FailingFunctionResource.Refuse)),
            new object[] { Secret }));

        Assert.Equal(ExceptionCode.NotAllowed, error.Code);
        Assert.DoesNotContain(Secret, error.Message);
    }

    [Fact]
    public async Task WithCodesOnly_APublicMessageIsSent_AndNoOther()
    {
        Func<Exception, string> names = ex => ex is InvalidOperationException ? "message_missing" : null;
        var named = await CallFailing(ExceptionLevel.Code, names);
        Assert.Equal(ErrorType.Exception, named.Type);
        Assert.Equal("message_missing", named.Message);

        var other = await CallFailing(ExceptionLevel.Code, ex => ex is TimeoutException ? "late" : null);
        Assert.DoesNotContain("late", other.Message);
        Assert.DoesNotContain("The message was not found.", other.Message);
    }

    [Theory]
    [InlineData(nameof(FailingFunctionResource.Refuse))]
    [InlineData(nameof(FailingFunctionResource.FindLater))]
    public async Task APublicMessage_IsAskedWithTheErrorItself(string function)
    {
        Exception asked = null;
        await using var cluster = await Start(ExceptionLevel.Code, ex => { asked = ex; return "public"; });
        var remote = (EpResource)await Get(cluster);

        var error = await Failure(remote._Invoke(Index(remote, function), new object[] { Secret }));

        Assert.Equal("public", error.Message);
        Assert.Equal(function == nameof(FailingFunctionResource.Refuse) ? "Refused." : "Not found later.", asked.Message);
        Assert.Null(asked.InnerException);
    }

    [Fact]
    public async Task APublicMessageThatThrows_SendsNothing()
    {
        var error = await CallFailing(ExceptionLevel.Code, _ => throw new InvalidOperationException("broken hook"));

        Assert.Equal(ErrorType.Exception, error.Type);
        Assert.DoesNotContain("broken hook", error.Message);
        Assert.DoesNotContain("The message was not found.", error.Message);
    }

    static async Task<AsyncException> CallFailing(ExceptionLevel level, Func<Exception, string> publicMessage = null)
    {
        await using var cluster = await Start(level, publicMessage);
        var remote = (EpResource)await Get(cluster);

        return await Failure(remote._Invoke(Index(remote, nameof(FailingFunctionResource.Find)),
            new object[] { Secret }));
    }

    static Task<IntegrationCluster> Start(ExceptionLevel level, Func<Exception, string> publicMessage = null)
        => IntegrationCluster.StartAsync(
            async warehouse => await warehouse.Put("sys/failing", new FailingFunctionResource()),
            serverCreated: server => { server.ExceptionLevel = level; server.PublicErrorMessage = publicMessage; })
            .WaitAsync(TimeSpan.FromSeconds(10));

    static Task<IResource> Get(IntegrationCluster cluster)
        => Task.Run(async () => (IResource)await cluster.Connection.Get("sys/failing"))
            .WaitAsync(TimeSpan.FromSeconds(5));

    static ushort Index(EpResource remote, string function)
        => remote.Instance.Definition.GetFunctionDefByName(function).Index;

    static async Task<AsyncException> Failure(AsyncReply reply)
    {
        var completion = new TaskCompletionSource<AsyncException>(TaskCreationOptions.RunContinuationsAsynchronously);
        reply.Then(_ => completion.TrySetException(new Xunit.Sdk.XunitException("The call succeeded.")));
        reply.Error(ex => completion.TrySetResult(ex));
        return await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }
}

[Resource]
public partial class FailingFunctionResource
{
    [Export]
    public string Find(string query) => throw new InvalidOperationException("The message was not found.");

    [Export]
    public async AsyncReply<string> FindLater(string query)
    {
        await Task.Yield();
        throw new InvalidOperationException("Not found later.");
    }

    [Export]
    public string Refuse(string query)
        => throw new AsyncException(ErrorType.Exception, (ushort)ExceptionCode.NotAllowed, "Refused.");
}
