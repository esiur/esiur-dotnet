# Protocol compatibility

Status: implemented, not released. Part of protocol version 2.

Protocol version 2 is meant to be the last version that two peers have to share exactly. This
document is the contract that makes that possible: what a peer does with what it does not know,
how a peer says what it can do, and which parts of the wire format are frozen. A later addition
that follows these rules reaches an older version 2 peer without breaking it, and needs a feature
number, not a new protocol version.

## The base version

Session header 0, `Version`, names the base encoding: the packet framing, the TDU and TRU
encodings, the handshake, and everything listed under "Baseline" below. Two peers must state the
same base version; an absent header means version 1. The base version changes only when bytes that
every version 2 peer already reads have to change their meaning.

## Features

Session header 23, `Features`, is a list of unsigned integers, sent as `TypedList<UInt16>` in
every header map that carries `Version`. Each number names something the sender *answers or
understands*. A reader accepts a list of integers of any width, ignores numbers it does not know,
and treats an absent header, or a value that is not a list of integers, as an empty list. The
header never fails a handshake.

A peer uses an optional feature only towards a peer that lists it.

| Number | Name | The peer that lists it |
|---|---|---|
| 1 | `Reattach` | answers `ReattachResource` |
| 2 | `ReattachRegions` | reads the `Ages` argument of a reattach and answers with `Regions` (tensor-reattach.md) |
| 3 | `Journal` | answers `QueryResourceJournal` |
| 4 | `KeepAlive` | answers `KeepAlive` |
| 5 | `SessionToken` | answers `Token`, and accepts the authentication protocol `token-sha3-v1` (session-token.md). Listed only by a node with a token store. |

Numbers are assigned in this table and never reused. What uses them today:

- A proxy that has to take the state of a resource again reattaches when the node lists
  `Reattach`. Otherwise it attaches again: after a reconnect it resolves the link and attaches,
  and within a session it detaches first, because a node may refuse a second attach, and then
  makes its event subscriptions again, which a node drops with the detach.
- A connection sends `KeepAlive` only to a peer that lists it.
- A connection sends `Token` only to a peer that lists `SessionToken`. A node without a token
  store answers `Token` with `NotSupported`, with or without arguments.

`ReattachRegions` and `Journal` are informative today: an older node ignores the `Ages` argument,
and a journal query is answered with an error by a node that has no journal.

### Baseline

Everything else in version 2 is baseline and needs no feature: tensors (with the `BFloat16`
element of `tensor-bfloat16.md` and the `Float8E4M3` and `Float8E5M2` elements of
`tensor-quantized.md`), the well-known definitions of `tensor-quantized.md`, the ragged tensors of
`tensor-ragged.md`, packed float lists, `PropertyRegionModified`, tensor heads,
`GetPropertyRegion`, `SetPropertyRegion`, the leased arguments and results of
`tensor-arguments.md`, the call deadlines of `call-deadline.md`, and the requests every library
answers. A request outside the baseline that
has no feature number is probed: the answer `NotSupported` or `NotImplemented` means the peer does
not have it.

The leases of `tensor-arguments.md` put these items in the baseline:

- **Call requests.** `InvokeFunction` is `[ResourceId, Index, Arguments, Leases]`, `StaticCall`
  `[TypeId, Index, Arguments, Leases]` and `ProcedureCall` `[Name, Arguments, Leases]`.
  `Arguments` is a positional `List` or a `TypedMap<UInt8, Dynamic>` keyed by argument index; a
  bare value or a dynamic `Map` is answered `ParseError` ("The arguments must be a list or an
  indexed map."). `Leases` is always present: a `TypedList<UInt32>` with one lease id per head in
  `Arguments`, in byte order, or `Null` when there is no head. A call request therefore ends in an
  item of its own and stays appendable.
- **Reply `Leased` (0x3)**, `[Value, Leases]`: an ending reply to a call whose result holds a head.
- **Request `GetLeaseRegion` (0x7)**, `[LeaseId, Offset, Size]`, answered as `GetPropertyRegion`
  is, with `[Age, Value]` and an age of 0.
- **Notification `LeaseEnded` (0xC)**, `[Leases, Code]`: leases ended by their owner or released
  by their holder.
- **Exception codes** 48 `LeaseNotFound` and 49 `TransferFailed`, both Management errors.

`tensor-quantized.md` puts these items in the baseline:

- **FP8 elements.** TRU `0x1A` `Float8E4M3` (OCP E4M3, JSON `float8_e4m3fn`) and `0x1B`
  `Float8E5M2` (OCP E5M2, `float8_e5m2`), one byte each, valid only as the element of a tensor
  like `Float16` and `BFloat16`.
- **Well-known definitions.** TypeDef ids `0xFFFFFFFFFFFFFF00` to `0xFFFFFFFFFFFFFFFF` are
  reserved for definitions every library builds in with the same id, name and members;
  `0xFFFFFFFFFFFFFF01` is the record `Esiur.QuantizedTensor` and `0x…FF00` is unused. No id
  counter reaches the range, and a registration in it, or of a local type with a well-known
  name, is refused.
- **The `LocalType64` rule.** A well-known definition is written as `LocalType64` and its id
  (`46 01 FF FF FF FF FF FF FF`, `C6 …` when nullable), on a connection or not, and is never
  fetched, cached per domain, synced or returned by `LinkTypeDefs`. `RemoteType64` with an id in
  the range, and `LocalType64` with an id in it that the reader has no built-in for, are parse
  errors. `TypeDefById` for a well-known id is answered with a fixed `TypeDefInfo`.

`tensor-ragged.md` puts these items in the baseline:

- **Ragged tensors.** TRU `0x4A` `Ragged` (`0xCA` nullable): the element, a rank of 2 to 8 and one
  size per dimension, `0xFFFFFFFE` for a ragged dimension, never dimension 0. A value is the
  `Typed` TDU with the offsets of each ragged dimension, outermost first, then the elements.
- **Ragged heads.** A ragged value's descriptor and offsets with no elements, valid in seven of the
  eight head positions of `tensor-arguments.md`: not as the `Value` of `PropertyRegionModified`,
  which stays a tensor or a tensor head.
- **Regions of a ragged value** address its values tensor, in `GetPropertyRegion`,
  `GetLeaseRegion`, `SetPropertyRegion`, `PropertyRegionModified` and the `Regions` of a reattach
  reply. A ragged `Value` of a region is refused.

`call-deadline.md` puts these items in the baseline:

- **`Deadline`**, an optional item after the `Leases` of `InvokeFunction`, `StaticCall` and
  `ProcedureCall`: the milliseconds the call has left, an integer from 0 to 2,147,483,647, or
  `Null` for none. Any other value is answered `ParseError`. A node that does not know it ignores
  it.
- **Exception code** 50 `DeadlineExceeded`, a Management error.

The cancel of `call-deadline.md` ("Cancel", item 2 of `review-follow-ups.md`) adds no request and
needs no feature number:

- **`TerminateExecution` (0x1D)** is accepted for any call in progress, not only a stream. A call
  that is not a running stream is answered `Cancelled` and the request `Completed`. A node that
  cancels only streams answers `NotAllowed`, which the caller ignores.
- **Exception code** 51 `Cancelled`, a Management error ("The call was cancelled.").

`stream-items.md` puts these items in the baseline:

- **Reply `Chunk` (0x9)** is `[Value]`, a `List` that starts with the item, and not the bare item.
  The list is not a level of nesting of the item.
- **Request `PullStream` (0x1C)** is `[Execution]`, a `List` that starts with the callback id of the
  stream, and not the bare id. `TerminateExecution`, `HaltExecution` and `ResumeExecution` stay a
  bare id.
- A value that is not such a list is a `ParseError`: it ends the request a `Chunk` answers, and
  answers a `PullStream`. Items after the first are ignored.

The serving library (`serving.md`) changes no request either:

- **Exception code** 52 `Busy`, an Execution error: the node's queue is full, or it is stopping.
  Try again, or elsewhere.
- **An `AsyncException` a function raises** is answered by a .NET or Python node as an Execution
  error with its own code and its message alone.

## What a peer does with what it does not know

| Received | Rule |
|---|---|
| Unknown session header key | Ignored. Its value must be a TDU that version 2 can frame. |
| Unknown notification code | Ignored. |
| Unknown request code | Answered with the Management error `NotSupported`, whether or not it carries a value. A request a library knows and does not implement is answered `NotSupported` or `NotImplemented`. |
| Unknown reply code | The request it answers fails locally with `NotSupported` ("Reply 0xNN is not supported."). It never stays pending. |
| Request with too few arguments, or arguments that cannot be read | Answered with the Management error `ParseError`. Every request is answered. |
| Call request with an inline argument tensor above the receiver's allocation limit | Answered with the Management error `ParserLimitExceeded`, not `ParseError`. |
| More arguments, reply items or notification items than the reader knows | The extra items are ignored. |
| Property or event notification whose *value* cannot be decoded | The notification is dropped and the connection stays open. For a property the copy is no longer trusted and is resynchronized. A value that passes a parser limit still closes the connection. |
| Notification for an index the type does not have | Dropped. |
| Unknown exception code | Kept as its number. |
| Unknown field of a type definition | Ignored. |
| Packet of method `Extension` | Ignored. |

A receiver refuses a value whose lists, maps, tuples and records are inside one another more than its
limit, as it refuses any value above a parser limit: .NET takes 128 levels, the outermost included
(`ParserConfiguration.MaximumValueDepth`; 0 turns it off, and a value the stack of the thread cannot
hold is still refused). A call with such a value is answered `ParserLimitExceeded`, a reply fails
its request with it. The limit is not told to the peer.

What the rules do not cover:

- The items before the value of a notification are frozen. One that is missing or cannot be read
  still closes the connection.
- The first attach is strict: a property value that cannot be decoded fails the attach.
- Taking a property whole again helps only when the state can be decoded. While the node still
  holds a value the proxy cannot decode, the proxy keeps its last value.
- A tensor head is allowed in eight positions: the four property positions of `tensor-large.md`
  (a property value in an attach or reattach reply, the value of `PropertyModified` and of
  `PropertyRegionModified`), an argument of a call request, the value of a `Leased` reply, and a
  field or element of a record or tuple that is such an argument or value. Anywhere else (an event
  argument, a list item or map value, a field two records deep, the value of `Completed` or
  `Chunk`, and the `Value` of a region reply to `GetPropertyRegion` or `GetLeaseRegion`, which is
  reserved for a later bulk-stream feature) it is a value that cannot be decoded, and is treated as
  one: a request is answered `ParseError`, a reply fails its request with `ParseError`, a
  notification is dropped. It never closes the connection.

## What a sender may do

- **Append only.** A new argument, reply item or notification item goes after the existing ones.
  In a notification the items before the value are frozen and new items follow the value.
- **Integers** are sent in the narrowest width that holds them and read at any width. The
  generation of a cursor is 16 raw bytes and a timestamp is a `DateTime`; these two are frozen.
- **Single values stay single.** A request or reply that is one bare value, not a list
  (`AttachResource`, the reply of `SetPropertyRegion`, `GetResourceIdByLink`), cannot grow. What it
  would need later is a new request.
- **A new value type** (a TDU or TRU identifier) is sent only to a peer that lists the feature
  that introduces it.
- **A new reply code** that does not end a request is sent only to a peer that lists the feature
  that introduces it: an older peer ends the request when it sees one.

## Permission denials

| Request | Error type | Code |
|---|---|---|
| `AttachResource`, `ReattachResource` | Management | `AttachDenied` |
| `SetProperty`, `SetPropertyRegion` | Exception | `SetPropertyDenied` |
| `InvokeFunction` | Management | `InvokeDenied` |

## Keep-alive

`KeepAlive` carries `[Time, Interval]`: the sender's UTC time and the milliseconds since its
previous keep-alive, 0 for the first. The reply is `[Time, Jitter]`: the receiver's UTC time and
the absolute difference, in milliseconds, between `Interval` and the time since the receiver got
the previous keep-alive, 0 for the first.

A node may answer late: one that serves a synchronous function reads no request of that connection
until it returns. A peer that waits for the answer allows for that, and takes anything it receives
meanwhile as a sign of life (`connection-state.md`).

## Reserved identifiers

Nothing here is implemented. The values are set aside so that later additions do not collide.

| Range | For |
|---|---|
| TRU `0x1C`–`0x1F` | New numeric element types (complex, quantized). `0x19` is `BFloat16`, assigned by `tensor-bfloat16.md`; `0x1A` and `0x1B` are `Float8E4M3` and `Float8E5M2`, assigned by `tensor-quantized.md`. |
| TRU `0x4B`–`0x4F` | Other tensor forms (compressed content, sparse; `0x4B` provisionally for F). `0x4A` is `Ragged`, assigned by `tensor-ragged.md`. |
| Tensor element bit 7, rank 9–254 | Rejected by every library today; reserved for an extended descriptor. The same holds for the element and the rank of a ragged descriptor. |
| TypeDef ids `0xFFFFFFFFFFFFFF02`–`…FF` | Well-known definitions (F). A reader refuses one it has no built-in for. |
| The item after `Size` of the region requests: item 4 of `GetPropertyRegion`, item 3 of `GetLeaseRegion` | `Component`: absent or `Null` for the values tensor, an unsigned integer for the offsets of a ragged dimension. F's codec items follow it. A peer of today ignores the item and answers with a region of the values tensor, so it is sent only to a peer that lists the feature that defines it. |
| A ragged head that carries no offset list | A head whose offsets are loaded, through `Component`. Every library refuses it today ("Validation of a value" of `tensor-ragged.md`), as a head in a region reply is. |

`UInt128`, `Int128` and `Decimal` have identifiers and are not tensor elements today.

The last two rows were reserved on 2026-12-10 (`review-follow-ups.md`, item 4), for a ragged value
with more offsets than a head can carry (`tensor-ragged.md`, open question 2). Both can be added to
a released version 2 under a feature number, so nothing is defined now beyond the place.

The features header for the four features above is `88 06 48 06 01 02 03 04` in every library,
and `88 03 48 06 04` for `KeepAlive` alone.

## Where each library stands

| | .NET | TypeScript | Python | Go |
|---|---|---|---|---|
| `Reattach`, `ReattachRegions`, `Journal` | yes | yes | no | no |
| `KeepAlive` (answers) | yes | yes | yes | yes |
| `BFloat16` tensor elements (baseline) | yes | yes | yes | yes |
| `Float8E4M3` and `Float8E5M2` tensor elements (baseline) | yes | yes | yes | yes |
| Well-known `Esiur.QuantizedTensor` record and its validation at the member boundary (baseline) | yes | yes | yes | yes |
| Leased arguments and results, `GetLeaseRegion`, `LeaseEnded` (baseline) | yes | yes | yes | yes |
| Ragged tensors (TRU `0x4A`), ragged heads and leases, regions of the values tensor (baseline) | yes | yes | yes | yes |
| Call deadlines: sends `Deadline` and ends a call at it (baseline) | yes | yes | yes | yes |
| Cancels any call with `TerminateExecution`, code 51 `Cancelled` | yes | yes | yes | yes |
| Knows code 52 `Busy` | yes | yes | yes | yes |
| `Chunk` as `[Value]` and `PullStream` as `[Execution]` (`stream-items.md`, baseline) | yes | yes | no streams; not checked | no streams; not checked |
| Serves batched functions (`serving.md`) | yes | no | yes | no |
| Forwards leases as a relay | yes | yes | no relay | no relay |
| Refuses an oversized event argument on the sender, per connection | yes | yes | yes | yes |
| Sends `KeepAlive` (`connection-state.md`) | yes, as a client | yes, as a client | no | no |
| Answers `Token` with `NotSupported` without a token store | yes | yes | no | no |
| `SessionToken`: `Token`, `token-sha3-v1` (session-token.md) | yes | as a client | no | no |
| Attaches again when the node does not list `Reattach` | yes | yes | always | always |
