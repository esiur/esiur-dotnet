# Release notes

## Unreleased

Fixes from a security review. The wire encoding is unchanged.

- **A dynamic `Map` (TDU `0x46`) is read.** The library wrote one and had no parser for it, so a
  message that held one, such as a plain map from esiur-ts, esiur-python or esiur-dart, failed
  with `NotSupportedException`. It is decoded to a `Map<object, object>`, resources in it
  included. A null key, or a key without a value, is refused with `InvalidDataException`; of a
  repeated key the last value holds, as in the other libraries. `MaximumCollectionItems` counts
  its keys and its values, as when one is sent.
- **A connection that closes while a resource changes no longer throws into the code that
  changed it.** `EpConnection` read its `Instance` after the warehouse had cleared it, so setting a
  property or raising an event could throw `NullReferenceException`, and the connections attached
  after the closing one missed the change. The same holds for a resource removed meanwhile.
- **Whether a member may be null no longer depends on which type was defined last.**
  `Tru.FromType` gives every caller of a warehouse the same object for a type, and the
  definitions of properties, events and functions set their nullable flags on it. Whether a
  `string` may be null was then, for every member in the warehouse, what the last definition
  had written. `Tru` has `Copy`, and the definitions copy before they set a flag.
- **`EpServer.PublicErrorMessage`** (`PublicErrorMessages(...)` in ASP.NET Core) names the errors
  whose text a peer may read while `ExceptionLevel` leaves messages out: it is given the
  exception and answers the text to send, or null. Without it nothing changes.
- **Security, breaking: `BurstRatePolicy` counts an account, not a connection.** A peer had a
  full allowance on each connection it opened, and a new one by reconnecting. `Partition` is
  `RatePartition.Peer` by default: the account on however many connections, or the address of
  a peer that did not authenticate. `Address` and `Connection` are the others;
  `MaximumPartitions` (65536) bounds the table.
- **Security: `EpServer.AllowedOrigins`.** A page on any site can open a WebSocket to a server
  its visitor can reach. With a list, an upgrade from another origin is answered 403; any
  origin by default, and a client that sends none is accepted. The ASP.NET Core endpoint has
  its own check already.
- **Security: an `HttpServer` filter that does not answer at once is waited for by 64 requests
  at most** (`MaximumWaitingFilters`), each for `FilterTimeout`. Every waiting request holds a
  thread; past the limit a request is answered 503. A filter that answers at once is unaffected.
- A request to `EpServer` that is not a WebSocket upgrade is closed after its 400.
- **Security, breaking: a connection a node opens serves nothing unless asked to.** The node it
  is opened to could attach to whatever the connecting warehouse holds, the resources of its
  other connections included, by trying ids in turn. Requests that concern resources are now
  answered `NotAllowed` on such a connection; type definitions, the leases of the node's own
  calls, stream control and keep-alives are served as before. `EpConnectionContext.ServeRequests`
  (and `EpConnection.ServeRequests`) turns serving on for a peer that is meant to call back.
  Connections a server accepts are unchanged.
- **Security, breaking: a resource link is resolved by the peer that sent it.** A node resolved a
  link it received in its own warehouse: a local path reached a resource without a permission
  check, and a link written as a URL had the node open a connection to that host. It now asks the
  sender, as a TypeScript node does. `CreateResource` no longer follows a URL in its path either.
- **Security: a value header past the end of its container is missing data.** A record, tuple or
  typed map that held fewer values than it declared was read on into what followed it.
- **Security: a failed connection does not end a listener.** An error of `Accept` that concerns one
  connection, or a shortage of handles, stopped a server from accepting until it was restarted.
- **Security: a relayed event is unsubscribed only by a peer that subscribed to it.**
- **Security, breaking: `MongoDBStore.Remove` is not exported.** A peer deletes a resource with a
  `DeleteResource` request, which asks the permissions managers.
- **Security: generated proxies take no code from the node they are generated from.** The C#
  generators refuse a type, member or argument name that is not an identifier and write constant
  values as literals; `esiur generate typescript` quotes such a name.
- **Security: the types made for received type metadata are bounded.** A typed list, map or tuple
  of a shape that no definition of the node has made the runtime create a type it never frees, so
  a peer could use up memory with shapes. `Parser.MaximumWireTypes` limits them, at 4096 for the
  process by default; a shape past it is refused, those seen before are not.
- **Security: a relayed event is subscribed once for all the peers that want it.** A second peer
  subscribing to it was refused, and the first to unsubscribe ended it for the others and for the
  listeners of the node itself. A peer that detaches or disconnects now gives up its part too.
- **Security: `HttpServer` limits its connections and the time a request takes.**
  `MaximumConnections` (8192) refuses connections past it, and `RequestTimeout` (30 seconds)
  closes one that does not send a whole request in time, however slowly it sends it. `0` turns
  either off.
- **Security: every manager of an `EntityStore` guards its entities.** Only the first was given to
  them, so a permissions manager added after another manager was never asked.
- **Security, breaking: an error tells a peer its code and its message, not where it was thrown.**
  `ExceptionLevel` of a server, a connection and a connection context no longer includes `Source`
  and `Trace` by default. Set them where a stack trace is wanted, such as during development.
- **Security: a handshake has one Initialize.** A second one on the same connection ends it.
- **Security: `MongoDBStore` makes only resource types from a stored class name.**
- **Security, breaking: `esiur` refuses an `eps://` endpoint.** It was dialed as `ep://`, without
  TLS. Use `wss://` for TLS.
- **Security: a name that has no account is challenged as one that has.** `password-sha3-v1`
  answered an unknown name with a failure at once and a known one with a challenge, which told a
  peer which names exist. An unknown name now gets a salt of its own and fails where a wrong
  password fails. `DecoySaltLength` of the provider is the length of that salt, 16 by default: set it to
  the length of the salts of the real accounts. The salt lasts as long as the process does.
- **Security: a connection may have 1,024 calls in progress.** One past that is answered
  `RateLimitExceeded`. `Connections.MaximumCallsPerConnection` sets the limit; `0` turns it off.
- **Security: a Warehouse keeps at most 16,384 type definitions from peers.** It keeps each one
  for as long as it lives. `Parser.MaximumRemoteTypeDefs` sets the limit.

## 4.0.0-beta.1 (2026-12-21)

The first 4.0 version on NuGet. It is 4.0.0-preview.3 with one security fix, and the wire encoding
is unchanged. Coming from 3.2, read the sections of the 4.0 previews below as well: they hold what
is new in 4.0, and "Migration notes" at the end of the one of 4.0.0-preview.2 says what an
application has to change. A version range sorts `beta` before `preview`, so an application on a 4.0
preview has to name this version.

- **Security, breaking: a peer cannot write a read-only property.** A node took a write to a
  property marked `[ReadOnly]` or `[Export(PropertyPermission.Read)]` that has a setter, and a
  region write to the latter. It now answers both with `ReadOnlyProperty` (29), a relay included,
  after the permission check. A resource property whose setter is less accessible than its getter
  (`private set`) or is `init` is now read-only too, in its definition as well; export it with
  `PropertyPermission.ReadWrite` to let peers write it. So is one that an override declares
  read-only. Local code and stores set these properties as before.

## 4.0.0-preview.3 (2026-12-17)

Stream messages in the form 4.0.0 keeps, relays that pass on what a call sends, and a faster restore
after a reconnect. Streams do not work between this version and 4.0.0-preview.2: upgrade a node and
its clients together.

- **Breaking for 4.0 previews.** Two messages of a stream are lists now (`docs/stream-items.md`), so
  that they can be given more items later without another break: the reply `Chunk` is `[Value]`
  instead of the bare item, and the request `PullStream` is `[Execution]` instead of the bare
  callback id. It stays protocol version 2, so a connection with 4.0.0-preview.2 or earlier is **not**
  refused, but its streams fail: a client of the other version gets a `ParseError`, a cast error, or,
  where the item is itself a list or its type is dynamic, a wrong value with no error at all.
  Upgrade a node and its clients together. Calls that do not stream are not affected, unless
  the function sends chunks of its own. An application changes nothing: the same functions,
  `InvocationContext.Chunk(value)` and `await foreach`.
- **A `Chunk` that is no such list ends its request** with `ParseError` ("A stream item must be a list
  that starts with its value."), and a `PullStream` that is none is answered `ParseError` ("PullStream
  must be a list that starts with the callback id of the stream."). The connection stays open. Items
  after the first are ignored.
- An item costs 2 to 4 bytes more, so one within 4 bytes of the peer's packet limit, which passed
  before, now ends its stream with `ParserLimitExceeded`.
- **The shared conformance fixture has stream vectors**: `streamItems`, `streamItemRejects`, `pulls`
  and `pullRejects`, 25 entries.
- **A relay passes on the chunks of a call that is not a stream.** What the function sent with
  `InvocationContext.Chunk` was dropped at the relay, and only the result arrived.
- **A stream whose item the caller cannot read is stopped at the node.** Only the caller's end failed
  before, so the function stayed open at the node until the connection closed. The caller now
  sends `TerminateExecution` for it, as it does when it leaves a stream early.
- **The result or error of a call comes after its chunks**, also when a chunk waits for the definition
  of its type to be fetched. It could overtake them, and they were then delivered after the end.
- **A reconnect restores resources many at a time** (docs/connection-state.md, "Restoring"): up to 64
  reattaches wait for their answer at once, where each waited for the one before it. On a link with a
  long round trip this was most of the time a reconnect took. No wire change.
- **One resource that cannot be restored no longer ends the restore.** A refused attach, for
  instance, left every resource after it suspended, while `OnResumed` was raised all the same. It is
  logged now, the others are restored, and the next reconnect asks for it again.
- **A restored value that refers to another restored resource holds the proxy the application has.**
  When that one came later in the restore, the reference was to a second proxy of it.
- **On Windows a listener has its port to itself.** `EpServer`, `TcpServer` and `HttpServer` set
  `ReuseAddress`, with which Windows let a second server, or another program, listen on the same port
  without an error, and take its connections. The second one now fails to open with a
  `SocketException` (`AddressAlreadyInUse`, or `AccessDenied` where one of the two listens on all
  addresses and the other on one). A server still opens again on its port at once, also when it was
  closed with clients connected. Nothing changes on Linux and macOS.

## 4.0.0-preview.2 (2026-12-16)

Files, session tokens, call deadlines and cancellation, ragged and quantized tensors, model
serving, and connections that notice when their peer is gone. The wire encoding is meant to be the
one of 4.0.0. "Migration notes" at the end of this section says what an application has to change.

- **A long list no longer ends the process.** The reader of a typed list whose items are not numbers
  (strings, records, enums, lists, resources), and of a typed map, called itself for every item, so
  a list of 1,500 strings as an argument ended the node with a stack overflow, and one as a result
  the client. It is a loop now, and reads a list of 100 strings in a third of the time. The limit is
  `MaximumCollectionItems` again. No wire change.
- **A peer can no longer end a process with nested values, before it authenticated either.** About
  2,000 lists inside one another, a packet of a few KB, did so in any request, and in the
  authentication headers of a node that allows no anonymous access. A value is now refused as above
  a parser limit (`ParserLimitExceeded`) when it is nested deeper than the new
  `ParserConfiguration.MaximumValueDepth`: 128 levels by default, 0 for no limit, and never deeper
  than the stack of the thread holds. No wire change.
- **Bytes that are already there, and replies that complete one another, take no stack.** A socket
  (TCP and TLS) called itself for every read that completed at once, and a chain of some thousand
  replies, such as resources that refer to one another, was completed inside one call. Both could
  end the process. A callback of such a chain may run on a thread of the pool.
- **A value that contains itself is refused when it is sent**, with an `InvalidOperationException`,
  as is one nested too deep to compose. It ended the process. A function that returns one answers
  its caller with the error.
- **A value whose type the peer does not know fails its call.** When a type definition could not be
  fetched for a value or an item of a list, the error was dropped and the call was never answered.
- **An empty file is a file** (docs/file-transfer.md). A `TensorLease<T>` parameter refused a tensor of
  no elements ("A tensor without elements has no head"), so an empty file could not be uploaded, and
  an empty `TensorSource` in a field of a returned record arrived as null, with an
  `InvalidCastException` in the node's log. Both arrive as an empty tensor now. No wire change.
- **Streams work through a relay** (docs/call-deadline.md, "Streams through a relay"). A call of a
  stream function of a relayed resource was never answered: the caller waited for ever, or until its
  deadline. The relay now passes the items, the end and an error of the next node on as they come,
  and `PullStream`, `HaltExecution`, `ResumeExecution` and `TerminateExecution` to it.
- **A static function of a relayed type can be called through a relay.** A relay answered
  `StaticCall` for a type it holds from another node with `MethodNotFound`, so a static function
  called on a proxy failed there. The relay now sends the call on, streams, deadlines, cancels and
  leases included, and the managers of the relayed resource judge it as they judge `InvokeFunction`.
  No wire change.
- **A record received without a class of its own can be sent.** Sending a dynamic `Record` threw
  `NullReferenceException`, so a client could not pass a record it had received as an argument, and
  a relay without the class could not serve a resource that holds one: attaching it failed. A
  `Record` is now written as the type it arrived as, its fields by name in the order of its
  definition: in arguments, results, properties, events and streams, inside other records and in
  lists, a `List<Record>` and a field declared `IRecord` included. No wire change.
- **A relay no longer mixes up the types of nodes that share a domain name.** A client with no domain
  of its own gives the host name it dialled, so an origin and a client both on `localhost`, or of
  one domain, looked like one node to the relay: a resource that refers to a record or enum type
  could not be attached through it (`TypeDef not found`), and a record could arrive as another type
  with the same id. A type is now taken for the peer's own when that connection received it, and
  only the domain of a node this side dialled says whose types they are. No wire change.
- **The shared conformance fixture has session token vectors**, read by
  `TensorConformanceFixtureTests` and `SessionTokenIntegrationTests` in place of hand-copied ones.

- **`esiur version` prints the whole version**, `4.0.0-preview.2` and not `4.0.0`.
- **`esiur generate typescript` types a stream function as `AsyncStreamReply<T>`**, imported from
  `esiur`, instead of `PromiseLike<T>`, so `for await` over a call of it compiles. It needs esiur-ts
  4.0.0-preview.2, whose proxies return one. Generate the stubs of a resource that streams again.
- **A client finds a connection that died without closing** (docs/connection-state.md). The
  keep-alive timer was created and never started, so a client whose node was suspended, or whose
  network went away, stayed `Connected` for ever and `AutoReconnect` did nothing. A client now sends
  `KeepAlive` every `KeepAliveInterval` (30 s) and takes the connection for lost when nothing at all
  arrives for `KeepAliveTime`, whose default is now 30 s instead of 10: a node answers nothing on a
  connection while a synchronous function runs. Pending requests fail, streams and leases end, and
  the client reconnects when `AutoReconnect` is on. Data received, data still being written, and time
  spent in this side's own handlers do not count as silence. Both settings are also on
  `EpConnectionContext`; 0 turns it off. **A client of a node whose synchronous functions run longer
  than 30 s must raise `KeepAliveTime`.** No wire change.
- **`Close()` on a client is final, and ends it at once.** A connection with `AutoReconnect` that the
  application closed was opened again after `ReconnectInterval`; now only `Connect` or `Reconnect`
  does that. The end is handled before `Close()` returns, also for a WebSocket whose peer does not
  answer, which took up to 4 s; a `Close()` while the connection opens, or waits to reconnect, ends
  that too.
- **An open that a node never answers ends.** A WebSocket upgrade that was accepted and not answered
  had no limit, so one such reconnect attempt stopped reconnecting for good. `AuthenticationTimeout`
  now limits opening the transport too.
- **Reconnecting survives more failures.** A node that accepted and dropped the connection at once
  could end automatic reconnect, and a session lost while its resources were being restored raised
  `OnResumed` and left a resource behind.
- **A node hears of every client that leaves.** For a client that had completed its handshake and
  closed, `EpServer.ConnectionDisconnected` was not raised, and on the native listener its place in
  `MaximumConnections` and `MaximumConnectionsPerIpAddress` (64) was not given back, so a node
  refused an address after enough reconnects.

- **Files as arguments and return values** (docs/file-transfer.md). `TensorLease.FromFile(path)`
  and `TensorLease.FromStream(stream, length, leaveOpen)` give a `TensorSource`: a rank-1 `UInt8`
  value an owner leases without loading it, answering each `GetLeaseRegion` by reading that range.
  Return one from a function (declare `TensorSource`) or pass one as an argument; it is never
  copied (`LeaseCopies` does not apply), counts 0 bytes against `MaximumLeasedBytes`, and is
  closed when its last lease ends. A source of 0 bytes is sent inline; a read that fails at the
  source is answered `TransferFailed` and ends the lease. `TensorSource.Progress` and
  `EpCallOptions.LeaseProgress` report the furthest byte served. Nothing on the wire changes: a
  lease from a file is the same packets as one from memory.
- **`TensorLease<byte>.CopyToAsync(stream, progress, cancellationToken)` and `AsStream()`.** Copy
  a lease to a stream in order, under the connection's read window, or read it as a forward-only
  `Stream`.
- **`[MaximumBytes]` holds for an argument sent inline.** It was checked only against a head, so a
  tensor under `MaximumAllocationSize` reached a `[MaximumBytes(1024)]` parameter at up to 4 MiB.
  Such an argument is now refused `ParserLimitExceeded` before the function runs. A handle over the
  node's own lease returned to it is checked too.
- **A `TensorLease` parameter without `[MaximumBytes]` logs a warning** when the resource's type is
  built: it is not counted in `MaximumArgumentLoad`, so nothing else bounds what a peer sends.

- **Session tokens** (docs/session-token.md). A client signs in once with its password, asks for a
  token (`EpConnection.RequestToken(lifetime, label)`), and reconnects with the authentication
  protocol `token-sha3-v1` and a `SessionTokenCredentialProvider` from then on, without the
  password. The secret is derived on both sides from the session key
  (`SHA3-256("esiur-session-token-v1" ‖ SessionKey ‖ IdBytes)`) and never sent; the node keeps a
  verifier in an `ISessionTokenStore` (`InMemorySessionTokenStore` is included). The request
  `Token` (0xD) has the actions `Issue`, `Renew` and `Revoke`; revoking closes the sessions opened
  with the token. Policy is `SessionTokenOptions` (8 h default, 30 d maximum, optional idle
  timeout, 16 per account with least-recently-used eviction, `CanIssue`, 10 requests a minute per
  connection). A node lists feature 5 `SessionToken` when a `SessionTokenAuthenticationProvider` is
  registered and `token-sha3-v1` allowed (`EpServer.SessionTokenProvider`); `Esiur.AspNetCore` adds
  `UseSessionTokens(store, options => ...)`. On a token session `RemoteIdentity` is the account,
  `Session.TokenId` the token, and its attributes are in `Session.Variables`. A wire addition under
  a feature number; the base version does not change.
- **`Session.IssuedTokenId`** (docs/session-token.md, "The session a token was issued to"). The token
  a session was given by its own `Token` request, recorded on the node before the reply is sent; it
  follows a `Renew` and is replaced by a later `Issue`. `Session.TokenId` still means the token a
  session was opened with, so `session.TokenId ?? session.IssuedTokenId` is the token of a sign-in.
- **A token login that is refused is forgotten.** `SessionTokenAuthenticationProvider` kept a session
  for good when an override of `Login` refused it after the base accepted it, or when its
  connection closed while the store was still looking the token up.
- **`SessionTokenOptions.CloseIssuingSessionOnRevoke`**, off by default: revoking a token also closes
  the session it was issued to, usually the password session that signed in.
- **`PasswordAuthenticationHandler` serves protocols that reuse its handshake.** Its `Protocol` is
  its provider's `DefaultName`, now virtual, and the provider has `SupportsMode`,
  `ProveCredential` and `CredentialsAreCopies` for a protocol such as `token-sha3-v1`. Nothing
  changes for `password-sha3-v1`.
- **`EpConnectionContext.AuthenticationProvider`** gives a connection its own credential provider
  in place of the one its warehouse has registered under `AuthenticationProtocol`.
- **A client with no credential to offer fails its open.** When the authentication provider has no
  credential at connect time, the open fails with `AccessDenied` ("Authentication initialization
  failed.") and a reconnect does not try again; the exception used to be thrown out of the socket's
  connect callback.
- **`Token` (0xD) is answered.** The reserved request was read and never answered, so a caller
  waited until its own timeout. A node without a session-token store now answers it, with or
  without arguments, with `NotSupported` (docs/session-token.md, "Compatibility").
- **Resource links are `{store}/...` once.** `IStore.Link` returns the whole link, starting with
  the store's name, and `Instance.Link` returns it unchanged; it used to prepend the store's name a
  second time, so an `EntityStore` resource linked as `ent/ent/Message/5`, in attach replies too,
  and `Warehouse.Get` could not resolve it. `MemoryStore.Link` now includes its name as the others
  do, and `TemporaryStore.Get` resolves the `{store}/{instance id}` its `Link` gives. A custom
  store whose `Link` returned a path without its name must now add it.
- **An attach whose property getter throws is answered.** A getter that throws while an attach
  or reattach reply is being built answered nothing, so the caller waited forever. The request is
  now answered with an `Exception` error, summarized as `ExceptionLevel` allows; the subscription
  it made is dropped, the error is logged, and the connection stays open.
  The message names the property and the resource (``Property `Value` of `sys/broken` could not be
  read.``), with the getter's own message added only when `ExceptionLevel` has `Message`; the code is
  `GeneralFailure`. It used to fall through to the generic ``The arguments of request 0x10 could not
  be read`` when the snapshot was taken synchronously. `Instance.Serialize` and the other snapshot
  readers throw the new `Esiur.Resource.PropertyReadException`, which names the property.
- **A failed call no longer echoes its arguments.** An exported function that threw anything but
  an `AsyncException` was answered with `Arguments: <every argument>` before the error, which sent
  the caller's values back and, under the ASP.NET Core default (`ExceptionLevel.Code`), was all the
  caller saw. The answer now holds only what `ExceptionLevel` allows: the message with `Message`
  (`IncludeExceptionMessages()`), nothing but the code otherwise. Error texts no longer carry the
  `": "` and line break of parts `ExceptionLevel` leaves out. The full error is logged on the node
  (`EpConnection:Call`, `Warning`).
- **Attach applies read permissions per property.** An attach used to send every exported property
  whatever the managers ruled, although later `PropertyModified` notifications were checked. Each
  property now gets the `GetProperty` ruling for the session: in an attach reply, whose properties
  are positional, a denied property is sent as a null value of age 0 with no date; in a reattach
  reply, which is keyed, it is left out. Its getter does not run. No wire change.
- **Attaches beyond the pending limit wait instead of failing.** A client that fetched more
  resources at once than `MaximumPendingAttachmentsPerConnection` (128), for example the references
  in one call result, failed the whole call with `AttachmentLimitExceeded`. A top-level attach
  beyond the limit now waits in order for a pending slot. An attach within a chain (a resource a
  pending attach refers to) goes ahead, as the attach holding the slot waits for it; queued and
  pending attaches still count towards `MaximumAttachedResourcesPerConnection`, which still refuses.
  Queued attaches fail when the connection closes.
- **The attached-resource limit is checked without walking every resource.** The check used the
  live count of all attached resources on every attach; it now compares the number of entries, an
  upper bound, and prunes collected entries only when that bound reaches the limit.
- **Documented: one connection per `ep://` URL `Get`.** `Warehouse.Get("ep://host/path")` keeps
  opening a new connection each time; reusing an open one would have to match the identity,
  authentication, encryption and transport of the context, and a failed path lookup removes the
  connection. The XML docs and the README now say so and show `Get<EpConnection>("ep://host")`
  followed by `connection.Get(path)` as the way to resolve several paths over one connection.
- **`IAuthenticationProvider.Login` can refuse a session.** It is now asked after the handshake
  succeeded and before the session is published, and its reply is waited for: `false`, an error or
  a `null` reply refuses the session. A responder answers `ErrorTerminate` with "Authentication
  error.", as for wrong credentials (the provider's reason is only logged); the pending open fails
  with `AccessDenied` and the connection closes. It used to run after the session was established
  and its reply was ignored. No wire change. `PasswordAuthenticationProvider.Login` and `Logout`
  now answer `true` by default (they answered `false`, which nothing read), so a provider that does
  not override `Login` keeps accepting every authenticated session. `Logout` stays a notification.
- **Unknown-account credentials can be reused.** `PasswordAuthenticationProvider` has
  `protected CreateUnknownAccountCredential(identity, domain)`: the per-identity HMAC credential
  that makes an unknown identity fail exactly as a wrong password does. `Esiur.AspNetCore`'s
  `CallbackPasswordAuthenticationProvider` is public and can be derived from: override
  `FindCredential` to look accounts up and `Login` to refuse sessions, and keep its identity
  bounds (`MaximumIdentityBytes`, `MaximumDomainBytes`), credential checks and unknown-account
  handling. `GetHostedAccountCredential` is sealed there.
- **Esiur's log reaches ASP.NET Core logging.** `AddEsiur` forwards `Global.SystemLog` to the
  host's `ILogger` while the host runs, under the category `Esiur.{source}` (`:` becomes `.`), with
  `Debug`, `Warning` and `Error` kept as levels. `EsiurOptions.ForwardSystemLog` or
  `EsiurBuilder.ForwardSystemLog(false)` turns it off. The log is process-wide, so every forwarding
  host sees every entry. The core library gains `Global.LogToConsole` (default `true`) to stop
  writing each entry to the console as well; it takes no logging dependency.
- **`Map` from a dictionary again.** `Map<KT, VT>.FromDictionary(IDictionary<KT, VT>)` and a
  `Map(IDictionary<KT, VT>)` constructor are back. `Map` is a `Dictionary` now, so they copy the
  entries (and a `Dictionary`'s comparer) instead of wrapping the dictionary as 2.x did.
- **Hosting an `EntityStore` under `AddEsiur`.** `services.AddEntityStore<TContext>((sp, options)
  => ...)` registers a singleton `EntityStore` and an `IDbContextFactory<TContext>` whose options
  end with `UseEsiur(store)`, and sets the store's DbContext getter when the store is resolved; the
  host puts it in the Warehouse with `AddResource("ent", sp => sp.GetRequiredService<EntityStore>())`
  and opens it. `UseEsiur(store)` no longer needs the store to be in a Warehouse already
  (`EsiurExtensionOptions.Warehouse` is read when used), so a context can be built before the host
  starts; loading or adding a resource before the store is in an open Warehouse fails with an
  `InvalidOperationException` that says so instead of a `NullReferenceException`. A store with no
  getter and the `manageLifecycle: false` validation now say what to do. Both READMEs describe it;
  the EntityCore one names the version to install.
- **`dotnet pack` packs current binaries.** The packable projects (`Esiur`, `Esiur.Serving`,
  `Esiur.AspNetCore`, `Esiur.Stores.EntityCore`, `Esiur.Stores.MongoDB`) no longer set
  `GeneratePackageOnBuild`: with it, NuGet's pack targets leave `Build` out of `dotnet pack`, which
  then packed whatever was in `bin` (a stale package). `dotnet build` no longer writes packages.
  The README has a "Building packages locally" note.
- **README.** It describes version 4, documents `esiur generate typescript` in place of the removed
  `get-template`, and has a "Migrating from 2.x" section (instance `Warehouse`, `TypeDef`,
  `EpServer`/`EpConnection`, `Handle`, authentication providers, `ep://` and `EP`, port 51018,
  `AddEsiur`/`MapEsiur`, `Map.FromDictionary`, annotations, and why the codec is no storage format).
- **`BFloat16` tensor elements** (`docs/tensor-bfloat16.md`). A new element type, TRU `0x19`, two
  bytes: the upper half of a `Float32` bit pattern. `Esiur.Data.BFloat16` holds the bits and
  converts to and from `float` and `double` (round to nearest even, once; NaN payloads kept where
  they fit). Like `Float16` it is valid only as a tensor element; its JSON `dtype` is `bfloat16`.
  Part of the protocol version 2 baseline: a peer from an earlier 4.0 preview rejects it.
- **Tensors above the limits as arguments and return values** (`docs/tensor-arguments.md`). A
  tensor argument or return value that the peer's limits refuse, or that passes
  `InlineTensorLimit`, travels as a head and is served by a *lease*: the receiver reads it in
  chunks with the new request `GetLeaseRegion` (0x7), and either side ends it with the new
  notification `LeaseEnded` (0xC). A result that holds a head is answered with the new ending
  reply `Leased` (0x3). New exception codes `LeaseNotFound` (48) and `TransferFailed` (49). A head
  may be an argument, the result, or a field or element of a record or tuple that is one; anywhere
  else it is answered `ParseError` and never closes the connection.
- **Call requests.** `InvokeFunction`, `StaticCall` and `ProcedureCall` end in a new item,
  `Leases`: the lease ids of the heads in the arguments, or `Null`. The arguments are a positional
  list or a `TypedMap<UInt8, Dynamic>` by argument index; a bare value or a dynamic `Map` is
  answered `ParseError`. An inline argument above the allocation limit is answered
  `ParserLimitExceeded` instead of closing the connection.
- **Loading and handles.** A node loads leased arguments before the function runs, and a caller
  loads a leased result, both in chunks within `LeaseReadWindow`. The handle API takes the lease
  instead: a `TensorLease<T>` parameter, `EpConnection.InvokeLeased`, `StaticCallLeased`, or
  `InvokeWith` with `EpCallOptions { Leased = true }`. `TensorLease` has `Head`, `GetRegion`,
  `Load(progress)` and `Release` (or `Dispose`); a handle sent back to its owner moves no
  elements. `[MaximumBytes]` on a parameter refuses a larger leased argument before any read.
- **Settings**, on `EpConnection`: `MaximumArgumentLoad`, `MaximumResultLoad` and
  `MaximumLeasedBytes` (256 MiB each), `MaximumLeases` (1024), `LeaseIdleTimeout` (60 s),
  `MaximumPendingLeaseReads` (64), `LeaseCopies` (`Results`), `LeaseReadWindow` (4) and
  `LeaseStallTimeout` (30 s); `WarehouseConfiguration.MaximumLeasedBytes` (1 GiB) bounds the process.
  0 is no bound, or never for a timeout. `InlineTensorLimit` moves from `EpServer` to
  `EpConnection`; a server's value is the default of its connections, and a client sets its own.
- **Events above the limits are refused on the sender.** An event argument the peer's limits
  refuse skips that connection, live or replayed from the journal, and is reported by
  `EpConnection.OnEventRefused` and `EpConnectionMetrics.RefusedEvents`; the other subscribers
  receive it and nothing is thrown into the code that raised it.
- A relay forwards an upstream call's error and its `Leased` result instead of leaving the
  downstream caller pending.
- **Breaking for 4.0 previews.** Calls do not cross between this release and an earlier 4.0
  preview: a node of this release answers a call request without `Leases` with `ParseError`, and an
  earlier preview answers a leased argument with `ParseError`, fails a `Leased` reply with
  `NotSupported` and answers `GetLeaseRegion` with `NotSupported`.
- **`Float8E4M3` and `Float8E5M2` tensor elements** (`docs/tensor-quantized.md`). Two new element
  types, one byte each: TRU `0x1A` is OCP E4M3 (bias 7, no infinities, NaN only at `S.1111.111`,
  largest finite 448; JSON `dtype` `float8_e4m3fn`) and `0x1B` is OCP E5M2 (the upper byte of a
  binary16; `float8_e5m2`). `Esiur.Data.Float8E4M3` and `Float8E5M2` hold the bits: the explicit
  casts from `float` and `double` round to nearest even, once, and do not saturate (an overflow or
  an infinity becomes NaN in E4M3 and an infinity in E5M2), `FromSingle` and `FromDouble(value,
  saturate)` clamp to the largest finite value instead, and the implicit casts to `float` and
  `double` widen exactly. The bits travel unchanged and are never converted to another element
  type. Like `Float16` and `BFloat16` they are valid only as tensor elements
  (`TruIdentifier.IsTensorOnly`). The JSON nested-array reader and a list of numbers given for a
  declared FP8 tensor narrow by the default rule, so `1000` reads as NaN in E4M3.
- **The well-known record `Esiur.QuantizedTensor`.** TypeDef ids `0xFFFFFFFFFFFFFF00` to
  `0xFFFFFFFFFFFFFFFF` are reserved for definitions built into every library, held in
  `Esiur.Data.Types.WellKnownTypeDefs`; `Esiur.Data.QuantizedTensor` is `0xFFFFFFFFFFFFFF01`, a
  record of the quantized values and their parameters: `Blocks` (`uint[]?`, one block size per
  dimension), `Packing` (`byte`, the codes of `QuantizedPacking`: `Int4`, `UInt4`, `Float4E2M1`),
  `Scale` (`Tensor`, of `Float16`, `BFloat16`, `Float32` or `Float64`), `Values` (a tensor of
  `Int8`, `UInt8`, `Int16`, `UInt16`, `Int32` or an FP8 type), `Width` (`uint`) and `ZeroPoint`
  (`Tensor?`). It covers per-tensor, per-axis and blocked quantization, blocks along several
  dimensions, and 4-bit values packed two to a byte. It is written as `LocalType64` on a
  connection too, is never fetched, cached per domain or synced, is left out of `LinkTypeDefs`,
  and `TypeDefById` answers it with a fixed `TypeDefInfo`. A definition a peer sends for an id in
  the range is refused (`TypeDef 18446744073709551361 is well-known and is never taken from a
  peer.`), and so are `RemoteType64` with such an id and an id with no built-in definition.
  `RegisterDynamicTypeDef` refuses the range, and a local type named `Esiur.QuantizedTensor` is
  refused.
- **Rule 0 of `QuantizedTensor` validation.** `Blocks`, `Packing` and `Width` are judged before
  the other rules, by the type they were sent as and then by value: any integer type in its
  declared range passes (for `Blocks`, null or a typed list of an integer type with every item
  from 0 to 4294967295), an integer out of range is refused with ``QuantizedTensor `Packing` must
  be an integer from 0 to 255, not 300.`` and the like, and a float, a decimal, a `Bool` or a
  string is refused whatever it holds (``QuantizedTensor `Packing` must be an integer from 0 to
  255.``). The fixture has `quantizedFields` (29 entries). A field that is refused is kept with
  the bytes it arrived in, so a relay forwards it unchanged.
- **Pre-freeze changes to `QuantizedTensor` and `LeaseCopies`** (`docs/pre-freeze-changes.md`).
  Both break earlier 4.0 previews and join the protocol version 2 baseline.
  `Esiur.QuantizedTensor` has six fields in place of seven: `Blocks` (`TypedList<UInt32>?`)
  replaces `Axis` and `BlockSize`, and `Scale` is declared `Dynamic`; the fixed `TypeDefInfo` and
  the signature (`0x56C6E1DEAC0073F2`) changed with them. `Scale` keeps a dimension of the values
  where `Blocks` is not 0, with `ceil(D / Blocks)` items along it. `QuantizedTensor.PerAxis(rank,
  axis)` and `QuantizedTensor.Blocked(rank, axis, blockSize)` give the `Blocks` of the two forms
  the old fields had; `Scale` is now typed `Tensor?`, so code that read `Scale.ToArray()` casts to
  `Tensor<float>` first. `EpConnection.LeaseCopies` is the enum `LeaseCopies` (`None`, `Results`,
  `All`) in place of a `bool`, and its default is `Results`: a tensor leased as a result is copied
  when the lease is registered, so a lease is a snapshot and a holder reads the bytes the value
  had when it was returned, whatever the owner writes afterwards. Argument leases are served by
  reference unless `All`. `None` is the old `false` and `All` the old `true`.
- **Validation at the member boundary.** `QuantizedTensor.Validate()` checks the shapes and element
  types of the fields, never the elements, and throws `QuantizedTensorException` with the rule's
  message. It runs on a top-level record when a property is set, an event is emitted, a call is
  composed or a proxy writes a property, all before anything is stored or sent; a return value that
  fails is answered Execution `RuntimeException`. On receipt an argument or a written property is
  answered the same, a reply fails locally and releases its leases, an attach fails, and a
  `PropertyModified` or an event is dropped. Leased fields are checked from their heads before any
  load. `Dequantize()` gives the `Tensor<float>` in one evaluation order (binary64, rounded once),
  and `QuantizedTensor.FromLeased(LeasedRecord)` makes a record taken under the handle API whole.
- The journal's byte bound counts the tensors inside a `QuantizedTensor`. `MongoDBStore` and
  `EntityStore` refuse a resource with a property of that type when it is put into them
  (``Property `Weights` of type Esiur.QuantizedTensor has no stored form.``). `TypeDefGenerator`
  maps the record to `Esiur.Data.QuantizedTensor`, and the CLI's TypeScript generator imports it
  from `esiur`.
- **Breaking for 4.0 previews.** An earlier 4.0 preview rejects a tensor of `0x1A` or `0x1B` and
  fails to resolve TypeDef `0xFFFFFFFFFFFFFF01`.
- **Ragged tensors** (`docs/tensor-ragged.md`). A batch whose rows have different lengths is one
  value: a new TRU `0x4A`, `Esiur.Data.TruRagged`, written `Ragged<Int32>[*,~,768]`, whose ragged
  dimensions (`~`, any but dimension 0) have no size. `Esiur.Data.RaggedTensor<T>` holds the
  `Shape` (`RaggedTensor.RaggedSize` for a ragged dimension), one `uint[]` of `Offsets` per ragged
  dimension and the `Values` tensor of all elements, in the layout of Arrow, TensorFlow and
  `torch.nested`; `FromRows`, `ToRows`, `Rows(first, count)`, `CopyRegion`, `AssignRegion`,
  `Compose` and `Parse`. A member declares one with `[TensorShape(-1, TensorShapeAttribute.Ragged,
  768)]`; `TensorShapeAttribute.Ragged` is `int.MinValue`, which is no longer a free size and is an
  error on a `Tensor<T>` member. Offsets are checked when a value is read (start at 0, never
  decrease, at most `0xFFFFFFFE`), with messages that every library gives alike.
- **Ragged values everywhere a tensor goes.** A ragged property or argument above the limits
  travels as a head that carries its offsets (not as the value of `PropertyRegionModified`), and
  regions, chunks, leases, reattach deltas and journal regions address its values tensor.
  `EpResource.LoadRagged(name)` and `LoadRagged<T>(name)` load one; `GetRows(name, first, count)`
  reads rows as one region and `SetRows(name, first, rows)` writes rows of the same lengths,
  conditional on the age the proxy holds. `RaggedLease<T>` is the handle of a leased ragged
  argument. A ragged head whose offsets pass the peer's limits makes the property unfit on that
  connection, and fails an attach or reattach reply with `ParserLimitExceeded`; a call whose
  offsets alone do not fit is refused by the new sender rule 6. A ragged value as the `Value` of a
  region is refused with `ParseError`.
- **Casting.** A list of lists of numbers, a jagged array or a list of tensors is accepted where a
  ragged tensor is declared and becomes the ragged value (rule 2r); a dense tensor for a ragged
  declaration, a ragged value for a tensor declaration and a ragged value for a list are refused.
- **JSON, stores and tooling.** `RaggedTensorJsonConverter` writes
  `{"dtype":"int32","shape":[2,null],"offsets":[[0,3,4]],"data":"..."}` and reads the object form;
  `RaggedTensor.FromJson(json, declared)` also reads nested arrays against a declaration.
  `ResourceJsonConverter` writes ragged properties, the LLM schema gives
  `{"dtype","shape"}` with `null` for a ragged dimension, and the CLI's TypeScript generator maps a
  ragged member to `RaggedTensor`. `MongoDBStore` stores a ragged value as its composed bytes
  under the tensor subtype `0x80`; `EntityStore` gains `RaggedTensorConverter<T>` and
  `RaggedTensorComparer<T>`, and `UseEsiurTensors()` covers `RaggedTensor<T>`. The journal copies
  ragged values and counts their content bytes.
- `TruTensor` now writes ``TRU 0x4a is not a tensor element type.`` and ``Truncated tensor type
  descriptor.``, the texts of the other three libraries. The fixture has 1146 entries.
- **Breaking for 4.0 previews.** An earlier 4.0 preview misreads TRU `0x4A` as a composite and
  fails to parse a type definition or a value that holds a ragged tensor.
- **Several tensors in one value.** A tensor inside a list, map, dictionary, record or tuple, or
  passed as one of several arguments, is now copied once, straight into the packet. A record of
  three tensors composes at the cost of one block copy, four times faster and with a quarter of
  the memory; three tensor arguments ten times faster. The bytes sent are the same. `Tdu.Composed`
  is now a property, so code compiled against it has to be rebuilt. `Examples/Infer` is a node and
  a client for a function that takes three tensors.
- **Call deadlines** (`docs/call-deadline.md`). A call can carry the time it may take:
  `EpCallOptions.Deadline`, a `TimeSpan`. The request ends in a new optional item, `Deadline`,
  which an earlier peer ignores, and a call that passes it fails with the new exception code
  `DeadlineExceeded` (50): at the caller, loading a leased result and every item of a stream
  included, and at the node, which does not run a call whose deadline has passed, ends a stream at
  it and drops a late result with no lease. One that is not above 0 fails the call at once, and
  there is no default. `EpConnection.InvokeWith`, the new `InvokeStreamWith` and `CallWith`,
  `StaticCall`, `StaticCallByName`, `StaticStreamCall` and `StaticStreamCallByName` with options,
  and `EpResource._Invoke` and `_InvokeStream` with options take it; the methods of a generated
  proxy do not. A relay sends on what is left. The fixture gains `callDeadlines` (20 entries, 1166
  in all).
- **Cancelling a call** (`docs/call-deadline.md`, "Cancel"). `EpCallOptions.CancellationToken`
  cancels a call, wherever `Deadline` is taken: it fails at once with the new exception code
  `Cancelled` (51, Management, "The call was cancelled."), its argument leases end as when a
  caller gives up, and a call that was sent and is not answered is ended at the node with
  `TerminateExecution`, whose answer is not waited for. A token cancelled already sends nothing. A
  node now accepts `TerminateExecution` for any call in progress on the connection, not only a
  stream: it asks the managers for `ActionType.TerminateExecution`, then ends the call as its
  deadline would, answered `Cancelled` before the request is answered `Completed`; a call still
  read, delayed, waiting for admission or loading its arguments never runs. A running stream still
  ends `Completed`. A relay passes a cancel on to the call it sent on.
- **`InvocationContext`** tells a function of it: `CancellationToken` is cancelled at the deadline
  of a call that is not a stream too, and `TimeLeft` is what is left. After it, `Chunk`, `Progress`
  and `Warning` throw as they do after the end of a stream.
- **Streams.** A pull waiting on a stream that ends is answered `Completed`, and an error its source
  throws because it was stopped is not sent. A stream that fails before it starts leaves no
  unobserved task exception.
- **`EpServer.MapCall` works.** It threw `NullReferenceException` for every handler. It now refuses,
  with the reason, a server that is not in a warehouse yet and a delegate that is not a single
  method.
- A call that is not a stream has one ending reply when the peer's limits refuse a chunk it sends:
  the `ParserLimitExceeded` error. What the function sends or returns afterwards is dropped.
- **A changed definition keeps tensor state with its property.** When a resource's definition changes
  in place, the heads and loaded tensors of a proxy follow their properties to the new member
  indexes; they used to stay at the old ones. A load in flight when that happens fails.
- **A `QuantizedTensor` inside another value is checked on receipt** (`docs/review-follow-ups.md`,
  the follow-ups of 2026-12-10), breaking for earlier 4.0 previews, which accepted it. A record in
  a list, a map value, a tuple or a field of another record, at any depth, is validated with the
  rules and messages of a top-level one: an argument or a written property is answered Execution
  `RuntimeException`, a reply fails locally, an attach fails, and a `PropertyModified` or an event
  is dropped. A stream item that is a record or holds one ends the stream with that error; the
  items before it stay delivered. The first invalid record in the order of the bytes gives the
  message. Sending is unchanged (the top level only) and a relay checks nothing. A message in which
  the parser decoded no well-known record is not walked (`WellKnownTypeDefs.RecordsDecoded`,
  `CallRequestRead.WellKnown`, `LeasedReplyRead.WellKnown`); `QuantizedTensor.DescribeInvalidDeep`
  is the walk. The fixture gains three entries in `quantizedRejects` (32, and 1200 in all), and
  `nested-in-list` now carries the message. .NET has no parser for the dynamic `Map` (TDU `0x46`),
  so `nested-in-map` is composed and walked but not decoded.
- **Stream items keep their order.** An item whose decoding waits for a type definition is
  delivered before the items after it and before the end of the stream; it used to arrive after
  the stream had completed, and was lost.
- **A process bound on argument loads.** `WarehouseConfiguration.MaximumArgumentLoad`, 1 GiB by
  default, bounds the leased arguments being loaded or held by the calls in progress on every
  connection of a warehouse, beside `MaximumArgumentLoad` of each connection: a call above it
  alone is answered Management `ParserLimitExceeded` before any read (``The leased arguments of the
  call are 151 bytes, above MaximumArgumentLoad of this process (150).``), and one that fits
  alone but not beside the others waits, first come first served across the connections, counted
  by its own connection, and is answered Management `Timeout` after `LeaseStallTimeout`.
  `WarehouseConfiguration.MaximumLeasedBytes` is 1 GiB by default too; it was 0 (unset). 0 is still
  no bound.
- **Stated and tested, with no change of behaviour.** A region may be empty: a read of one answers
  `[Age, Value]` with a tensor of no elements, and a write of one is a write, which takes a
  revision and is notified. `LeaseEnded` from a holder ends an argument lease, or a lease the
  holder is still reading: waiting and later reads are answered `LeaseNotFound`, and the call goes
  on.
- **Reserved.** The item after `Size` of `GetPropertyRegion` and `GetLeaseRegion` is reserved as
  `Component`, and a ragged head with no offset list as a head whose offsets are loaded
  (`docs/protocol-compatibility.md`). Nothing is implemented.
- **Serving models** (`docs/serving.md`). A new package, `Esiur.Serving` (`net8.0`, `net10.0`),
  batches the calls of a function to a model. `Batcher<TInput, TResult>` runs a model of a list of
  inputs; `Batcher.ForTensors` joins tensors along dimension 0 and cuts the result at the same
  rows (`TensorBatch.Join`, `Split`, `Pad` and `ToRagged` are public). `RunAsync(input, context)`
  takes the `InvocationContext` of the call and drops a call whose deadline passes, whose caller
  cancels it or whose connection closes, while it waits or while its batch runs; a batch all of
  whose calls have ended is signalled. `BatcherOptions`: `MaximumBatchSize` (32), `MaximumDelay`
  (0), `QueueLimit` (256), `Concurrency` (1), `Size`, `Key` and `StatusInterval` (500 ms).
  Priorities `Low`, `Normal` and `High` are strict; a full queue refuses the new call, or the
  newest waiting call of the lowest priority for one of a higher. `CloseAsync` refuses new calls
  and lets the others finish up to a time limit. `Batcher.Status` is a `ServingStatus` resource
  with read-only `queueDepth`, `queueLimit`, `running`, `completed`, `failed`, `refused`,
  `cancelled`, `latencyP50`, `latencyP95`, `latencyP99` and `batchSize`, set at most once an
  interval and only when changed. No wire change.
- **`Busy`** (52), a new exception code: the node is too busy to take the call; try again, or
  elsewhere. A batcher answers it, as an Execution error, when its queue is full ("The queue is
  full: 256 calls are waiting.") or it is stopping ("The service is stopping.").
- **An error a function raises keeps its code.** An `AsyncException` a function raises itself, one
  with no inner exception, is answered as an Execution error with its own code and its message
  alone: no source, no stack trace, and no "Arguments:" line for a synchronous function. It used
  to arrive with the node's source and stack trace in the message. `ExceptionLevel` still hides
  the code or the message. Any other error is answered as before.

### Migration notes

Coming from 3.2, read the notes of 4.0.0-preview.1 below as well.

- Upgrade a node and its clients together, also from 4.0.0-preview.1. Both previews speak protocol
  version 2, so they accept each other's connection, and then calls between them fail with
  `ParseError`.
- A client of a node whose synchronous functions run for 30 s or longer raises `KeepAliveTime`, or
  sets it to 0; otherwise the client takes the connection for lost while such a function runs.
- An application that sends values nested more than 128 levels deep raises
  `Configuration.Parser.MaximumValueDepth` on the side that receives them.
- `Close()` ends automatic reconnection. Code that closed a connection to have it opened again calls
  `Reconnect`.
- A custom `IStore` whose `Link` returns a path without the store's name adds it
  (`{store}/...`).
- An override of `IAuthenticationProvider.Login` is now waited for, and `false`, an error or `null`
  refuses the session. Check one that returned `false` while nothing read it.
- A property the managers deny for `GetProperty` arrives as null in an attach; it used to arrive
  with its value.
- A client that showed the text of a failed call gets less of it: no arguments, and the message only
  when `ExceptionLevel` has `Message`. The full error is in the node's log.
- `[MaximumBytes]` now also refuses an argument sent inline. Check the limits that are below
  `MaximumAllocationSize` (4 MiB).
- `WarehouseConfiguration.MaximumLeasedBytes` and `MaximumArgumentLoad` are 1 GiB by default. A node
  that moves more at once raises them.
- `dotnet build` no longer writes packages; run `dotnet pack`.

## 4.0.0-preview.1

Tensor values and region updates. The design, the wire vectors and the benchmark are in
`docs/tensor-type.md`.

- **Breaking protocol change: protocol version 2.** A peer states its protocol version in the
  session header `Version` (index 0) and refuses a handshake whose version differs from its own;
  an absent header means version 1, which is what 3.2 and earlier speak. The refusal names both
  versions (`Protocol version mismatch: this peer speaks version 2 and the remote peer speaks
  version 1.`). Nothing is negotiated and there is no fallback encoding.
  `EpConnection.ProtocolVersion` is the constant.
- **Tensors.** `Esiur.Data.Tensor<T>` (`int[] Shape`, `Memory<T> Data`) is a block of numbers with
  a shape, sent as one descriptor and the raw little-endian elements: no per-element header and one
  copy on each side. Element types are `Bool`, the 8 to 64-bit integers, `Float32`, `Float64` and
  the new `Float16` (`Half`), which exists as a tensor element only. A member declares its shape
  with `[TensorShape(-1, 768)]`, `-1` for a free size; without the attribute the rank is free.
  The shape is checked where a value enters or leaves a member (property, argument, return value,
  event), and a mismatch names the member: ``Property `X` is declared Tensor<Float32>[*,4] and
  cannot hold Tensor<Float32>[2,3].`` A tensor is bounded by `MaximumAllocationSize` and
  `MaximumPacketSize`, not by `MaximumCollectionItems`.
- **Rectangular arrays** (`T[,]` up to rank 8) are declared and sent as tensors, and a received
  tensor is converted to the array type of the member. A one-dimensional array stays a typed list.
- **Packed float lists.** `TypedList<Float32>` and `TypedList<Float64>` (`float[]`, `List<double>`)
  carry their elements raw instead of one TDU per element. NaN and the infinities now survive in a
  list. A nullable element type keeps the per-element encoding.
- **Region updates.** `Instance.ModifiedRegion(name, offset, size)` publishes a part of a tensor
  property that was changed in place. Subscribers receive the new notification
  `PropertyRegionModified` (0x2) with the region and the revision it builds on; a proxy applies it
  only to a copy at that revision and otherwise takes the whole state by reattach.
  `PropertyModificationInfo` gains `Region` and `BaseAge`. `Tensor.CopyRegion` and
  `Tensor.AssignRegion` are public.
- **Delivery.** A property notification whose value is a tensor or a region is composed once and
  shared by every connection. A connection that cannot keep up no longer loses property
  notifications: a property that would overflow the send queue becomes stale on that connection and
  is sent once, whole and current, when the queue drains. This holds for properties of every type.
  `EpConnectionMetrics` gains `ConflatedNotifications`, `OutstandingStateBytes` and
  `StaleProperties`.
- **Journal.** A region of a `[Historical]` property is a journal entry of the new kind
  `PropertyRegionModified` (2). `ResourceJournalBuffer` copies the tensors it retains and is bounded
  by bytes as well as by entries (`maximumBytesPerResource`, 64 MiB). `QueryResourceJournal` gains
  the argument `State` (`ResourceJournalQuery.State`): the whole value of one property as of a
  revision.
- **Tensors beyond one packet** (`docs/tensor-large.md`). A tensor that the peer's limits refuse
  no longer makes its resource impossible to attach, and its modifications are no longer lost to
  that peer. As the state of a property it is sent as a *head*, the element type and the shape
  without the elements, in an attach or reattach reply and in `PropertyModified` and
  `PropertyRegionModified`. The proxy reads what it wants with the new request
  `GetPropertyRegion` (0x6): `EpResource.GetRegion(name, offset, size)` reads a part,
  `LoadTensor(name, progress)` loads the whole tensor in chunks while the node keeps changing it,
  `UnloadTensor(name)` drops it and `GetTensorHead(name)` gives the shape. An unloaded property
  reads as null. `EpConnection.MaximumTensorSize` (0 by default: nothing loads by itself),
  `TensorChunkSize` (1 MiB) and `TensorFetchWindow` (4) are the receiver's settings;
  `EpServer.InlineTensorLimit` makes a node send heads above a size whatever the peer allows.
  `PropertyModificationInfo` gains `Head` and `RegionOffset`. As an argument, a return value or
  an event argument a tensor above the limits is still refused.
- **Region writes from a client** (`docs/tensor-region-writes.md`). `EpResource.SetRegion(name,
  offset, value, baseAge)` sends a part of a tensor with the new request `SetPropertyRegion` (0x5)
  and returns the revision the write was given. The node applies it and publishes it as a region
  update to every subscriber, the writer included. A property accepts region writes only with
  `[RegionWritable]`; a resource that implements `IRegionWriteHandler` sees each write first and
  refuses it by throwing. With `baseAge` the write is conditional on the revision of the property
  and loses with the new error code `RevisionConflict`. The permission and the rate control are
  those of `SetProperty`.
- **Regions on reattach** (`docs/tensor-reattach.md`). A proxy that reconnects names the age of
  each tensor it holds, and the node answers with the elements that changed since and not with
  the tensor. `Instance` keeps a log of the boxes that region updates touched
  (`MaximumRegionLogEntries`, 64 per property; no elements). `ReattachResource` gains a fourth
  argument and its reply a ninth item. A copy that was behind when the connection was lost is now
  always repaired by the reattach; `EpConnection.ReattachWithAges` extends that to properties of
  every type. `PropertyModificationInfo` gains `Regions`.
- A request code the library does not know is answered with the error `NotSupported`. It was
  left unanswered, and the caller waited for its timeout.
- **Stores.** A stored tensor is its composed TDU (`tensor.Compose()`, `Tensor.Parse(byte[])`). A
  store can implement `IRegionStore` to receive regions; `Instance.ReadProperty` reads a value and
  its age together for a store that writes later. `Esiur.Stores.EntityCore` maps `Tensor<T>` to a
  binary column (`UseEsiurTensors()`, `HasTensorConversion()`). `Esiur.Stores.MongoDB` stores a
  tensor as one binary value of subtype `0x80` and writes a tensor that changes by regions whole,
  at most once per `TensorFlushInterval` (1 s); `FlushTensors()` writes what is pending.
- **Tooling.** The proxy generator names a tensor `Tensor<T>` and restates the declared shape as
  `[TensorShape(...)]`. `Tensor` and `Tensor<T>` have a JSON form
  (`{"dtype":"float32","shape":[2,3],"data":"<base64>"}`), which `ResourceJsonConverter` and the
  `esiur` command line write. The LLM schema names the type (`Tensor<Float32>[*,768]`) and gives
  the shape of a value without its elements.
- **Casting.** The element type of a tensor is never converted. A list of numbers is accepted
  where a tensor is declared, as a rank-1 tensor, and a rank-1 tensor where a list of the same
  element type is declared.
- **Member indexes are 16 bits.** A type can have 65,536 properties, functions and events each; the
  index was a byte, and the 257th property of a type silently took the index of the first. An
  index is sent in the fewest bytes, so indexes 0 to 255 keep their encoding. A type keeps at most
  256 constants.
- Fix: the source generator wrote the type of a rectangular array field as `float[*,*]`, which is
  not C#.
- Fix: a `ResourceJsonConverter` left every property of a generic type out of its output without
  notice; tensors and rectangular arrays are now written.
- Fix: request arguments in which two neighbours have the same type (sent with a type
  continuation) were not read.
- Fix: an argument or a property value that the node cannot convert is answered with an execution
  error. The conversion ran outside the handler that reports failures, and the caller waited for
  its timeout.

- **Compatibility contract** (`docs/protocol-compatibility.md`). Protocol version 2 is meant to
  be the last version two peers have to share exactly. A peer lists what it answers in the new
  session header `Features` (23): `EpFeature`, `EpConnection.RemoteFeatures` and `Supports`. A
  proxy reattaches only to a node that lists `Reattach` and otherwise attaches again and merges
  the whole state. What a peer does not know no longer costs more than it has to: an unknown
  reply code ends its request instead of leaving it pending, a notification whose value cannot be
  decoded is dropped and the property taken whole again instead of failing the read, a request
  without arguments or with too few is answered with `ParseError`, and a packet that cannot be
  handled no longer takes the rest of the socket read with it. An unknown TDU is refused with
  `NotSupportedException`.
- Fixed: a request or notification sent without arguments was sent twice, and a progress reply
  could not be read once its counters were narrowed.

### Migration notes

- Upgrade a node and its clients together. A peer of this release and a 3.2 peer refuse each
  other at connection time with the version message above. Every library on a connection has to
  speak version 2: esiur-ts, esiur-python and esiur-go do from their matching releases; esiur-dart
  does not.
- The content of a `float[]` or `double[]` on the wire has changed. Anything that keeps composed
  values outside a connection (a file, a queue, a database column written with `Codec.Compose`)
  has to be read with the library that wrote it and written again.
- A member declared as a rectangular array used to have no wire form; it is a tensor now, and its
  type definition, and therefore the TypeDef signature, says so. Declare `Tensor<T>` for a member
  that is sent often: an array is copied once more in each direction.
- Regenerate proxies. A member that declares a tensor needs the generated `Tensor<T>` type and
  its `TensorShape`.
- A store that keeps a reference to the value `IStore.Modify` gives it has to copy a tensor: the
  application changes it in place afterwards. `ResourceJournalBuffer` does so; a journal store of
  your own has to.
- A journal reader that follows one property filters by `Kind = PropertyModified`, which selects
  whole values and regions. `PropertyRegionModified` is refused as a filter.
- An Entity Framework model with a `Tensor<T>` property calls `UseEsiurTensors()` or
  `HasTensorConversion()`; without one the property has no mapping. A `float[,]` property is not
  mapped.
- A MongoDB document is limited to 16 MiB, tensors included. After a process that stops without a
  clean shutdown a tensor that was changed by regions can be one flush interval old.
- Code that kept a member index in a `byte` (a custom `IStore`, a tool that reads type
  definitions) takes a `ushort`.
- A proxy property that declares a tensor can read as null while the node holds a tensor: the
  tensor was above the limits this side advertised and came as a head. Before this release the
  attach of such a resource failed. Call `LoadTensor`, read parts with `GetRegion`, or set
  `EpConnection.MaximumTensorSize` so that tensors up to a size load before the attach completes.
- A consumer of `PropertyModificationInfo` on a proxy can see a modification of a tensor property
  whose `Value` is null (`Head` is then set).
- A region write does not run the property's setter. Mark a property `[RegionWritable]` only when
  nothing in the setter has to see the write, or implement `IRegionWriteHandler`.

## 3.2.0 (2026-11-10)

- **ASP.NET Core: `OnWebSocketAccepted`.** `EsiurBuilder.OnWebSocketAccepted((context, connection) => …)`
  (`EsiurOptions.WebSocketAccepted`) runs for every accepted WebSocket with its HTTP upgrade request and
  the new `EpConnection`, before admission and before any EP data is read. RPC handlers run in Esiur
  continuations that do not carry the request's async-local state, so this is where a host captures
  request facts such as the host name. An exception rejects the connection.
- **Breaking protocol change: TypeDef cache synchronization.** A client that keeps type
  definitions between connections (a long-lived `Warehouse`, `AutoReconnect`) now validates them
  during connection establishment with the new `SyncTypeDefs` request (0xF): it sends the cached
  `(id, full class name, version, signature)` list and the node answers with the ids that moved,
  the definitions that disappeared and the definitions that changed. Cached definitions are
  updated in place, resources already attached rebind by member name, and the connection starts
  with its type-id map already built. `TypeDefInfo` gains `Signature` (index 0x0A), an
  id-independent hash of the definition. See `docs/typedef-sync.md`.
- Fix: a resource attach no longer resolves its type through a warehouse-wide `(domain, id)`
  key. After the serving node restarted and renumbered its types, that key could point at a
  different type and bind the resource to the wrong definition.
- Generated proxies bind members by name at run time instead of by the index they were generated
  with, so compiled applications keep working when a node renumbers or extends a type. A member
  the node removed throws `EpMemberUnavailableException` naming the member and the type.
  `TypeDefGenerator` output now compiles against the runtime (it referenced a `properties` array
  that no longer exists), casts wire values through `RuntimeCaster` instead of unboxing, and
  resolves static calls by type name.
- Fix: a `TypeDefIdsByNames` request carrying exactly one name was sent as a bare string, failed
  the server cast and was never answered, so a client with a single registered proxy type
  never finished connecting.
- `Warehouse.FindServedTypeDefByName` finds the definitions a node serves (never one it holds as
  a client of another node).

### Migration notes

- Use matching 3.2 runtimes on both ends to benefit from the cache; a client talks to an older
  node as before (a cache sync it does not understand times out after
  `EpConnection.TypeDefSyncTimeout`, default 15 s, and the cache is dropped).
- Regenerate proxies with the 3.2 generator. Proxies generated by older versions keep the old
  literal indexes.

## 3.1.0

- Add generation/revision cursors, resource journals, historical subscriptions,
  and reconnect replay for live properties and events.
- Improve dynamic resource/type definition handling and concurrent attachment
  behavior, with cross-runtime conformance coverage.
- Negotiate and enforce remote parser, allocation, collection, metadata-depth,
  and encrypted-record limits.
- Add opt-in EP connection diagnostics for traffic, queues, and resource state.
- Standardize the default EP port at 51018 when no explicit port is supplied.
- Update the ASP.NET Core adapter and add journal support to EntityCore.
- Release the adapters, stores, and CLI as 3.1.0 with an Esiur 3.1.0 dependency;
  previously published 3.0.x packages are not overwritten.
- Correct the standalone example's endpoint display and exclude nested/stale
  build outputs when building with an external artifacts directory.

### Compatibility and publishing

Use matching 3.1 runtimes when using journals, replay, or negotiated limits.
Keep explicit endpoint ports where an installation does not use port 51018.
Existing .NET target frameworks are unchanged.

Publish `Esiur.3.1.0.nupkg` first, then `Esiur.AspNetCore`,
`Esiur.Stores.EntityCore`, `Esiur.Stores.MongoDB`, and `Esiur.CLI` 3.1.0.
The core security/cryptography project and test/example projects are not
standalone NuGet products.
