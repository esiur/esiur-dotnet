# Stream items

Status: accepted on 2026-12-17, implemented in .NET and TypeScript, not released. Python and Go are
not checked ("Work"). It changes the baseline of protocol version 2, so it has to land before
`4.0.0` or not in this form. "Today" below is 4.0.0-preview.2.

## Decisions

The owner accepted all three on 2026-12-17.

1. **`Chunk` carries a list, `[Value]`, instead of the bare value.** Recommended. The alternative,
   a second reply code after 4.0, is sound too; see "Choice of form".
2. **`PullStream` carries a list, `[Execution]`, instead of the bare callback id.** Recommended, for
   the same reason and with a clearer use: pulling several items at once.
3. **Only the shape changes now.** Leased items and pulling several items at once are added after
   4.0.0, as described under "What it makes room for".

## Why

A stream is a function that returns many values: the node answers the call with `Stream`, one
`Chunk` for each item, and `Completed`. Two of its messages are a bare value, and a bare value
cannot grow (`protocol-compatibility.md`, "Single values stay single"):

* **`Chunk` is the item and nothing else.** An item above the peer's limits ends the stream with
  `ParserLimitExceeded` (`tensor-arguments.md`, "Events and stream items"), because there is no
  place for a lease id. A function cannot stream generated images, audio segments or video frames
  above those limits.
* **`PullStream` is the callback id and nothing else.** One request brings one item, and the
  enumerators of .NET and TypeScript send the next request only when the application asks for the
  next item. A pull stream therefore gives at most one item per round trip: 20 a second at 50 ms,
  however fast the function is. .NET infers pull mode for every `IAsyncEnumerable<T>`, which is how
  a token stream is naturally written.

Several `PullStream` requests at once are not a way around the second. A .NET node takes an item
under a lock and sends it after it has released the lock, so two pulls can pass each other.

## Goals and non-goals

Goals:

* Both messages can be given more items later without breaking a 4.0 peer.
* One encoding per message and one code path in each library, as for calls.
* Nothing changes for an application: the same functions, `Chunk(value)` and `for await`.

Non-goals:

* Leased items, pulling several items, resuming a stream after a reconnect, and streams from the
  caller to a function. The first two are sketched below to show that they fit.
* `Stream`, `Progress`, `Warning`, `TerminateExecution`, `HaltExecution` and `ResumeExecution`,
  which stay as they are ("What stays single").

## Wire

| Message | Code | Today | Proposed |
|---|---|---|---|
| reply `Chunk` | `0x9` | `Value` | `[Value]` |
| request `PullStream` | `0x1C` | `Execution` | `[Execution]` |

* Each is a `List` (TDU `0x42`) with at least one item. Items after those a reader knows are
  ignored.
* `Value` is the item as it is written today, in its own TDU, `Null` included. It is the outermost
  value for `MaximumValueDepth` (.NET): the list of the message is not a level, as the items of a
  notification are not.
* `Execution` is the callback id of the stream, an unsigned integer in the fewest bytes, read at any
  width, signed or not, as the other integers of requests are. A negative one, one above UInt32 and
  a float are not a callback id.
* An item that is itself a list is a list inside the list: `[[1, 2]]`.

### Cost

The list adds its header and its length: 2 bytes for an item up to 255 bytes, 3 up to 65,535 and 4
above. Measured with the TypeScript codec of 4.0.0-preview.2:

| Item | Today | Proposed |
|---|---|---|
| `"Hello"` | `49 05 48 65 6C 6C 6F` (7) | `4A 07 49 05 48 65 6C 6C 6F` (9) |
| `5` | `09 05` (2) | `4A 02 09 05` (4) |
| `Null` | `00` (1) | `4A 01 00` (3) |
| text of 1,000 bytes | 1,003 | 1,006 |
| text of 70,000 bytes | 70,004 | 70,008 |

The packet before the value is 5 bytes in both cases. A token of five letters goes from 12 bytes to
14.

## Semantics

### Sender

1. Every `Chunk` is composed this way: the items of a push and of a pull stream, those a relay
   passes on, and those a function that is not a stream sends with `InvocationContext.Chunk` (.NET).
2. An item the peer's limits refuse ends the stream with `ParserLimitExceeded`, as today. The limits
   are checked on the whole packet, so an item within 4 bytes of the packet limit is now refused.

### Reader

1. A `Chunk` without a value, with a value that is not a `List`, or with an empty list ends the
   request at the caller with Management `ParseError`: "A stream item must be a list that starts
   with its value." The connection stays open.
2. A `Value` that cannot be decoded ends the stream as it does today, and the items before it stay
   delivered. Items whose decoding waits for a type definition keep their order, and the result or
   error of the call comes after them. The caller then sends `TerminateExecution` for a stream that
   has not ended, whose answer it does not wait for: the node would otherwise keep the source open.
3. A `PullStream` whose value is not a list that starts with an unsigned integer is answered
   `ParseError`: "PullStream must be a list that starts with the callback id of the stream." An id
   with no active pull stream is answered `NotAllowed`, as today. One without a value is answered
   `ParseError` too; .NET answers it as it answers every request without one ("Request 0x1C needs
   arguments.").
4. Items after the first are not decoded, so one that a reader could not decode, a head for
   instance, does not matter to it.

### Relay

A relay (.NET and TypeScript) is a caller to one node and a node to the other. It reads `[Value]` and
composes `[Value]`. It does not pass on items of the list it does not know: what they mean may
belong to the connection, as a lease id does.

The chunks of a call that is not a stream are passed on too, in their order and before the result.
One the caller's limits refuse ends the call with Execution `ParserLimitExceeded`, and nothing is
sent after it.

## Choice of form

**A second reply code later (the alternative).** `Chunk` stays bare, and after 4.0 a
`LeasedChunk`, say `0xB`, carries `[Value, Leases]` towards peers that list the feature for it. The
protocol already does this for results: `Completed` is bare and `Leased` is `[Value, Leases]`. It
costs nothing now, saves 2 to 4 bytes per item forever, and breaks no preview. What speaks against
it:

* There are two kinds of item for good, in every library and every relay.
* Any addition to an ordinary item, a timestamp for instance, has to use the second kind, and so
  needs the feature. In a list it is one more item that an older peer ignores.

It is a close call. The list is recommended because the wire is open now, one encoding per message is
the rule the other version 2 messages follow (`ml-roadmap.md`, rule 2), and the change is small. If
no more breaks are wanted before 4.0.0, the alternative loses nothing that cannot be had later.

**A new pull request later** is the same choice for `PullStream`. A request outside the baseline can
be probed, so it needs no feature number, but a caller then has to keep both.

**A position in every item** is not proposed. Items arrive in order on one connection, so a caller
can count them. A position is needed only where items may be missing, which a list leaves room for.

### What stays single

* **`Stream`** has no value. A reader ignores one today, in .NET and TypeScript, so a list can be
  added later, for a token that names the stream across connections.
* **`TerminateExecution`, `HaltExecution` and `ResumeExecution`** are a bare callback id, and nothing
  is in view that they would need.

## What it makes room for

Sketches, not part of this change. Each needs a design of its own.

**Leased items.** `Chunk` becomes `[Value, Leases]`, with `Leases` as in a `Leased` reply: one lease
id for each head in `Value`, or `Null`. A head in an item is a value a 4.0 peer cannot decode, so
it is sent only to a peer that lists a feature for it. Towards any other peer the item ends the
stream, as today. Open: whether the caller or the end of the stream releases the leases.

**Several items per pull.** `PullStream` becomes `[Execution, Count]`. The node sends up to `Count`
items, each in a `Chunk`, then answers the request `Completed`. No feature is needed: a 4.0 node
ignores `Count`, sends one item and answers `Completed`, and the caller pulls again. Open: how far
ahead a caller pulls by default, since an item is then made before the application asks for it.

**Resuming.** It needs a name for the stream that outlives the connection (in `Stream`), a node that
keeps the stream and its recent items for a while, and a request that continues it. Neither message
of this document has to change for it.

## Compatibility

Both sides of a connection must have the change. It stays protocol version 2, so a connection with
an earlier 4.0 preview is **not** refused, and streams fail in ways that can be silent:

| Node | Caller | `Chunk` | `PullStream` |
|---|---|---|---|
| preview.2 | new | `ParseError`, or the wrong value when the item is itself a list | refused by .NET; a TypeScript node reads `[5]` as 5 and answers |
| new | preview.2 | the item arrives inside a list: a cast error, or a wrong value where the type is dynamic | answered `ParseError` |

Calls that do not stream are not affected, unless the function sends chunks of its own
(`InvocationContext.Chunk`). The changelog says so under "Breaking for 4.0 previews".

## Work

| Where | What |
|---|---|
| .NET | `SendCallChunk`, `EpReplyChunk`, the two `SendStreamRequest`, `EpRequestPullStream` |
| TypeScript | `sendFunctionResult` for a `Chunk`, `replyChunk`, `sendStreamRequest`, `epRequestPullStream` |
| Python, Go | No streaming functions, according to `tensor-arguments.md`. Check what each does with a `Chunk` it receives. Not checked for this draft. |
| Documents | `protocol-compatibility.md` (baseline), `tensor-arguments.md` ("Events and stream items"), `ml-roadmap.md`, the parity matrix, both changelogs |

A single argument is written bare by `SendReply` and `SendRequest` (.NET) and by `composeArgs`
(TypeScript), so the one-item list has to be made explicitly. This is the likeliest mistake, and it
shows only with items that are not lists.

Two more were found in TypeScript while it was implemented. `compose` writes an array of resources
as a `ResourceList` (`0x43`), so `[Value]` with a resource as the item is put together item by item
and not composed as an array. And a plain `number` is written as a signed integer, so the callback id
is given as a `u32`; until then esiur-ts sent the id of a `PullStream` as `Int8`, `Int16` or
`Int32`, as it still does for the three requests that stay a bare id.

## Conformance

`tensor-v1.json` gains, with the count of its entries corrected in `tensor-type.md`:

* `streamItems` (9): the packets for `Null`, an integer, a text, a text of 300 bytes, an empty list,
  a list, a tensor and a record, and one with two items after the value that a reader has to ignore;
* `streamItemRejects` (5): no value, a bare text, a bare `Null`, a bare typed list, an empty list;
* `pulls` (6) and `pullRejects` (5): ids of 1, 2 and 4 bytes, an id as `Int64`, an extra item; a
  bare id, an empty list, and a text, a float and a negative integer as the first item.

That is 25 entries, 1270 in the file.

Tests in both libraries: push and pull streams, a stream through a relay, a chunk of a call that is
not a stream, and the interop tests in both directions. Existing tests that write a `Chunk` by hand
change with it (`LeaseWireIntegrationTests`). The new tests are `StreamItemIntegrationTests` (.NET),
`test/protocol/stream-items.test.ts` and `interop/stream-items.test.ts` (esiur-ts).

## Open questions

1. **Should several items per pull be built now?** It is a small loop on the node and a default to
   choose on the caller. It can follow in 4.1 without a break, so it does not have to hold 4.0.0.
2. **Should .NET infer push for `IAsyncEnumerable<T>`?** That would also remove the round trip per
   item, with no wire change, but a slow reader would then have no way to slow the function down.
