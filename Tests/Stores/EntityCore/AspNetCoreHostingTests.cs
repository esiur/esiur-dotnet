using System.ComponentModel.DataAnnotations;
using System.Net;
using Esiur.AspNetCore;
using Esiur.Core;
using Esiur.Data;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Security.Authority.Providers;
using Esiur.Stores.EntityCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Esiur.Tests.EntityCore;

/// <summary>
/// An <see cref="EntityStore"/> hosted by ASP.NET Core through <c>AddEsiur</c>: the host puts the
/// store in the Warehouse and opens it, and a remote client attaches a stored resource by its link.
/// </summary>
public sealed class AspNetCoreHostingTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task AddEsiur_HostsAnEntityStore_AndARemoteClientAttachesByLink()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development,
        });
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));

        builder.Services.AddEntityStore<MailDbContext>((_, options) => options.UseSqlite(connection));
        builder.Services.AddEsiur(esiur => esiur
            .AddMemoryStore("sys")
            .AddResource("ent", services => services.GetRequiredService<EntityStore>())
            .AllowAnonymous());

        await using var application = builder.Build();
        application.UseWebSockets();
        application.MapEsiur("/esiur");

        // A context, and its options, may be built before the host put the store in the Warehouse.
        var factory = application.Services.GetRequiredService<IDbContextFactory<MailDbContext>>();
        await using (var schema = await factory.CreateDbContextAsync())
            await schema.Database.EnsureCreatedAsync();

        await application.StartAsync().WaitAsync(Timeout);

        var store = application.Services.GetRequiredService<EntityStore>();
        Assert.True(store.Initialized);

        HostedMessage added;
        await using (var db = await factory.CreateDbContextAsync())
            added = await db.Messages.AddResourceAsync(new HostedMessage { Subject = "Hello" });

        Assert.Equal($"ent/{nameof(HostedMessage)}/{added.Id}", added.Instance!.Link);

        var warehouse = application.Services.GetRequiredService<Warehouse>();
        Assert.Same(added, await warehouse.Get<IResource>(added.Instance.Link));

        var address = new Uri(Assert.Single(application.Services
            .GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses));

        var client = new Warehouse();
        try
        {
            var ep = await Task.Run(async () => await client.Get<EpConnection>(
                $"ep://{address.Host}:{address.Port}",
                new EpConnectionContext
                {
                    AuthenticationMode = AuthenticationMode.None,
                    WebSocketUri = new UriBuilder(address) { Scheme = "ws", Path = "/esiur" }.Uri,
                })).WaitAsync(Timeout);

            var remote = await Task.Run(async () => (IResource)await ep.Get(added.Instance.Link))
                .WaitAsync(Timeout);

            Assert.NotNull(remote);
            Assert.Equal("Hello", remote.Instance!.GetPropertyValueOrDefault(nameof(HostedMessage.Subject)));
        }
        finally
        {
            await client.Close();
            await application.StopAsync().WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task SessionTokens_WithPasswordsAndAnEntityStore_SignInAgainWithoutThePassword()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development,
        });
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));

        var password = new byte[] { 7, 7, 7, 7 };
        var credential = PasswordAuthenticationProvider.CreateCredential(password);
        var tokens = new InMemorySessionTokenStore();

        builder.Services.AddEntityStore<MailDbContext>((_, options) => options.UseSqlite(connection));
        builder.Services.AddEsiur(esiur => esiur
            .AddMemoryStore("sys")
            .AddResource("ent", services => services.GetRequiredService<EntityStore>())
            .UsePasswordAuthentication((identity, domain) => identity == "ana" && domain == "mail" ? credential : null)
            .UseSessionTokens(tokens, options => options.CanIssue = (session, request) =>
            {
                request.Attributes = new Map<string, object> { ["actingAs"] = "shared-inbox" };
                return true;
            }));

        await using var application = builder.Build();
        application.UseWebSockets();
        application.MapEsiur("/esiur");

        var factory = application.Services.GetRequiredService<IDbContextFactory<MailDbContext>>();
        await using (var schema = await factory.CreateDbContextAsync())
            await schema.Database.EnsureCreatedAsync();

        await application.StartAsync().WaitAsync(Timeout);

        HostedMessage added;
        await using (var db = await factory.CreateDbContextAsync())
            added = await db.Messages.AddResourceAsync(new HostedMessage { Subject = "Hello" });

        var address = new Uri(Assert.Single(application.Services
            .GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses));
        var webSocket = new UriBuilder(address) { Scheme = "ws", Path = "/esiur" }.Uri;
        var server = application.Services.GetRequiredService<EpServer>();

        var passwordClient = new Warehouse();
        passwordClient.RegisterAuthenticationProvider(new ClientPassword(password));
        var tokenClient = new Warehouse();

        try
        {
            var signIn = await Task.Run(async () => await passwordClient.Get<EpConnection>(
                $"ep://{address.Host}:{address.Port}",
                new EpConnectionContext
                {
                    AuthenticationMode = AuthenticationMode.InitializerIdentity,
                    Identity = "ana",
                    Domain = "mail",
                    WebSocketUri = webSocket,
                })).WaitAsync(Timeout);

            var token = await Task.Run(async () => await signIn.RequestToken(TimeSpan.FromHours(8), "test"))
                .WaitAsync(Timeout);
            signIn.Destroy();

            var ep = await Task.Run(async () => await tokenClient.Get<EpConnection>(
                $"ep://{address.Host}:{address.Port}",
                new EpConnectionContext
                {
                    AuthenticationMode = AuthenticationMode.InitializerIdentity,
                    Domain = "mail",
                    AuthenticationProvider = new SessionTokenCredentialProvider(token),
                    WebSocketUri = webSocket,
                })).WaitAsync(Timeout);

            var session = server.Connections.Select(x => x.Session).Single(x => x?.TokenId == token.Id);
            Assert.Equal("ana", session.RemoteIdentity);
            Assert.Equal("shared-inbox", session.Variables["actingAs"]);

            var remote = await Task.Run(async () => (IResource)await ep.Get(added.Instance!.Link))
                .WaitAsync(Timeout);
            Assert.Equal("Hello", remote.Instance!.GetPropertyValueOrDefault(nameof(HostedMessage.Subject)));
        }
        finally
        {
            await passwordClient.Close();
            await tokenClient.Close();
            await application.StopAsync().WaitAsync(Timeout);
        }
    }

    sealed class ClientPassword(byte[] password) : PasswordAuthenticationProvider
    {
        public override byte[] GetSelfCredential(string identity, string domain, string hostname)
            => identity == "ana" ? (byte[])password.Clone() : null!;
    }

    [Fact]
    public async Task LoadingAResource_BeforeTheStoreIsOpen_FailsWithAClearError()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddEntityStore<MailDbContext>((_, options) => options.UseSqlite(connection));
        await using var provider = services.BuildServiceProvider();

        var factory = provider.GetRequiredService<IDbContextFactory<MailDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync("INSERT INTO Messages (Subject) VALUES ('early')");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => db.Messages.FirstAsync());
        Assert.Contains("open Warehouse", exception.Message);
    }

    sealed class MailDbContext(DbContextOptions<MailDbContext> options) : DbContext(options)
    {
        public DbSet<HostedMessage> Messages => Set<HostedMessage>();
    }
}

public class HostedMessage : IResource
{
    [Key]
    public int Id { get; set; }

    [Export]
    public virtual string Subject { get; set; } = string.Empty;

    public Instance? Instance { get; set; }

    public event DestroyedEvent? OnDestroy;

    public AsyncReply<bool> Handle(ResourceOperation operation, IResourceContext? context = null) => new(true);

    public void Destroy() => OnDestroy?.Invoke(this);
}
