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

Numbers are assigned in this table and never reused. What uses them today:

- A proxy that has to take the state of a resource again reattaches when the node lists
  `Reattach`. Otherwise it attaches again: after a reconnect it resolves the link and attaches,
  and within a session it detaches first, because a node may refuse a second attach, and then
  makes its event subscriptions again, which a node drops with the detach.
- A connection sends `KeepAlive` only to a peer that lists it.

`ReattachRegions` and `Journal` are informative today: an older node ignores the `Ages` argument,
and a journal query is answered with an error by a node that has no journal.

### Baseline

Everything else in version 2 is baseline and needs no feature: tensors, packed float lists,
`PropertyRegionModified`, tensor heads, `GetPropertyRegion`, `SetPropertyRegion`, and the requests
every library answers. A request outside the baseline that has no feature number is probed: the
answer `NotSupported` or `NotImplemented` means the peer does not have it.

## What a peer does with what it does not know

| Received | Rule |
|---|---|
| Unknown session header key | Ignored. Its value must be a TDU that version 2 can frame. |
| Unknown notification code | Ignored. |
| Unknown request code | Answered with the Management error `NotSupported`, whether or not it carries a value. A request a library knows and does not implement is answered `NotSupported` or `NotImplemented`. |
| Unknown reply code | The request it answers fails locally with `NotSupported` ("Reply 0xNN is not supported."). It never stays pending. |
| Request with too few arguments, or arguments that cannot be read | Answered with the Management error `ParseError`. Every request is answered. |
| More arguments, reply items or notification items than the reader knows | The extra items are ignored. |
| Property or event notification whose *value* cannot be decoded | The notification is dropped and the connection stays open. For a property the copy is no longer trusted and is resynchronized. A value that passes a parser limit still closes the connection. |
| Notification for an index the type does not have | Dropped. |
| Unknown exception code | Kept as its number. |
| Unknown field of a type definition | Ignored. |
| Packet of method `Extension` | Ignored. |

What the rules do not cover:

- The items before the value of a notification are frozen. One that is missing or cannot be read
  still closes the connection.
- The first attach is strict: a property value that cannot be decoded fails the attach.
- Taking a property whole again helps only when the state can be decoded. While the node still
  holds a value the proxy cannot decode, the proxy keeps its last value.
- A tensor head where a head is not allowed (an event argument, or nested in a value) is a value
  that cannot be decoded, and is treated as one.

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

## Reserved identifiers

Nothing here is implemented. The values are set aside so that later additions do not collide.

| Range | For |
|---|---|
| TRU `0x19`–`0x1F` | New numeric element types (complex, bfloat16, quantized). |
| TRU `0x4A`–`0x4F` | Other tensor forms (compressed content, sparse). |
| Tensor element bit 7, rank 9–254 | Rejected by every library today; reserved for an extended descriptor. |

`UInt128`, `Int128` and `Decimal` have identifiers and are not tensor elements today.

The features header for the four features above is `88 06 48 06 01 02 03 04` in every library,
and `88 03 48 06 04` for `KeepAlive` alone.

## Where each library stands

| | .NET | TypeScript | Python | Go |
|---|---|---|---|---|
| `Reattach`, `ReattachRegions`, `Journal` | yes | yes | no | no |
| `KeepAlive` (answers) | yes | yes | yes | yes |
| Sends `KeepAlive` | no (timer not started) | no | no | no |
| Attaches again when the node does not list `Reattach` | yes | yes | always | always |
