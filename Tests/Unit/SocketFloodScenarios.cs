using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Esiur.Net;
using Esiur.Net.Sockets;

namespace Esiur.Tests.Unit;

/// <summary>
/// A peer that always has more to say: each read of the socket ends at once, with the bytes that
/// wait already. Run by <see cref="StackProbe"/>, each in a process of its own.
/// </summary>
internal static class SocketFloodScenarios
{
    sealed class Receiver : INetworkReceiver<ISocket>
    {
        public readonly TaskCompletionSource Enough = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long Expected, Received;
        public int Reads;
        public bool Failed;

        public void NetworkReceive(ISocket sender, NetworkBuffer buffer)
        {
            Reads++;
            foreach (var value in buffer.Read() ?? Array.Empty<byte>())
                Failed |= value != (byte)(Received++ % 251);

            // Work enough for the next bytes to arrive.
            Thread.SpinWait(200);

            if (Received >= Expected)
                Enough.TrySetResult();
        }

        public void NetworkClose(ISocket sender) { }
        public void NetworkConnect(ISocket sender) { }
    }

    public static async Task Run(string transport, int reads)
    {
        const int size = 8192;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        var accepted = await listener.AcceptSocketAsync();
        accepted.ReceiveBufferSize = size;

        var receiver = new Receiver { Expected = (long)size * reads };
        Stream stream = client.GetStream();
        ISocket socket;

        if (transport == "tls")
        {
            using var key = RSA.Create(2048);
            using var made = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            var secure = new SslStream(stream, false, (_, _, _, _) => true);
            var certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
            socket = new SSLSocket(accepted, certificate, true) { Receiver = receiver };
            var begun = Task.Run(socket.Begin);
            await secure.AuthenticateAsClientAsync("localhost");
            Assert.True(await begun);
            stream = secure;
        }
        else
        {
            socket = new TcpSocket(accepted) { Receiver = receiver };
        }

        var flood = Task.Run(async () =>
        {
            var block = new byte[251 * 1024];
            for (var i = 0; i < block.Length; i++)
                block[i] = (byte)(i % 251);

            for (long sent = 0; sent < receiver.Expected; sent += block.Length)
                await stream.WriteAsync(block);
        });

        if (transport != "tls")
        {
            await Task.Delay(50);
            socket.Begin();
        }

        await receiver.Enough.Task.WaitAsync(TimeSpan.FromSeconds(90));
        await flood;
        Assert.False(receiver.Failed, "The bytes came out of order.");
        Console.WriteLine($"{receiver.Reads} reads");
        socket.Destroy();
        listener.Stop();
    }
}
