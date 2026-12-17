using System.Net;
using System.Net.Sockets;

namespace Esiur.Tests.Unit.Integration;

/// <summary>
/// Ports for the listeners of the tests. Several test processes may run at once, and a port that a
/// probe finds free may be taken by another of them before the server binds it. So a process claims
/// ports in blocks, with a file that it keeps open until it ends, and gives out each port once. The
/// ports are below the range the system gives to outgoing connections, so that a server which is
/// stopped and started again finds its port free.
/// </summary>
internal static class TestPorts
{
    const int First = 14400;
    const int BlockSize = 500;
    const int Blocks = 35;

    static readonly object Gate = new();
    static readonly List<FileStream> Claims = new();
    static int _block = -1;
    static int _next;
    static int _end;

    public static ushort Next()
    {
        lock (Gate)
        {
            while (true)
            {
                if (_next == _end)
                    ClaimBlock();

                var port = _next++;
                if (IsFree(port))
                    return (ushort)port;
            }
        }
    }

    static void ClaimBlock()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "esiur-test-ports"));

        while (++_block < Blocks)
        {
            try
            {
                Claims.Add(new FileStream(Path.Combine(folder.FullName, $"{_block}.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            }
            catch (IOException)
            {
                continue; // another test process has it
            }

            _next = First + _block * BlockSize;
            _end = _next + BlockSize;
            return;
        }

        throw new InvalidOperationException("No block of ports is left for this test process.");
    }

    /// <summary>Whether no other application of this computer has the port.</summary>
    static bool IsFree(int port)
    {
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            probe.ExclusiveAddressUse = true;
            probe.Bind(new IPEndPoint(IPAddress.Any, port));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
