# Connections that die, close and reconnect

How a client `EpConnection` finds out that its node is gone, what closing it means, and when it is
opened again. Nothing here changes the wire: `KeepAlive` is the request of
`protocol-compatibility.md`. esiur-ts has the same document; "Differences from esiur-ts" lists
where this library does something else.

## Keep-alive

A connection can die without closing: the machine slept, the network changed, a NAT dropped the
mapping, the node was suspended. The transport then still looks open, and nothing arrives any more.
A client finds this out by asking. It sends `KeepAlive` every `KeepAliveInterval` and takes the
connection for lost when **nothing at all** arrives for `KeepAliveTime` after that.

| `EpConnection` and `EpConnectionContext` | Default | |
| --- | --- | --- |
| `KeepAliveInterval` | 30 s | From an answer to the next request. |
| `KeepAliveTime` | 30 s | The silence after a request that counts as a lost connection. |

Both are in seconds, 0 in either turns keep-alive off, and a change on an open connection takes
effect at once. With the defaults a dead connection is found within about a minute.

It is **on by default**, because without it a dead connection looks like a quiet one, and
`AutoReconnect` never runs. The cost is one small request and answer per interval. The settings
existed before, with a time of 10 s, but the timer was never started, so no client was protected.

* It is a lost connection like any other: pending requests fail with "Connection closed", leases
  and streams end, `OnClose` is raised, and a reconnect follows when `AutoReconnect` is on. The log
  (`EpConnection:KeepAlive`, `Warning`) says that the node fell silent.
* It runs on clients, from the end of the handshake, so also while a reconnect restores its
  resources. Before that, `AuthenticationTimeout` is the limit ("Opening").
* Only a node that lists the `KeepAlive` feature is asked. Every current library does.
* No other connection has a timer: not the ones a node accepts, nor a client with keep-alive off.
  It stops when the session ends, and does not keep a process running.

### What is not taken for a dead node

* **Anything received counts**, also a part of a packet: a large result on a slow link is one
  packet, handled only when all of it is there.
* **The socket writing out what was queued counts**: a request behind a large argument waits its
  turn. `TcpSocket`, `SSLSocket` and `FrameworkWebSocket` write at most 256 KiB at a time so that
  this is seen inside one long message. On a client's WebSocket a message above that goes out as
  fragments (RFC 6455, 5.4), which carry the same EP bytes; a node receives them as before.
* **This side being busy does not count against the node.** Handlers run on the thread that reads
  the connection; while one holds it, nothing is read.
* **A deadline that fires more than 2 s late** (the machine slept, the process was starved) says
  nothing about the node, which is asked again.

One case is left. What the operating system has already accepted from this side counts as written,
so a `KeepAlive` behind it waits for the link to carry it. A link slower than that buffer (up to a
few MiB) divided by `KeepAliveTime` needs a longer time.

### A node is silent while a synchronous function runs

A node runs a synchronous function on the thread that reads the connection, and reads no further
request of that connection until it returns; `KeepAlive` waits with them. A call of 3 s delays the
answer by 3 s. **Make `KeepAliveTime` longer than any synchronous function of the node runs**, or
make such a function asynchronous. This is why the default is 30 s and not 10. A node paused in a
debugger loses its clients in the same way.

Answering `KeepAlive` meanwhile was considered and not done. The request is not read off the
socket at all, so it takes a reader that goes on while a function runs: a second thread and a queue
between the two for every connection, a bound on that queue to keep the backpressure there is today
(a peer that sends faster than it is served fills its own buffers, not the node's memory), and care
for what the order of requests guarantees. That is a change of dispatch, not of keep-alive.

## Closing

`Close()` on a client is final. Pending requests fail, the status changes and `OnClose` is raised
before it returns, whether or not the peer answers; a WebSocket sends its close frame and gives up
on an answer in the background. An open in progress fails, and `AutoReconnect` does not open the
connection again. `Connect` and `Reconnect` still do, and `AutoReconnect` then works as before.

Only `Close()`, `Destroy()` and refused credentials end automatic reconnect. Every other end (the
node closed, the transport failed, the node fell silent, an attempt ran out of time) is followed by
an attempt every `ReconnectInterval` seconds.

## Opening

`AuthenticationTimeout` (30 s) limits each of the two steps of an open: the transport, including a
WebSocket upgrade that a node accepts and never answers, and the handshake. An attempt to a node
that accepts and stays silent therefore fails within that time, and with `AutoReconnect` the next
one follows. An attempt whose session dies while resources are being restored is not a reconnect:
`OnResumed` is not raised, and the next attempt restores them all.

## Restoring

After a reconnect the client reattaches every resource the application still holds, and the node
answers each with what changed meanwhile. `OnResumed` is raised when all of them are done.

- **Up to 64 requests wait for their answer at once**, or `ResourceAttachmentConfiguration.MaximumPendingAttachmentsPerConnection`
  if that is lower. A round trip is therefore paid once per 64 resources and not once per resource.
- **One that fails costs itself and not the others.** It is logged (`EpConnection`, `Warning`), stays
  suspended, and the next reconnect asks for it again. Two are not asked for again: one the node no
  longer has, and one whose state holds a record that breaks its rules (`tensor-quantized.md`).
- **A node with a lower limit** answers some with `AttachmentLimitExceeded`. Those are asked for
  again, one at a time, once the others are answered.
- **A reference to a resource that is being restored is the proxy the application holds**, also when
  the node was restarted and gives every resource another id. A value that refers to an id waits
  until the ids of all of them are known, and so do notifications and an attach the application asks
  for meanwhile.

Nothing of this changes the wire: it is `ReattachResource`, or `AttachResource` for a node without
the `Reattach` feature, as before.

## The node

A node keeps the session of a client that died (its subscriptions, its leases, its place in
`MaximumConnectionsPerIpAddress`) until its transport fails. By default:

| Transport | When a dead client is dropped |
| --- | --- |
| Native TCP | When something sent to it is not acknowledged (the operating system's limit: from tens of seconds to about 15 minutes), or by TCP keep-alive, after 2 hours by default. |
| ASP.NET Core | The same, with Kestrel's connection. `KeepAliveInterval` alone sends and expects nothing. |

That is unchanged. A node cannot tell a dead client from a quiet one that sends no keep-alive (a
client with it off, an earlier .NET or TypeScript build, Python and Go today), and dropping those
by default would break them. A node whose clients do send it, or answer a WebSocket ping, as every
WebSocket client does, sets a limit:

```csharp
// Native TCP: closed after 90 s without a byte in either direction, looked at every 30 s.
new EpServer { Timeout = 90, Clock = 30 }

// ASP.NET Core on .NET 9 or later: the host pings and drops a client that does not answer.
app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(30),
    KeepAliveTimeout = TimeSpan.FromSeconds(30),
});
```

`Timeout` counts what the node sends too, so a dead client that is sent updates is dropped by its
transport and not by this limit. It does not apply to connections ASP.NET Core supplies.

## Differences from esiur-ts

| | esiur-ts | here |
| --- | --- | --- |
| Units | milliseconds | seconds, as these properties had |
| A deadline that fires late | asked again once | asked again each time: no browser throttles timers here |
| A handler of this side holds the reader | cannot be told; the late timer covers it | the time does not count |
| `KeepAliveInterval` changed on an open connection | from the next request, or session | at once |
| Error of the requests that fail | `HostNotReachable` | "Connection closed", as at every close |
| The page is shown or the network returns | asked at once | no such signal; the interval finds it |
| Reconnect delays | backoff with jitter | `ReconnectInterval`, fixed |
