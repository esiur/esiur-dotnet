using Esiur.Core;

namespace Esiur.Net.Sockets;

/// <summary>
/// A socket that can queue a buffer without copying it. The caller gives the buffer up: nothing
/// changes it after the call, so the socket may keep the array itself. This is how a packet
/// shared by many connections is queued once per connection and copied by none of them.
/// </summary>
internal interface IOwnedSendSocket
{
    AsyncReply<bool> SendOwnedAsync(byte[] message);
}

/// <summary>A socket that bounds the data it holds unsent.</summary>
internal interface IBoundedSendSocket
{
    long MaximumPendingSendBytes { get; }

    /// <summary>Bytes queued and not written yet: what the sender guard of lease reads looks at.</summary>
    long PendingSendBytes { get; }
}
