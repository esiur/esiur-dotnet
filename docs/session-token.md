# Session tokens

Status: implemented in esiur-dotnet, and in esiur-ts as a client; a TypeScript node answers `Token`
with `NotSupported` and does not list the feature. Python and Go do not implement it. The owner accepted the eleven decisions below as
recommended on 2026-12-14, and settled the open point as written (`Renew` does not keep the old
token valid). Where the .NET implementation had to decide something this document did not, or
found it wrong, "Decisions made in the .NET implementation" says what was done; esiur-ts follows
that section. Drafted 2026-12-14 from the port of an ASP.NET Core application
with a browser client (Coda.Mail) to 4.0.0-preview.1. A wire addition that follows
`protocol-compatibility.md`: one feature number, one authentication protocol name, and the
arguments of a request code that is already reserved. The base version does not change.

## Decisions for the owner

1. **The secret never travels.** A token is proved with a nonce challenge, like a password, and is
   not sent as a bearer value. Esiur is run over plain `ws://` in practice, and the browser has no
   transport encryption of its own (`AesEncryptionProvider` is Node-only in esiur-ts).
   Recommended.
2. **The secret is derived, not issued.** Both sides compute it from the session key of the session
   that asked for the token, so the reply to the request carries a token id and an expiry and
   nothing secret. Recommended.
3. **The handshake of `password-sha3-v1` under a new name, `token-sha3-v1`.** Same messages, same
   modes of failure, with the token's verifier in the place of the salted password hash. No new
   authentication packet. Recommended over a handshake of its own and over PPAP static identities
   ("Alternatives").
4. **One request code, `Token` (0xD), with an action as its first item**: `Issue`, `Renew`,
   `Revoke`. The code is in the table today and is not answered. Recommended over three codes.
5. **Feature number 5, `SessionToken`.** A peer that lists it answers `Token` and accepts
   `token-sha3-v1`. Recommended.
6. **A token is not rotated when it is used**, and several connections may use one token at the
   same time. Two tabs of a browser share one stored token and reconnect independently; a rotation
   on use makes one of them fail. `Renew` is explicit. Recommended.
7. **Revoking a token closes the sessions that were opened with it.** A setting, on by default.
   Recommended.
8. **The node keeps a verifier that is equivalent to the token**, as it keeps one that is
   equivalent to the password today. The store is an interface; the library ships one that holds
   tokens in memory. Recommended; see "Security" for what this does and does not protect.
9. **The node decides the lifetime.** A caller asks for one and the node's policy caps it.
   Recommended.
10. **A session without a session key gets no token.** That is an anonymous session, and a session
    of a provider that derives no key. Follows from 2.
11. **When.** Before 4.0.0, in esiur-dotnet and esiur-ts. The other libraries answer `Token` with
    `NotSupported` and do not list the feature. See "Compatibility" for why this cannot wait.

Settled 2026-12-14: `Renew` does not keep the old token valid, as "Semantics" assumes.

Decided by the owner on 2026-12-14, after the implementation: `Renew` keeps deriving the new secret
from the session key, although that does not recover from a leaked verifier ("Security"). The
limit is documented here, and the fix is left to a later protocol with key agreement ("Future: a
token provider with key agreement"). Documentation only; no code or wire change.

## Why

`password-sha3-v1` is the only way a browser can authenticate today. It needs the password at every
handshake: esiur-ts asks its provider for it on connect and again on every reconnect
(`loadInitiatorSelfPassword`). An application then has two choices and both are bad. It keeps the
password in memory, and a page reload logs the user out. Or it keeps the password in
`localStorage`, where it does not expire, cannot be revoked, and is the user's password for
everything else too.

Applications that leave REST for Esiur lose what they had: a token that expires, that "remember
me" can lengthen, and that logging out ends. The request code `Token` and `UserOrTokenNotFound`
show that this was planned; `EpRequestToken` is an empty method, and the 2.x token code in
`EpConnection.cs` is commented out.

There is a second reason, smaller. Every password handshake on a plain connection is material for
an offline guess of the password (the challenge is a fast hash of public nonces and the salted
password hash). A client that reconnects with a token puts one password handshake on the wire per
login instead of one per connection.

## Goals and non-goals

Goals:

* A client can stay signed in across reconnects and page reloads without holding the password.
* A token expires, can be revoked by its owner and by the node, and can be listed by the node.
* Nothing that lets a listener sign in is sent, at issue or at use.
* An application can keep its own state with a token (for example: "this session acts for user
  X") and find it again in the session after a token login.
* An older version 2 peer is not broken and is not left waiting.

Non-goals:

* Single sign-on, delegation to a third party, or tokens one node issues and another accepts.
  A token is accepted by the node (or the cluster sharing one store) that issued it.
* Scopes. A token signs in as its identity; what the identity may do is the permissions
  manager's business. An application can narrow a session through its own attributes.
* Replacing `password-sha3-v1`. Its weaknesses are listed in "Security" and stay as they are.
* Tokens for `ResponderIdentity` and `DualIdentity`. A token authenticates an initiator.

## Concepts

A **token** is a record the node keeps:

| Field | |
|---|---|
| `Id` | 16 random bytes, written as 22 characters of base64url. Not secret. |
| `Verifier` | 32 bytes. What the handshake uses in the place of the salted password hash. |
| `Identity`, `Domain` | The account and domain of the session that asked for it. |
| `Issued`, `Expiry` | `Expiry` is absolute and never moves forward except by `Renew`. |
| `LastUsed` | Set at each login with it. The idle timeout counts from here. |
| `Label` | Text from the caller: "Chrome on Windows". Shown when tokens are listed. |
| `Attributes` | A map the application owns. Never sent. Copied into `Session.Variables` at login. |

The **secret** is what the client keeps: 32 bytes. The verifier is
`SHA3-256("esiur-token-verifier-v1" ‖ Secret)`. The client stores the id, the secret and the
expiry; the node stores the verifier and never the secret.

## Wire

### Feature

`protocol-compatibility.md` gets one row:

| Number | Name | The peer that lists it |
|---|---|---|
| 5 | `SessionToken` | answers `Token`, and accepts the authentication protocol `token-sha3-v1` |

A client sends `Token` only to a peer that lists the feature. It cannot do the same for the offer
of `token-sha3-v1` on a first connection: the initiator names its protocol in its first message,
before it has seen the peer's features. It offers the protocol when the application configures it;
a peer without it fails the handshake as an unsupported protocol, with no harm ("Compatibility").
In practice a client holds a token only from a node that listed the feature.

### Request: `Token` (0xD)

The arguments are a list whose first item is the action, an unsigned integer from 0 to 2.

The integer types named here are ranges, not wire widths: every library's composer writes the
smallest integer type that holds a value (a lifetime of 28800 goes out as a `UInt16`, see
"Conformance vectors"), so a reader accepts any integer type whose value is in range.

| Action | Arguments | Reply |
|---|---|---|
| 0 `Issue` | `[0, Lifetime, Label]` | `[Id, Expiry]` |
| 1 `Renew` | `[1, Id]` | `[Id, Expiry]`, a new id |
| 2 `Revoke` | `[2, Id]` | `[Count]` |

* `Lifetime` is an unsigned integer of seconds, 1 to 2³²−1, or `Null` for the node's default. The
  node may give less.
* `Label` is a `String` or `Null`, at most 128 characters; longer is answered `ParseError`.
* `Id` is a `String`. In `Renew` and `Revoke`, `Null` means the token this session was opened
  with; a session opened with a password that sends `Null` is answered `UserOrTokenNotFound`.
* `Expiry` is a `DateTime`, UTC.
* `Count` is an unsigned integer: the tokens revoked, 0 or 1.
* A list with more items is accepted and the rest ignored, so an item can be added later.

The secret of the new token is not in the reply. Both sides compute it:

```
Secret = SHA3-256("esiur-session-token-v1" ‖ SessionKey ‖ IdBytes)
```

`SessionKey` is the key the authentication of *this* session produced (64 bytes for
`password-sha3-v1` and for `token-sha3-v1`), and `IdBytes` are the 16 bytes of the id. The node
computes the secret, keeps the verifier, and forgets the secret. The label in front keeps the
value apart from the cipher key that an encryption provider takes from the same session key.

Answers other than a reply:

| Case | Error |
|---|---|
| The peer has no token store | `NotSupported` |
| The session has no identity, or no session key | `AccessDenied` |
| The node's policy refuses (too many tokens, a refused identity) | `AccessDenied` |
| `Renew` or `Revoke` of an id that is unknown, expired, or of another identity | `UserOrTokenNotFound` |
| An unknown action, or arguments of the wrong type | `ParseError` |

No new exception code. An id that belongs to another identity is answered like an unknown one.

`Token` is rate controlled as a request of its own, apart from calls: by default 10 a minute for
a connection.

### Authentication: `token-sha3-v1`

Header `AuthenticationProtocol` (14) carries the name. The token id goes where
`password-sha3-v1` puts the account: item 1 of the initiator's first `AuthenticationData`
(`[nonce, id]`). Header `Identity` (13) is not sent, by either protocol. The mode is
`InitializerIdentity`; any other mode fails the handshake.

The messages are those of `password-sha3-v1` in that mode, item for item, with two changes:

* where the initiator computes `SHA3(password ‖ salt)`, it uses the verifier;
* the salt the responder sends is an empty byte array.

So the challenges are `SHA3(nonce ‖ Verifier ‖ nonce)` in each direction as today, the initiator
checks the responder's challenge before it answers, and the session key is
`SHA3-512(Id ‖ Verifier ‖ initiatorNonce ‖ responderNonce)` with the id as text, as the identity
is today. Both libraries can run this in `PasswordAuthenticationHandler` with the credential
lookup swapped.

On success the responder sets the session's remote identity to the token's `Identity`, not to the
id, records the id in the session, and copies `Attributes` into the session's variables.

An unknown, expired or revoked id is not refused at once. The responder goes on with a verifier
made from the id and a key of its own (what `CreateUnknownAccountCredential` does for an unknown
account), and the challenge fails exactly as for a wrong password: the initiator checks the
responder's challenge first, finds it wrong, and closes without answering, in the same two round
trips (.NET reports "Connection closed before session establishment completed."). No
"Authentication error." is sent in that case; the responder sends that (`ErrorTerminate`) only
when `Login` refuses a session after a successful handshake, which for tokens happens only when the
token was revoked or renewed between the handshake's lookup and `Login`. A client whose token
fails drops the token and asks for the password.

The responder looks the id up in the store *during* the handshake, which is synchronous in both
libraries, so the store's `Find` blocks the connection's receive path while it runs (.NET waits at
most `LookupTimeout`, 5 s, then takes the unknown-id path). A database-backed store must answer
`Find` from memory or a cache.

## Semantics

### Client

1. Sign in with the password, once.
2. Send `Token` `Issue`. Compute the secret from the session key and the id in the reply. Store
   id, secret and expiry. The password can now be forgotten.
3. On every later connect and reconnect, offer `token-sha3-v1` with the id.
4. Before the expiry (the libraries do it when less than a fifth of the lifetime is left, if the
   application asked for it), send `Renew` on a session opened with the token, compute the new
   secret from that session's key, and replace what is stored.
5. To sign out, send `Revoke` with `Null` and delete what is stored.

A token that fails authentication is deleted and reported to the application as an authentication
failure; reconnecting stops, as it does for a wrong password.

### Node

* `Issue` and `Renew` are refused for a session without identity or session key (decision 10).
* The lifetime given is the smaller of what was asked and `MaximumLifetime`; `Null` gives
  `DefaultLifetime`.
* `Renew` makes a new token with the attributes and label of the old one and removes the old one
  in the same step. Sessions already open with the old one stay open and are now sessions of the
  new one.
* A token is refused at login when `Expiry` has passed, or when `IdleTimeout` is set and has
  passed since `LastUsed`.
* `Revoke`, and the node's own `RevokeAll(identity)` (to call when a password changes or an
  account is disabled), remove the tokens and, by default, close the sessions opened with them
  (decision 7).
* When an identity has `MaximumTokensPerIdentity` tokens, `Issue` removes the one used longest
  ago instead of refusing.

### The session a token was issued to

A session that asks for a token with `Issue` stays what it was: usually a password session. The
node records the id on it as `Session.IssuedTokenId`. `Session.TokenId` still means only "opened
with this token", which is what `Renew` and `Revoke` with `Null` act on, so the two are separate.
`session.TokenId ?? session.IssuedTokenId` is the token of the sign-in a session belongs to, and
this finds every live session of one:

```csharp
server.Connections.Where(c => (c.Session.TokenId ?? c.Session.IssuedTokenId) == id)
```

| Event | `IssuedTokenId` |
|---|---|
| `Issue` | The new id, set before the reply is sent. Refused: unchanged. |
| A second `Issue` on the session | The newer id. The first token works on, but no longer leads to this session: the client keeps the last one it was given. |
| `Renew` of that token, from any session | Moves to the new id, as `TokenId` does. |
| `Renew` by a session neither opened with the token nor given it | That session was given the new token, so it records it too. |
| `Renew` by a session opened with the token | That session's `TokenId` moves; its `IssuedTokenId` is not touched. |
| `Revoke`, expiry, idle timeout, removal to make room | Kept. It says what was issued, not that it still works; ask the store for that. |
| The connection ends | Kept on the `Session` object, so `ConnectionDisconnected` can read it. A reconnect is a new session. |

**Revoking does not close that session by default.** It proved the password and does not depend
on the token, and an account page that revokes another device's token would otherwise end whatever
session asked for it. When a token stands for a whole sign-in, as in a browser whose first tab
types the password and whose other tabs use the token, set
`SessionTokenOptions.CloseIssuingSessionOnRevoke`: `Revoke` requests, `Revoke(id)` and `RevokeAll`
then close it as well. This is an option and not a method that returns the sessions, because a
client's `Revoke` request does not pass through the application, so a method could not act on it;
the line above is that method where one is needed. Two limits:

* A client that still holds the password and has `AutoReconnect` on signs in again after it was
  closed. A browser that should stay signed out keeps no password.
* A password session that never asked for a token belongs to no token. To end an account
  (a password change), also close the connections whose `RemoteIdentity` is the account.

**`SetAttributes` does not reach live sessions**, neither those opened with the token nor the one it
was issued to: it changes the store, and a session copies the attributes when it logs in. An
application that wants them at once sets `Session.Variables` on the sessions the line above finds.
The library does not do it, because `Variables` also holds what the application and other providers
put there: a replaced map does not say which of those to remove, and the session's calls may be
reading them on another thread. A method that does it would have to be a separate one.

### Several connections

One token may open any number of sessions at once (decision 6). `Renew` from one of them
invalidates the secret the others hold in storage; clients that share storage (tabs of a browser)
read it again when a login with it fails, before they give up.

## API

esiur-dotnet:

```csharp
public interface ISessionTokenStore
{
    AsyncReply<bool> Add(SessionTokenRecord token);
    AsyncReply<SessionTokenRecord?> Find(string id);
    AsyncReply<bool> Touch(string id, DateTime lastUsed);
    AsyncReply<bool> Replace(string oldId, SessionTokenRecord token);   // Renew, one step
    AsyncReply<int> Remove(string id);
    AsyncReply<int> RemoveAll(string identity, string domain);
    AsyncReply<SessionTokenRecord[]> List(string identity, string domain);
    AsyncReply<bool> SetAttributes(string id, Map<string, object> attributes);
}
```

* `InMemorySessionTokenStore` in the library. A durable store is the application's.
* `SessionTokenAuthenticationProvider(ISessionTokenStore, SessionTokenOptions)`, registered next
  to the password provider. `SessionTokenOptions`: `DefaultLifetime` (8 h), `MaximumLifetime`
  (30 d), `IdleTimeout` (none), `MaximumTokensPerIdentity` (16), `CloseSessionsOnRevoke` (true),
  `CloseIssuingSessionOnRevoke` (false),
  `CanIssue` (a callback with the session and the request).
* Esiur.AspNetCore: `esiur.UseSessionTokens(store, options => ...)`.
* Caller: `EpConnection.RequestToken(lifetime, label)` gives a `SessionToken` with `Id`, `Secret`
  and `Expiry`; `RenewToken()` and `RevokeToken(id = null)`. To connect with one:
  `AuthenticationProtocol = "token-sha3-v1"`, `Identity = token.Id`, and
  `SessionTokenCredentialProvider(token)`.
* `Session.TokenId`, null for a session opened another way, and `Session.IssuedTokenId`, the token
  the session was last given ("The session a token was issued to"). Both are the node's.

esiur-ts: `connection.requestToken({ lifetimeSeconds, label })`, `renewToken()`,
`revokeToken(id?)`, and `SessionTokenCredentialProvider`. Where the token is kept is the
application's choice; the library gives a `SessionTokenStorage` interface with a `localStorage`
implementation, and re-reads it after a failed login ("Several connections").

## Security

What a token improves over a stored password: it expires; it can be revoked alone; it is useless
at any other service; the password is typed once and then not held; fewer password handshakes are
on the wire.

What it does not change:

* **The node's store is as sensitive as its password table.** A verifier is enough to sign in
  until the token is revoked or expires. Hashing it again on the node would not help, because the
  challenge needs the verifier itself. An application that wants more encrypts the column with a
  key outside the database. The alternative that keeps nothing equivalent on the node is PPAP.
* **A token is as strong as the session that issued it.** The secret is derived from that
  session's key. Whoever can compute the key of a password session (the node, and whoever has
  the salted password hash together with a recording of the handshake) can compute the secrets
  of the tokens issued in it. Such a party can already sign in with the password hash.
* **A script in the page can read the token** from `localStorage`, as it can read a JWT. Expiry,
  revocation and the idle timeout bound the damage; they do not prevent it.
* **A listener on a plain connection** learns token ids and sees challenges. Ids are not secret.
  A challenge is a hash over a 32-byte random verifier, so it is not guessable offline, unlike a
  challenge over a password.
* **Nothing here encrypts traffic.** After a token login the data of a plain connection is as
  readable as before.
* **Renewing does not recover from a leaked verifier.** The session key of a token session is
  `SHA3-512(Id ‖ Verifier ‖ initiatorNonce ‖ responderNonce)`, and the id and both nonces are sent
  in the clear. Whoever holds a token's verifier (a copy of the node's store) and recorded the
  handshake of the session that renewed it can compute that session's key, and from it the new
  token's secret. That holds again for the next renewal, and the next: a leaked verifier follows
  the token through every renewal, and only revoking it, or letting it expire without renewal,
  ends it. Issuing a fresh random secret instead of deriving one would not change this if the
  secret were wrapped under the session key, since the key is computable from the verifier and the
  public nonces. What helps: revocation (`RevokeAll` when a store leak is suspected), a short
  `MaximumLifetime`, and transport encryption (TLS, `wss://`), which keeps the handshake out of a
  listener's recording. A protocol that removes the limit is under "Future: a token provider with
  key agreement".

The unknown-id path and the uniform error keep a node from confirming which ids exist. Token ids
are logged; secrets, verifiers and session keys are not.

## Alternatives

* **PPAP with a static identity.** The browser keeps a key, not a password, and the node keeps
  nothing equivalent. It is the stronger design. It has no expiry, no list of signed-in devices
  and no revocation of one device without a registration store that does not exist yet, and
  esiur-ts support for it in a browser was not checked for this draft. It can come later and
  does not conflict: it is another protocol name.
* **A bearer token as the "password" of a custom provider.** No library change. The token would
  be the salted input of `password-sha3-v1`, which works, but every application then invents
  issue, expiry and revocation, and nothing in the handshake says a token is in use.
* **An application `Login` function on an anonymous session.** Needs `AllowUnauthorizedAccess`,
  leaves `Session.RemoteIdentity` empty, and makes every permissions manager depend on
  application state instead of the handshake.
* **A request that returns the secret.** Simpler by one hash; it puts the secret on the wire of
  every plain connection.

## Future: a token provider with key agreement

A later protocol, under a name of its own (not `token-sha3-v1`), should issue and renew the secret
under a key from an ephemeral key agreement made in the issuing session: ML-KEM, which esiur-dotnet
already has for PPAP, or a Diffie-Hellman exchange such as X25519. A recording of the handshake
together with a stolen verifier would then give nothing, because the agreed key depends on
ephemeral private values that never leave the two peers.

The owner deferred it on 2026-12-14 for two reasons: esiur-ts has no key agreement or KEM today,
and browser WebCrypto is unavailable on plain `http://` pages (it needs a secure context), so a
browser client would need a pure-JavaScript implementation as a new dependency. Being a new
protocol name, it does not conflict with this one: a node can accept both, and clients move to
the new one when their library has it.

## Compatibility

* A peer of an earlier version 2 build does not list feature 5. A client does not send it `Token`.
  It may offer `token-sha3-v1` on a first connection, before it has seen the peer's features
  ("Feature"); the handshake then fails as an unsupported protocol, with no harm.
* **`Token` is not answered today.** `EpRequestToken` returns without a reply, so a caller waits
  until its own timeout. This is why the decision cannot wait for 4.1: after 4.0.0 is released,
  every 4.0 node would hang on a request a later client might send, and only the feature number
  protects them. Whatever is decided here, 4.0.0 should answer `Token` with `NotSupported` when no
  store is configured. That change is one line and is worth making now in all libraries.
* The base version, the handshake packets, the headers and the exception codes do not change.

## Conformance

* The fixture gains: the three `Token` requests and their replies; the secret and the verifier
  for a fixed session key and id; a full `token-sha3-v1` handshake with fixed nonces.
* Interop, both directions between esiur-dotnet and esiur-ts: issue with a password session,
  reconnect with the token, renew, revoke, and the refusals (expired, revoked, unknown id, a token
  of another identity, an anonymous session asking for one).
* A revoked token's open session is closed.

## What the first user needs

Coda.Mail replaces a JWT (8 hours, or 14 days with "remember me") kept in `localStorage`:

* `Issue` with a lifetime of 8 hours or 14 days; the node's `MaximumLifetime` is 14 days.
* A durable store in its own database, and `RemoveAll` when a password changes.
* `Attributes` for "acting as": today a second JWT for the other user with a claim naming the
  real one. With tokens the application signs in as itself and keeps the acting state in the
  token's attributes, so a reconnect restores it.
* Sign-out: `Revoke` with `Null`, which the first tab, still on its password session, cannot send;
  it names the id. With `CloseIssuingSessionOnRevoke` either way ends every tab.

## Not checked for this draft

* The two libraries other than esiur-dotnet and esiur-ts: only that they exist in the workspace.
* Whether PPAP sessions produce a session key of the same length.

## Decisions made in the .NET implementation

Each item is where this document was silent, or where it and the code disagreed; the choice is the
one that matches how `password-sha3-v1` and the other version 2 additions behave. esiur-ts follows
these. Items 1 to 4 were corrections to the text above, which has since been changed to say
the same.

### Corrections to the text above

1. **The token id travels where `password-sha3-v1` puts the account: item 1 of the initiator's
   first `AuthenticationData` (`[nonce, id]`).** Header `Identity` (13) is not sent, by either
   protocol; "Authentication: `token-sha3-v1`" says it carries the id, which is not how the
   password protocol works. On the .NET API, `EpConnectionContext.Identity` is the id (or null, to
   take it from the credential provider).
2. **A wrong secret, and an unknown, expired, idle, revoked or renewed id, do not produce
   "Authentication error."** In `InitializerIdentity` mode the *initiator* checks the responder's
   challenge first; with a dummy or a different verifier that check fails and the initiator closes
   the connection without answering. .NET reports this as "Connection closed before session
   establishment completed." exactly as it does for a wrong password, in the same two round trips.
   "Authentication error." (`ErrorTerminate`) is what the responder sends when `Login` refuses a
   session after a successful handshake; for tokens that happens only when the token was revoked
   or renewed between the handshake's lookup and `Login`, a window of one round trip.
3. **The offer of `token-sha3-v1` cannot wait for feature 5 on a first connection.** The initiator
   names its protocol in its first message, before it has seen the peer's features. The .NET
   client offers it whenever the application configures it; a node without it answers the
   handshake `NotSupported` and the open fails, with no harm ("Compatibility"). What is gated on
   feature 5 is the `Token` request: `RequestToken`, `RenewToken` and `RevokeToken` fail locally
   with `NotSupported` ("The node does not list the SessionToken feature.") and send nothing. In
   practice a client only has a token from a node that listed the feature.
4. **Integers are read by value, not by width.** Every library's composer writes the smallest
   integer type that holds a value: `[0, 28800, label]` goes out as `UInt8 0`, `UInt16 28800`
   (see "Conformance vectors"), and `[Count]` as `UInt8`. The action and the lifetime are accepted
   as any integer type; a reader of the `Revoke` reply reads the count as any integer type.
   "`UInt8`" and "`UInt32`" in "Wire" are ranges.

### Wire

5. **Checks, in this order:** no token store → `NotSupported` (with or without arguments, before
   anything else, so a node without tokens says only that); over the rate → `RateLimitExceeded`;
   the arguments → `ParseError`; the session → `AccessDenied`; `CanIssue` → `AccessDenied`; the
   token → `UserOrTokenNotFound`.
6. **Too few items is `ParseError`**, as for every other version 2 request (`Issue` needs three,
   `Renew` and `Revoke` two). Items after those are not even parsed: only the first three are
   read. `Token` with no arguments at all is `ParseError` on a node with a store.
7. **A lifetime of 0 is `ParseError`.** A token expired when issued is never meant, and reading 0
   as the default would give more than was asked. The largest is `uint.MaxValue` seconds, capped
   by `MaximumLifetime`.
8. **The label limit counts UTF-16 code units** (`string.Length` in .NET, `length` in TypeScript):
   128 is accepted, 129 is `ParseError`.
9. **The id text is canonical**: exactly 22 characters of the base64url alphabet, and the last one
   is one of `A`, `Q`, `g`, `w` (its low four bits are zero), so each id has one text. Anything
   else is not an id: at login it takes the unknown-id path without a store lookup.
10. **Rate control** is a bucket per connection of `RequestsPerMinute` permits (10), refilled evenly
    over a minute and checked before the arguments are read. A request beyond it is answered
    `RateLimitExceeded` and counts as a rate-control denial of the connection
    (`DenialsBeforeConnectionBlock`), as a denied call does. It does not go through resource
    managers: `Token` concerns no resource.
11. **`Revoke` needs an identity, not a session key**; `Issue` and `Renew` need both. An anonymous
    session gets `AccessDenied` for all three.
12. **The `Revoke` reply is a list of one item**, `[Count]`, like the other replies, not a bare value.

### Policy

13. **A token belongs to an identity in a domain.** It is found at login only when the domain of the
    handshake equals the token's (otherwise the unknown-id path), and `Renew` and `Revoke` compare
    both. The domain is the one the client sends in its session headers, as for passwords.
14. **The unknown-id path**: the verifier is `CreateUnknownAccountCredential(id, domain).Hash`
    (HMAC-SHA256 under a key the provider instance makes once) and the salt is *empty*, not the HMAC
    salt the password provider uses: a salt only unknown ids had would mark them. An id or a domain
    longer than 512 UTF-8 bytes fails at once, as in `CallbackPasswordAuthenticationProvider`.
15. **`Find` is waited for during the handshake.** Handshake processing is synchronous in both
    libraries, so `ISessionTokenStore.Find` is waited for, for at most `LookupTimeout` (5 s); a
    lookup that fails or takes longer takes the unknown-id path. A durable store must answer `Find`
    from memory or a cache. `Login` looks the token up again (asynchronously) after the handshake,
    so a `Revoke` or `Renew` that came in between refuses the session.
16. **At login** the token's `LastUsed` is set, the session's remote identity becomes the token's
    identity, `Session.TokenId` the id, and every attribute is written into `Session.Variables`
    (a key already there is replaced).
17. **`Renew`** gives the new token the old one's lifetime (`Expiry - Issued`), capped by
    `MaximumLifetime` as it is now, and its label and attributes. Any session of the account may
    renew any of its tokens; the new secret comes from the key of the session that sends `Renew`.
    `CanIssue` is asked for a renewal too (`Action = Renew`). The sessions open with the old token
    become sessions of the new one (`Session.TokenId` changes), and so does the record of the
    session it was issued to (`Session.IssuedTokenId`).
18. **`CanIssue`** gets a `SessionTokenRequest` it may change: it may set the token's starting
    `Attributes` (an `Issue` starts with none) and shorten `Lifetime`; a lifetime it makes longer is
    capped again, and one of zero or less is `AccessDenied`.
19. **An expired or idle token** is answered `UserOrTokenNotFound` by `Renew` and `Revoke` and left
    as it is. `Issue` removes the account's unusable tokens before it counts towards
    `MaximumTokensPerIdentity`.
20. **The cap** removes tokens by `LastUsed`, then `Issued`, oldest first. The sessions open with a
    removed token stay open: making room is not a sign-out.
21. **Closing on revoke**: the connection that sent `Revoke` closes 100 ms after its reply, so the
    reply arrives; the other sessions of the token close at once. `SessionTokenAuthenticationProvider`
    `.Revoke(id)` and `.RevokeAll(identity, domain)` are the node's own and close sessions too;
    `ISessionTokenStore.RemoveAll` only removes. With `CloseSessionsOnRevoke` off the sessions stay
    open and keep the `TokenId` of a token that no longer exists. The session the token was issued
    to closes only with `CloseIssuingSessionOnRevoke`.
22. **Feature 5 is listed** by a node whose warehouse has a `SessionTokenAuthenticationProvider`
    registered under `token-sha3-v1` *and* whose `EpServer.AllowedAuthenticationProviders` holds
    that name (`EpServer.SessionTokenProvider`). A client never lists it.

### Client

23. **After `RenewToken()`** a `SessionTokenCredentialProvider` used by that connection holds the new
    token, and the connection names the new id when it reconnects.
24. **After `RevokeToken()` of the connection's own token** its credential provider holds no token;
    the node closes the connection and a reconnect fails locally and stops. A provider with no
    credential now fails the open with `AccessDenied` ("Authentication initialization failed.")
    instead of throwing out of the socket's connect callback; this applies to password providers
    too.
25. **A failed login with a token does not delete it** in .NET: the open fails and reconnecting
    stops, as for a wrong password, and the application decides (re-read shared storage, ask for
    the password). esiur-ts, which owns `SessionTokenStorage`, deletes it as "Client" says.
26. **`EpConnectionContext.AuthenticationProvider`** (new) gives a connection its own provider in
    place of the warehouse's, so two connections can hold two tokens.

### Library internals other ports may match

27. `PasswordAuthenticationHandler` runs `token-sha3-v1` unchanged apart from three hooks on the
    provider: `SupportsMode` (only `InitializerIdentity`), `ProveCredential` (the verifier of the
    secret, requiring an empty salt, where passwords compute `SHA3(password ‖ salt)`), and
    `CredentialsAreCopies` (the handler overwrites the handshake's credential buffers when it is
    disposed; the password provider says no, because it may hand out the arrays of its own cache).
    The handler's `Protocol` is now its provider's `DefaultName`, which is virtual.
28. Secrets, verifiers and session keys are never logged; token ids and identities are (Debug: issue,
    renew, eviction; Warning: a failed lookup or a `CanIssue` that threw). The node forgets each
    secret as soon as its verifier is made, and the client clears its copy of the session key and
    the derived secret after making the `SessionToken`.

## Conformance vectors

Produced by esiur-dotnet and checked against an independent SHA3 (Python `hashlib`). They are the
entries named `document`, `issue`, `issued` and `revoked` of the shared fixture below. All values
are hex unless quoted.

Derivations:

| | |
|---|---|
| Session key (64 bytes) | `000102…3f` (the bytes 0 to 63) |
| Id bytes | `fbffbf00112233445566778899aabbcc` |
| Id text | `"-_-_ABEiM0RVZneImaq7zA"` |
| Secret | `973db98266eaf86831a7940d5ab4d88698a922bd54fc288e1929e70fc1ab77e6` |
| Verifier | `c76f38ba14598e10038d709748e9a8b69c8aa6edd1dfd2fb3df6e161102fb4e2` |

A `token-sha3-v1` handshake with that id and secret, domain `"test"`:

| Step | `AuthenticationData` |
|---|---|
| Initiator nonce (20 bytes) | `202122232425262728292a2b2c2d2e2f30313233` |
| Responder nonce (20 bytes) | `404142434445464748494a4b4c4d4e4f50515253` |
| 1, initiator → responder | `[initiatorNonce, "-_-_ABEiM0RVZneImaq7zA"]` |
| 2, responder → initiator | `[responderNonce, <empty bytes>, d6be480d953384c4723110fb4bf4530a4874ac5317d4faae0b8c095cb3c76e3f]` |
| 3, initiator → responder | `[adf63453417c7bc1c68d94bf451c7b9a44d7ba412a9cc30a00663eba075df3ae]` |
| Session key, both sides (SHA3-512) | `ae0ff60a6a92a14a71188b86ad05eae59d230ddada9557a1ae82994f3cc30a1e2f4cbf8093896e3dfa078657dfb2ad272b90b2841a1176ceacd05ca3b708fa79` |

Item 2's challenge is `SHA3-256(responderNonce ‖ verifier ‖ initiatorNonce)`, item 3's
`SHA3-256(initiatorNonce ‖ verifier ‖ responderNonce)`, the key
`SHA3-512(UTF-8 id text ‖ verifier ‖ initiatorNonce ‖ responderNonce)`.

Whole packets with callback id 7: the header byte, the callback id (little-endian `UInt32`), the composed list:

| | |
|---|---|
| `Token` Issue `[0, 28800, "Chrome on Windows"]` | `6d070000004a18080010807049114368726f6d65206f6e2057696e646f7773` |
| Reply `[Id, Expiry]`, id as above, expiry 2026-12-14T20:00:00Z | `a0070000004a2149162d5f2d5f414245694d3052565a6e65496d6171377a41230060a7d51c5adf08` |
| Reply to `Revoke` `[1]` | `a0070000004a020801` |

### The shared fixture

The conformance fixture the two libraries share, `tensor-v1.json`, is generated by esiur-ts
(`tools/gen-tensor-fixture.mjs`, with hashes of Node's own) and is the same file in both. Its token
sections:

| Section | Holds | Checked by |
|---|---|---|
| `tokenDerivations` | session key and id, and the id text, secret and verifier they give | both |
| `tokenIdRejects` | texts that are not the text of an id | both |
| `tokenHandshakes` | the three messages of a `token-sha3-v1` handshake with fixed nonces, composed, and the session key | both, each side |
| `tokenRequests` | `Token` requests as packets: those a client composes, and those any node with a store refuses with `ParseError` | composing in both, refusing in esiur-dotnet |
| `tokenReplies` | the replies as packets | both |

esiur-dotnet reads them in `TensorConformanceFixtureTests.SessionTokens.cs` and, against a live
node, `SessionTokenIntegrationTests`; esiur-ts in `test/conformance/session-token-fixtures.test.ts`.
The answers that depend on the state of the node (`AccessDenied`, `UserOrTokenNotFound`,
`NotSupported`, `RateLimitExceeded`) are in `SessionTokenIntegrationTests` only.
