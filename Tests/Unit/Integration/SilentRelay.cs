using System.Net;
using System.Net.Sockets;

namespace Esiur.Tests.Unit.Integration;

/// <summary>
/// A TCP relay in front of a node that can fall silent: it stops forwarding in both directions and
/// closes nothing, as a node that was suspended or a network that went away does. Connections it
/// silenced stay silent; after <see cref="Resume"/> new ones are forwarded again. It can also slow
/// either direction down to a rate.
/// </summary>
internal sealed class SilentRelay : IAsyncDisposable
{
    readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
    readonly CancellationTokenSource stopping = new();
    readonly int target;
    readonly List<Socket> sockets = new();
    volatile CancellationTokenSource silence = new();
    volatile bool silent;
    int accepted;

    public int Port { get; }

    /// <summary>Connections accepted so far, silent ones included.</summary>
    public int Accepted => Volatile.Read(ref accepted);

    /// <summary>Bytes a second taken from a client; 0 for no bound.</summary>
    public int UploadRate { get; set; }

    /// <summary>Bytes a second taken from the node; 0 for no bound.</summary>
    public int DownloadRate { get; set; }

    public SilentRelay(int target, bool silent = false)
    {
        this.target = target;
        this.silent = silent;
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = AcceptAsync();
    }

    public void FallSilent()
    {
        silent = true;
        silence.Cancel();
    }

    public void Resume()
    {
        silence = new CancellationTokenSource();
        silent = false;
    }

    async Task AcceptAsync()
    {
        while (!stopping.IsCancellationRequested)
        {
            Socket client;
            try { client = await listener.AcceptSocketAsync(stopping.Token); }
            catch { return; }

            lock (sockets) sockets.Add(client);
            Interlocked.Increment(ref accepted);

            // Accepted, and never answered.
            if (silent)
                continue;

            var node = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            client.NoDelay = true;
            if (UploadRate > 0)
                client.ReceiveBufferSize = node.SendBufferSize = 16 * 1024;
            lock (sockets) sockets.Add(node);
            await node.ConnectAsync(IPAddress.Loopback, target);

            var token = silence.Token;
            _ = PumpAsync(client, node, () => UploadRate, token);
            _ = PumpAsync(node, client, () => DownloadRate, token);
        }
    }

    static async Task PumpAsync(Socket from, Socket to, Func<int> rate, CancellationToken silence)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var read = await from.ReceiveAsync(buffer.AsMemory(), silence);
                if (read == 0)
                    break;
                await to.SendAsync(buffer.AsMemory(0, read), silence);
                if (rate() is > 0 and var bytes)
                    await Task.Delay(TimeSpan.FromSeconds(read / (double)bytes), silence);
            }
        }
        catch (OperationCanceledException)
        {
            return;   // silent: both sockets stay open
        }
        catch (Exception)
        {
        }

        from.Dispose();
        to.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        stopping.Cancel();
        listener.Stop();
        lock (sockets)
            foreach (var socket in sockets)
                socket.Dispose();
        return ValueTask.CompletedTask;
    }
}
