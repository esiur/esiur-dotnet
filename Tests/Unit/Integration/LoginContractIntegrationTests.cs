using Esiur.Core;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;

namespace Esiur.Tests.Unit.Integration;

/// <summary>
/// <see cref="IAuthenticationProvider.Login(Session)"/> is asked after the handshake and before the
/// session is usable; <c>false</c>, an error or a fault refuses the session.
/// </summary>
[Collection("Integration")]
public class LoginContractIntegrationTests
{
    [Fact]
    public async Task ServerLoginFalse_RefusesTheSession()
    {
        var provider = new LoginServerProvider(_ => new AsyncReply<bool>(false));

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => Start(provider));

        Assert.Contains("Authentication error.", exception.Message);
        Assert.Equal(1, provider.Logins);
        Assert.Equal("tester", provider.LastIdentity);
        Assert.Equal(0, provider.Logouts);
    }

    [Fact]
    public async Task ServerLoginThrowing_RefusesTheSession()
    {
        var provider = new LoginServerProvider(_ => throw new InvalidOperationException("account locked"));

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => Start(provider));

        // The provider's reason is not sent to the peer.
        Assert.DoesNotContain("account locked", exception.Message);
        Assert.Equal(1, provider.Logins);
    }

    [Fact]
    public async Task ServerLoginFaulted_RefusesTheSession()
    {
        var provider = new LoginServerProvider(_ =>
        {
            var reply = new AsyncReply<bool>();
            reply.TriggerError(new InvalidOperationException("store unavailable"));
            return reply;
        });

        await Assert.ThrowsAnyAsync<Exception>(() => Start(provider));
        Assert.Equal(1, provider.Logins);
    }

    [Fact]
    public async Task ServerLoginAnsweredLater_EstablishesAfterTheAnswer()
    {
        var provider = new LoginServerProvider(session =>
        {
            var reply = new AsyncReply<bool>();
            _ = Task.Delay(200).ContinueWith(_ => reply.Trigger(true));
            return reply;
        });

        await using var cluster = await Start(provider);

        Assert.True(cluster.Connection.Session.Authenticated);
        Assert.NotNull(await cluster.Connection.Get("sys/item"));
        Assert.Equal(1, provider.Logins);
    }

    [Fact]
    public async Task ClientLoginFalse_FailsTheOpen()
    {
        var client = new LoginClientProvider(new AsyncReply<bool>(false));

        await Assert.ThrowsAnyAsync<Exception>(() => IntegrationCluster.StartAsync(
            async warehouse => await warehouse.Put("sys/item", new RateLimitedResource()),
            clientAuthenticationProvider: client).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(1, client.Logins);
    }

    static Task<IntegrationCluster> Start(LoginServerProvider provider)
        => IntegrationCluster.StartAsync(async warehouse =>
        {
            warehouse.RegisterAuthenticationProvider(provider);
            await warehouse.Put("sys/item", new RateLimitedResource());
        }, registerServerAuthenticationProvider: false).WaitAsync(TimeSpan.FromSeconds(10));

    sealed class LoginServerProvider(Func<Session, AsyncReply<bool>> login) : TestServerAuthProvider
    {
        public int Logins;
        public int Logouts;
        public string? LastIdentity;

        public override AsyncReply<bool> Login(Session session)
        {
            Interlocked.Increment(ref Logins);
            LastIdentity = session.RemoteIdentity;
            return login(session);
        }

        public override AsyncReply<bool> Logout(Session session)
        {
            Interlocked.Increment(ref Logouts);
            return base.Logout(session);
        }
    }

    sealed class LoginClientProvider(AsyncReply<bool> answer) : TestClientAuthProvider
    {
        public int Logins;

        public override AsyncReply<bool> Login(Session session)
        {
            Interlocked.Increment(ref Logins);
            return answer;
        }
    }
}
