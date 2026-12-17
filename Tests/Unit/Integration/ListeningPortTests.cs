using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Esiur.Core;
using Esiur.Net.Http;
using Esiur.Net.Sockets;
using Esiur.Net.Tcp;
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Security.Authority;
using Esiur.Stores;

namespace Esiur.Tests.Unit.Integration;

/// <summary>
/// A listener has its port to itself on Windows, and gives it back when it is closed, also while
/// its clients are still connected.
/// </summary>
[Collection("Integration")]
public class ListeningPortTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    static ISocket Listen(bool tls, IPAddress address, int port)
        => tls ? new SSLSocket(new IPEndPoint(address, port), Certificate.Value)
            : new TcpSocket(new IPEndPoint(address, port));

    static readonly Lazy<X509Certificate2> Certificate = new(() =>
    {
        using var key = RSA.Create(2048);
        return new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASecondListener_OnATakenPort_FailsOnWindows(bool tls)
    {
        if (!OperatingSystem.IsWindows())
            return;

        foreach (var (first, second) in new[]
                 {
                     (IPAddress.Loopback, IPAddress.Loopback),
                     (IPAddress.Any, IPAddress.Any),
                     (IPAddress.Any, IPAddress.Loopback),
                     (IPAddress.Loopback, IPAddress.Any),
                 })
        {
            var listener = Listen(tls, first, 0);
            try
            {
                var port = listener.LocalEndPoint.Port;

                // Windows words it as "access denied" where the addresses differ.
                var error = Assert.Throws<SocketException>(() => Listen(tls, second, port));
                if (first.Equals(second))
                    Assert.Equal(SocketError.AddressAlreadyInUse, error.SocketErrorCode);
                else
                    Assert.Contains(error.SocketErrorCode,
                        new[] { SocketError.AddressAlreadyInUse, SocketError.AccessDenied });
            }
            finally
            {
                listener.Close();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnotherProgram_CannotShareThePortOfAListener_OnWindows(bool tls)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var listener = Listen(tls, IPAddress.Any, 0);
        try
        {
            foreach (var address in new[] { IPAddress.Any, IPAddress.Loopback })
            {
                using var other = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                other.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                Assert.Throws<SocketException>(() => other.Bind(new IPEndPoint(address, listener.LocalEndPoint.Port)));
            }
        }
        finally
        {
            listener.Close();
        }
    }

    static (IResource Server, Func<bool> IsRunning) Create(string kind, ushort port)
    {
        switch (kind)
        {
            case "ep":
                var ep = new EpServer { Port = port, AllowUnauthorizedAccess = true };
                return (ep, () => ep.IsRunning);
            case "tcp":
                var tcp = new TcpServer { Port = port };
                return (tcp, () => tcp.IsRunning);
            default:
                var http = new HttpServer { Port = port };
                return (http, () => http.IsRunning);
        }
    }

    static async Task<(Warehouse Warehouse, IResource Server, Func<bool> IsRunning)> Host(string kind, ushort port)
    {
        var warehouse = new Warehouse();
        await warehouse.Put("sys", new MemoryStore());
        var (server, isRunning) = Create(kind, port);
        await warehouse.Put("sys/server", server);
        return (warehouse, server, isRunning);
    }

    [Theory]
    [InlineData("ep")]
    [InlineData("tcp")]
    [InlineData("http")]
    public async Task AServer_OnATakenPort_FailsToOpenWithTheError_AndOpensOnceThePortIsFree(string kind)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var port = TestPorts.Next();
        var first = await Host(kind, port);
        var second = await Host(kind, port);
        try
        {
            await first.Warehouse.Open();
            Assert.True(first.IsRunning());

            var error = await Assert.ThrowsAnyAsync<Exception>(async () => await second.Warehouse.Open());
            var socketError = Assert.IsType<SocketException>(error is AsyncException ? error.InnerException : error);
            Assert.Equal(SocketError.AddressAlreadyInUse, socketError.SocketErrorCode);
            Assert.False(second.IsRunning());
            Assert.True(first.IsRunning());

            await first.Warehouse.Close();
            Assert.False(first.IsRunning());

            // Nothing of the failed open is left that keeps the server from opening now.
            await second.Warehouse.Close();
            Assert.True(await second.Warehouse.Open());
            Assert.True(second.IsRunning());
        }
        finally
        {
            try { await first.Warehouse.Close(); } catch { }
            try { await second.Warehouse.Close(); } catch { }
        }
    }

    [Theory]
    [InlineData("ep")]
    [InlineData("tcp")]
    [InlineData("http")]
    public async Task AServer_ReopensOnItsPortAtOnce_WithClientsThatStayConnected(string kind)
    {
        var port = TestPorts.Next();
        var host = await Host(kind, port);
        var clients = new List<Socket>();

        async Task ConnectClients()
        {
            for (var i = 0; i < 5; i++)
            {
                var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                clients.Add(client);
                await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(Timeout);
            }
        }

        try
        {
            await host.Warehouse.Open();

            for (var round = 0; round < 5; round++)
            {
                // None of them closes its end, or reads that the server closed.
                await ConnectClients();
                Assert.True(await host.Warehouse.Close());
                Assert.False(host.IsRunning());

                Assert.True(await host.Warehouse.Open());
                Assert.True(host.IsRunning());
            }

            // A reload closes and opens the listener in one step.
            await ConnectClients();
            Assert.True(await host.Server.Handle(ResourceOperation.SystemReloading));
            Assert.True(host.IsRunning());
            await ConnectClients();
        }
        finally
        {
            foreach (var client in clients)
                client.Dispose();
            try { await host.Warehouse.Close(); } catch { }
        }
    }

    [Fact]
    public async Task ANode_ReopensOnItsPort_AndServesNewClients_AfterBeingClosedWithOneConnected()
    {
        var port = TestPorts.Next();
        var host = await Host("ep", port);
        var clients = new List<Warehouse>();

        async Task<EpConnection> Connect()
        {
            var warehouse = new Warehouse();
            clients.Add(warehouse);
            return await Task.Run(async () => await warehouse.Get<EpConnection>($"ep://localhost:{port}",
                new EpConnectionContext { AuthenticationMode = AuthenticationMode.None })).WaitAsync(Timeout);
        }

        try
        {
            await host.Warehouse.Open();

            for (var round = 0; round < 3; round++)
            {
                var connection = await Connect();
                Assert.True(connection.IsConnected);

                Assert.True(await host.Warehouse.Close());
                Assert.True(await host.Warehouse.Open());
            }

            Assert.True((await Connect()).IsConnected);
        }
        finally
        {
            foreach (var client in clients)
                try { await client.Close(); } catch { }
            try { await host.Warehouse.Close(); } catch { }
        }
    }
}
