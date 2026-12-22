# Esiur for .NET

[![CI](https://github.com/esiur/esiur-dotnet/actions/workflows/ci.yml/badge.svg)](https://github.com/esiur/esiur-dotnet/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/Esiur.svg)](https://www.nuget.org/packages/Esiur)
[![License](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

Esiur is a distributed resource framework for building real-time services without
maintaining a separate RPC contract. A resource can expose properties, methods,
events, records, and related resources over the self-describing EP protocol.

Version 4 (now `4.0.0-beta.1`) focuses on a smaller public API, first-class ASP.NET Core hosting,
extensible authentication, authenticated encryption, bounded resource usage, and
predictable lifecycle behavior. The protocol remains designed for multiple
language implementations: wire concepts and protocol names stay consistent,
while each implementation can present idiomatic awaitables such as .NET
`AsyncReply<T>`, Dart `Future`, or JavaScript `Promise`.

## Highlights

- Live distributed properties, method calls, and events.
- Self-describing resource, record, enum, and type metadata.
- C# source generation with `[Resource]` and `[Export]`.
- Native TCP and ASP.NET Core WebSocket transports.
- Isolated `Warehouse` runtimes with memory, Entity Framework Core, and MongoDB stores.
- Multi-step authentication providers with initializer, responder, and dual identities.
- Password challenge-response and PPAP ML-KEM-768 authentication.
- AES-256-GCM encrypted records and protected post-authentication key rotation.
- Permissions, rate-control, auditing, parser limits, connection limits, and attachment limits.
- Graceful startup and shutdown that settle resource lifecycle operations.
- Files below 2 GiB as arguments and return values, streamed from and to disk by leases.

## Packages

All first-party packages share major version `4` to make compatibility clear.

| Package | Purpose | Target framework |
| --- | --- | --- |
| [`Esiur`](https://www.nuget.org/packages/Esiur) | Core runtime, EP protocol, stores, security, and source generator | .NET Standard 2.0 |
| [`Esiur.AspNetCore`](https://www.nuget.org/packages/Esiur.AspNetCore) | ASP.NET Core hosting, dependency injection, endpoint routing, and WebSockets | .NET 8 / .NET 10 |
| [`Esiur.Serving`](https://www.nuget.org/packages/Esiur.Serving) | Batching, queueing and load status for served models | .NET 8 / .NET 10 |
| [`Esiur.Stores.EntityCore`](https://www.nuget.org/packages/Esiur.Stores.EntityCore) | Entity Framework Core 10 resource store | .NET 10 |
| [`Esiur.Stores.MongoDB`](https://www.nuget.org/packages/Esiur.Stores.MongoDB) | MongoDB resource store | .NET 10 |
| [`Esiur.CLI`](https://www.nuget.org/packages/Esiur.CLI) | Generate typed C# models from a remote EP resource | .NET 10 tool |

The core runtime can be consumed by any compatible .NET Standard 2.0
application. Projects using the bundled source generator need a Roslyn 4.8 or
newer toolchain, such as .NET SDK 8 or newer. Building this repository requires
.NET SDK 10.

## Install

For an ASP.NET Core service:

```shell
dotnet add package Esiur.AspNetCore --version 4.0.0-beta.1
```

For the standalone runtime or a client:

```shell
dotnet add package Esiur --version 4.0.0-beta.1
```

## Define a resource

Mark the class `partial` so Esiur's source generator can implement the resource
lifecycle and generate exported properties from fields.

```csharp
using Esiur.Resource;

[Resource]
public partial class CounterResource
{
    [Export]
    int count;

    [Export]
    public event ResourceEventHandler<int>? Changed;

    [Export]
    public string Hello(string name) => $"Hello, {name}!";

    [Export]
    public int Increment()
    {
        Count++;
        Changed?.Invoke(Count);
        return Count;
    }
}
```

The private `count` field becomes the exported `Count` property. Assigning it
after the resource is attached publishes the modification to subscribed peers.
Methods and events explicitly marked with `[Export]` become part of the remote
definition.

## ASP.NET Core quick start

`Esiur.AspNetCore` is the recommended way to host Esiur in a web application.
The host owns startup and shutdown, while Esiur owns session authentication,
encryption, resource authorization, and the resource graph.

```csharp
using Esiur.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:8080");

builder.Services.AddEsiur(esiur =>
{
    esiur
        .AddMemoryStore("sys")
        .AddResource<CounterResource>("sys/counter")
        .AllowAnonymous()             // Development only.
        .IncludeExceptionMessages();  // Development only.
});

var app = builder.Build();

var webSockets = new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(30),
    // .NET 9 and later: drop a client that no longer answers.
    KeepAliveTimeout = TimeSpan.FromSeconds(30),
};
webSockets.AllowedOrigins.Add("http://localhost:8080");

app.UseWebSockets(webSockets);
app.MapEsiur("/esiur");

await app.RunAsync();
```

`AddEsiur` registers one host-managed `Warehouse` and `EpServer`. Resources are
constructed through dependency injection, configuration is validated at host
startup, and active WebSockets are drained or aborted before resources are
terminated during shutdown.

The endpoint returned by `MapEsiur` supports normal ASP.NET Core conventions:

```csharp
app.MapEsiur("/esiur")
    .RequireAuthorization("EsiurUpgrade")
    .RequireRateLimiting("EsiurHandshakes");
```

ASP.NET Core authorization protects the HTTP upgrade only. It does not replace
Esiur authentication or per-resource authorization.

## Connect a .NET client

Use the logical `ep://` resource URL and select the WebSocket transport with an
`EpConnectionContext`:

```csharp
using Esiur.Protocol;
using Esiur.Resource;

var client = new Warehouse();

dynamic counter = await client.Get<IResource>(
    "ep://localhost:8080/sys/counter",
    new EpConnectionContext
    {
        WebSocketUri = new Uri("ws://localhost:8080/esiur"),
    });

Console.WriteLine(await counter.Hello("Ada"));
Console.WriteLine(await counter.Increment());

await client.Close();
```

The `ep://` URL identifies the logical connection and resource path;
`WebSocketUri` identifies the transport endpoint. Esiur automatically requests
the case-sensitive `EP` WebSocket subprotocol.

With `AutoReconnect = true` a lost connection is opened again until `Close()` is
called. A client also finds a connection that died without closing, by default
within about a minute: see [Connections that die, close and
reconnect](docs/connection-state.md).

Each `Get` of an `ep://` URL opens its own connection; Esiur does not reuse an
open one, because the context (identity, authentication, encryption, transport)
decides what a connection may do. To resolve several resources, open the
connection once and ask it for each path, which also stays within the server's
per-address connection limits:

```csharp
var connection = await client.Get<EpConnection>(
    "ep://localhost:8080",
    new EpConnectionContext { WebSocketUri = new Uri("ws://localhost:8080/esiur") });

dynamic counter = await connection.Get("sys/counter");
dynamic other = await connection.Get("sys/other");
```

For native TCP, omit `WebSocketUri`. Esiur uses port `51018` when the logical
URL omits a port:

```csharp
dynamic counter = await client.Get<IResource>(
    "ep://localhost/sys/counter");
```

## Standalone hosting

Applications that do not use ASP.NET Core can compose the runtime directly.
`Warehouse` is the root container for stores, resources, protocol handlers,
security providers, policies, and lifecycle state.

```csharp
using Esiur.Protocol;
using Esiur.Resource;
using Esiur.Stores;

var warehouse = new Warehouse();

await warehouse.Put("sys", new MemoryStore());
await warehouse.Put("sys/counter", new CounterResource());
await warehouse.Put("sys/server", new EpServer
{
    AllowUnauthorizedAccess = true, // Development only.
});

await warehouse.Open();

try
{
    await Task.Delay(Timeout.InfiniteTimeSpan);
}
finally
{
    await warehouse.Close();
}
```

Use a separate `Warehouse` for each isolated server or client runtime. Avoid
relying on the static default Warehouse in applications that host more than one
Esiur environment.

## Files

A file is a `UInt8` tensor moved by a lease: the reader asks for 1 MiB regions
under a window, and neither side holds the whole file
([docs/file-transfer.md](docs/file-transfer.md)). A function that receives one
declares `TensorLease<byte>` with a size limit and copies it; a function that
sends one returns a `TensorSource` read from disk on demand.

```csharp
[Export]
public async AsyncReply<string> Upload(string name,
    [MaximumBytes(50 * 1024 * 1024)] TensorLease<byte> content)
{
    var path = PathFor(name);                     // the application's path, never the peer's
    try
    {
        using (var file = File.Create(path))
            await content.CopyToAsync(file);
        return path;
    }
    catch { File.Delete(path); throw; }           // the caller gave up: TransferFailed
}

[Export]
public TensorSource Download(string name) => TensorLease.FromFile(PathFor(name));
```

A .NET caller passes `TensorLease.FromFile(path)` as the argument, and reads a
download with `_InvokeLeased` and `CopyToAsync`; `EpCallOptions.LeaseProgress`
reports an upload's progress. Declare `[MaximumBytes]` on every lease
parameter: nothing else bounds it, and the library logs a warning without it.

## Resource revisions and historical events

Esiur uses one ordered cursor for every observable change made by a resource:

```text
(generation UUID, resource-wide revision)
```

Property modifications and event occurrences share this sequence. Notifications
also carry their original UTC recording time. A new generation means that the
producer cannot continue the previous sequence, so consumers must replace their
snapshot instead of comparing revisions from the two generations.

Mark an event with `[Historical]` when disconnected consumers must be able to
replay it. Ordinary events remain live-only and do not grow the retained journal.

```csharp
[Export, Historical]
public event ResourceEventHandler<ReadingRecord>? Reading;

var checkpoint = remote.Instance.Cursor;
await remote.OnFromAsync("Reading", checkpoint, value =>
{
    var reading = (ReadingRecord)value;
    // Persist the reading, then save the cursor received through
    // remote.Instance.EventOccurred.
});
```

`EpResource.QueryJournal(...)` supports bounded queries by cursor, time, entry
kind, and member. `OnFromAsync(...)` atomically replays retained occurrences and
then continues with live delivery. Each consumer owns its checkpoint; the source
does not delete an event merely because one client received it. Reconnect uses
the per-event checkpoint automatically, and returns `CursorExpired` if retention
can no longer satisfy the requested position.

The resource's owning store controls retention through `IResourceJournalStore`.
The bundled memory, temporary, and current EntityCore adapters use a bounded
10,000-entry process-local journal per resource. A deployment requiring replay
across producer restarts must use a durable implementation of that interface.

These cursors are part of the attach, reattach, subscribe, notification, and
journal request shapes of EP protocol version 2. All communicating peers must
speak the same protocol version.

## Authentication and encryption

Anonymous access is opt-in. Production services should omit `AllowAnonymous`,
register an authentication provider, register an encryption provider, and
require encryption.

The ASP.NET Core password shortcut accepts precomputed Esiur credentials from
an application-owned cache or account store:

```csharp
using Esiur.AspNetCore;
using Esiur.Security.Authority.Providers;
using Esiur.Security.Cryptography;

var credentials =
    new Dictionary<(string Domain, string Identity), PasswordHash>();

builder.Services.AddEsiur(esiur =>
{
    esiur
        .AddMemoryStore("sys")
        .AddResource<CounterResource>("sys/counter")
        .UsePasswordAuthentication((identity, domain) =>
            credentials.TryGetValue((domain, identity), out var credential)
                ? credential
                : null)
        .UseEncryption(new AesEncryptionProvider())
        .RequireEncryption()
        .AllowWebSocketOrigins("https://app.example.com");
});
```

Create a `PasswordHash` once during enrollment with
`PasswordAuthenticationProvider.CreateCredential(passwordBytes)`. Clear the
plaintext bytes after use and protect the stored verifier like a password: it
is sufficient to authenticate through the `password-sha3-v1` protocol if
stolen.

Esiur 4 currently includes these canonical protocol names:

| Protocol | Role |
| --- | --- |
| `password-sha3-v1` | Simple password challenge-response for initializer, responder, or dual identity authentication |
| `token-sha3-v1` | A session token in place of the password, after one password sign-in (initializer identity) |
| `ppap-mlkem768-v1` | ML-KEM-768 authentication with password-derived or static identities |
| `aes-gcm` | AES-256-GCM record protection derived from the authenticated session key |

Use `ppap-mlkem768-v1` for passwords. Whoever records a `password-sha3-v1` handshake, or
starts one, can guess the password offline, and its session key follows from the password;
it remains for peers that have nothing else, and a server accepts it only when
`AllowedAuthenticationProviders` names it. A TypeScript node speaks PPAP as well.

The authentication provider abstraction supports multi-message handshakes.
PPAP uses that pipeline for initializer, responder, or dual identity
authentication and supports password-derived Argon2id identities as well as
static ML-KEM identities. Password registrations use a versioned nonce and
encapsulation key. Successful rotation is performed only through a dedicated
exchange after encryption is active, preventing the registration nonce from
becoming a permanent network identifier. Persistent PPAP registration stores
must implement atomic compare-and-rotate behavior.

### Session tokens

A client that must stay signed in across reconnects and page reloads without
keeping the password signs in once, asks for a session token, and connects with
the token from then on ([docs/session-token.md](docs/session-token.md)). The
token's secret never crosses the wire: both sides derive it from the session key
of the password session, and the node keeps only a verifier. Tokens expire,
can be renewed, and can be revoked one by one or all at once for an account;
revoking closes the sessions opened with them.

```csharp
// Node: next to the password provider (ASP.NET Core: esiur.UseSessionTokens(store)).
var tokens = new SessionTokenAuthenticationProvider(
    new InMemorySessionTokenStore(),
    new SessionTokenOptions { MaximumLifetime = TimeSpan.FromDays(14) });
warehouse.RegisterAuthenticationProvider(tokens);
server.AllowedAuthenticationProviders = new[]
{
    PasswordAuthenticationProvider.ProtocolName,
    SessionTokenAuthenticationProvider.ProtocolName,
};

// Client, once, on a password session:
SessionToken token = await connection.RequestToken(TimeSpan.FromHours(8), "laptop");
// keep token.Id, token.Secret and token.Expiry; forget the password

// Client, from then on:
var ep = await client.Get<EpConnection>("ep://example.com", new EpConnectionContext
{
    AuthenticationMode = AuthenticationMode.InitializerIdentity,
    Domain = "example.com",
    AuthenticationProvider = new SessionTokenCredentialProvider(token),
    AutoReconnect = true,
});

SessionToken renewed = await ep.RenewToken();   // the old one stops working
await ep.RevokeToken();                         // sign out: the node closes the session
```

On the node a token session's `RemoteIdentity` is the account, `Session.TokenId`
is the token, and the token's attributes (`SetAttributes`) are in
`Session.Variables`. On the password session that asked for it, the token is
`Session.IssuedTokenId`; set `CloseIssuingSessionOnRevoke` when revoking should
close that session too. Call `tokens.RevokeAll(identity, domain)` when a password
changes. The store is as sensitive as a password table, and a durable one must
answer `Find` from memory or a cache: it runs during the handshake.

Applications with custom protocols can implement `IAuthenticationProvider` and
register the provider through `UseAuthentication`. Protocol names are exact and
case-sensitive; Esiur does not negotiate legacy aliases.

## Entity Framework Core 10

`Esiur.Stores.EntityCore` integrates Esiur resource materialization and paths
with EF Core 10.

```shell
dotnet add package Esiur.Stores.EntityCore --version 4.0.0-beta.1
dotnet add package Microsoft.EntityFrameworkCore.Sqlite --version 10.0.10
```

Configure the database provider first, then attach the `EntityStore` with the
typed `UseEsiur` extension:

```csharp
using Esiur.Resource;
using Esiur.Stores.EntityCore;
using Microsoft.EntityFrameworkCore;

var warehouse = new Warehouse();
var store = await warehouse.Put("database", new EntityStore());

DbContextOptions<AppDbContext>? options = null;
options = new DbContextOptionsBuilder<AppDbContext>()
    .UseSqlite("Data Source=app.db")
    .UseEsiur(store, () => new AppDbContext(options!))
    .Options;

await warehouse.Open();

await using var db = new AppDbContext(options);
await db.Database.EnsureCreatedAsync();
var device = await db.Devices.AddResourceAsync(new Device { Name = "sensor-1" });
```

```csharp
using System.ComponentModel.DataAnnotations;
using Esiur.Resource;
using Microsoft.EntityFrameworkCore;

[Resource]
public partial class Device
{
    [Key, Export]
    int id;

    [Export]
    string name = string.Empty;
}

public sealed class AppDbContext(DbContextOptions<AppDbContext> options)
    : DbContext(options)
{
    public DbSet<Device> Devices => Set<Device>();
}
```

The repository test suite runs a complete SQLite schema, insert,
materialization, and Warehouse lookup cycle. PostgreSQL through Npgsql and
MySQL through Oracle's EF provider are also checked for model creation and SQL
translation without requiring external database servers.

## Generate typed client models

EP is self-describing, so clients can work dynamically or generate strongly
typed models. Install the CLI as a .NET tool:

```shell
dotnet tool install --global Esiur.CLI --version 4.0.0-beta.1
esiur --endpoint "ep://localhost" generate typescript sys/counter --out counter.ts
```

`esiur generate typescript <path> [--out <file>]` writes TypeScript stubs for a
remote resource's definition (TypeScript is the only generator target today);
without `--out` it writes to standard output. A function that streams is typed
`AsyncStreamReply<T>`, to be read with `for await`. The CLI also browses and inspects
resources (`query`, `describe`, `get`) and keeps connection profiles (`login`,
`profile`); passwords are prompted for or read with `--password-stdin`, never
taken on the command line. See [`Tools/Esiur.CLI/README.md`](Tools/Esiur.CLI/README.md)
or `esiur --help`. In C#, the `[Resource]` source generator and dynamic proxies
cover typed access without a generation step.

## Runtime limits and security defaults

`WarehouseConfiguration` bounds work performed on untrusted input. The default
configuration includes limits for:

- Packet size, decoded allocation size, collection items, and type-metadata depth.
- Attached and pending resources per connection.
- Concurrent connections and connection attempts globally and per IP address.
- Encrypted record size.
- Repeated rate-control denials.

ASP.NET Core hosting also provides per-connection and host-wide pending
WebSocket send limits. Configure these for the expected workload rather than
disabling them:

```csharp
builder.Services.AddEsiur(esiur => esiur
    .AddMemoryStore("sys")
    .AddResource<CounterResource>("sys/counter")
    .LimitPendingWebSocketSendBytes(2 * 1024 * 1024)
    .LimitTotalPendingWebSocketSendBytes(256L * 1024 * 1024)
    .ConfigureWarehouse(configuration =>
    {
        configuration.Connections.MaximumConnections = 500;
        configuration.Connections.MaximumConnectionsPerIpAddress = 20;
        configuration.Connections.MaximumConnectionAttempts = 2_000;
    }));
```

When deploying behind a reverse proxy, trust only known proxy addresses and
apply forwarded headers before `UseWebSockets` and `MapEsiur`. Browser origin
checks, ASP.NET Core endpoint authorization, Esiur session authentication, and
resource permissions are separate layers and should be configured together.

## Build and test

The repository is pinned to .NET SDK 10:

```shell
dotnet restore Esiur.sln
dotnet build Esiur.sln --configuration Release
dotnet test Esiur.sln --configuration Release
dotnet list Esiur.sln package --vulnerable --include-transitive
```

The main automated suite covers packet parsing, serialization, authentication,
PPAP registration rotation, encrypted records, resource attachment limits,
connection admission, WebSockets, ASP.NET Core hosting, Warehouse lifecycle,
and EF Core provider integration.

### Building packages locally

`dotnet pack` builds each project before packing it:

```shell
dotnet pack Libraries/Esiur/Esiur.csproj -c Release -o artifacts/nuget
dotnet pack Integrations/Esiur.AspNetCore/Esiur.AspNetCore.csproj -c Release -o artifacts/nuget
dotnet pack Stores/Esiur.Stores.EntityCore/Esiur.Stores.EntityCore.csproj -c Release -o artifacts/nuget
```

Add `-p:Version=4.0.0-local.1` to give a local build its own version, and use
the output folder as a package source (`dotnet add package Esiur --source
artifacts/nuget --version 4.0.0-local.1`). `dotnet build` no longer writes
packages; the projects used to set `GeneratePackageOnBuild`, which made
`dotnet pack` skip compiling and pack whatever was left in `bin`.

## Version 4 compatibility

Version 4 is an intentional compatibility boundary:

- All distributed first-party packages use major version `4`.
- Peers speak EP protocol version 2 and refuse a peer of another protocol
  version during the handshake ([`docs/protocol-compatibility.md`](docs/protocol-compatibility.md)).
- ASP.NET Core applications use `AddEsiur` and `MapEsiur` instead of the legacy integration.
- Authentication and encryption providers negotiate canonical protocol names without aliases.
- EntityCore targets .NET 10 and EF Core 10.
- Legacy packet and hosting APIs are not retained as compatibility shims.

Within the 4.x family, minor and patch package versions may advance
independently. Consumers should keep the same major version across Esiur
packages. [`CHANGELOG.md`](CHANGELOG.md) lists the changes of each release.

## Migrating from 2.x

| 2.x | 4.x |
| --- | --- |
| The static `Warehouse` | A `Warehouse` instance: `var warehouse = new Warehouse();` then `warehouse.Put`, `warehouse.Get`, `warehouse.Open`, `warehouse.Close`. Use one per isolated runtime. |
| `Warehouse.PutTemplate`, `TypeTemplate` | `warehouse.RegisterLocalTypeDef`, `TypeDef` (`LocalTypeDef` for local types); `warehouse.GetLocalTypeDefByType(type)` finds one. |
| `DistributedServer`, `DistributedConnection`, `DistributedResource` | `EpServer`, `EpConnection`, `EpResource` |
| `IResource.Trigger(ResourceTrigger)` | `IResource.Handle(ResourceOperation, IResourceContext)` |
| `IMembership` on the server | Authentication providers (`IAuthenticationProvider`, `PasswordAuthenticationProvider`, PPAP) registered with `warehouse.RegisterAuthenticationProvider` and allowed by `EpServer.AllowedAuthenticationProviders`; anonymous sessions only with `EpServer.AllowUnauthorizedAccess`. A provider's `Login(Session)` can refuse a session. |
| `iip://host/path`, WebSocket subprotocol `iip` | `ep://host/path`, WebSocket subprotocol `EP` (exact case) |
| Default port `10518` | Default port `51018` |
| ASP.NET Core `app.UseEsiur(...)` middleware | `builder.Services.AddEsiur(...)` and `app.MapEsiur("/esiur")` (see [`Integrations/Esiur.AspNetCore`](Integrations/Esiur.AspNetCore/README.md)); an EF Core store with `services.AddEntityStore<TContext>(...)` |
| `Map<KT, VT>.FromDictionary(dictionary)` | Still there, and `new Map<KT, VT>(dictionary)`; both copy the entries, as `Map` is a `Dictionary` now. |
| `[Annotation("a", "b", ...)]` with several lines | `[Annotation(key, value)]` is a key and a value now; use one `[Annotation(key, value)]` per key (`AllowMultiple`), or a single `[Annotation("line 1\nline 2")]`. Two unkeyed annotations on one member collide. |

Values encoded by the 2.x codec cannot be read by 4.x, and record type ids are
assigned per process, so they are not stable across processes or restarts. Do
not use the Esiur codec as a database or file storage format: store data in
your own schema (for example through `Esiur.Stores.EntityCore`) and let Esiur
carry it on the wire.

## License

Esiur is available under the [MIT License](LICENSE).
