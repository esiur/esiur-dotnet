# Tensors above the limits as arguments and return values

Status: implemented in all four libraries. Workstream K of `ml-roadmap.md`. A wire change, and part
of the baseline of protocol version 2.

Names below are written in .NET style (`PascalCase`); TypeScript uses the same names in
`camelCase`, Python in `snake_case`, Go in `PascalCase` on `ep.Config` and the connection.

## Decisions for the owner

Decided 2026-12-08: the owner accepted all nine items below as written. Decision 7 was changed on
2026-12-10 by `pre-freeze-changes.md`, and is written below as it now stands.

1. **The form: leases.** A tensor that does not fit travels as a head, and its elements are served
   by a **lease**: a connection-scoped handle the receiver reads in chunks at its own pace. The
   alternatives (a transfer addressed by the call's callback id, pulled or pushed with credit, and
   generic message fragments) are compared under "Choice of form". Recommended: leases.
2. **Codes.** Request `0x7` `GetLeaseRegion` (the last free code of the invoke group), reply `0x3`
   `Leased` (an ending reply, next free in the success group), notification `0xC` `LeaseEnded`
   (next free in the manage group), exception codes 48 `LeaseNotFound` and 49 `TransferFailed`.
   Request codes `0x16` and `0x17` stay free. The alternative that spends no request code, reading
   leases with `GetPropertyRegion` and releasing them with `DetachResource` behind a reserved
   resource-id range, is rejected: it puts two code paths, one of them unchecked, behind one
   request code.
3. **Lease reads are not seen by the managers.** Holding a lease id on the connection it was given
   on is the permission: the `Execute` check of the call covers its arguments, and the node chose
   to return its result. The alternative, an `ActionType.ReadLease`, gives an audit hook and costs
   a manager evaluation per chunk in four libraries.
4. **Where a head is valid**: an argument of a call or a field or element of a record or tuple that
   is an argument; the value of `Leased` or a field or element of a record or tuple that is that
   value. Not list items, map values, events or stream items. The narrower choice is "an argument
   and the return value only", which leaves out the record of tensors that workstream E recommends.
5. **Argument framing.** Every node reads two forms, the positional `List` and the indexed
   `TypedMap<UInt8, Dynamic>`, and a head may be in either. The bare single value and the dynamic
   `Map` (`0x46`) stop being argument forms. Every call request gains a `Leases` item that is
   always present (`Null` when there is no head), so a call without heads grows by one byte and the
   request stays appendable after 4.0.
6. **`MaximumTensorSize` keeps its meaning** (property heads only). Arguments and results are
   bounded by acceptance bounds checked from the heads before any read: `MaximumArgumentLoad`
   256 MiB per connection at the node, `MaximumResultLoad` 256 MiB per call at the caller,
   `MaximumLeasedBytes` 256 MiB per connection at the owner of result leases, `LeaseIdleTimeout`
   60 s. Any default above 0 lets an authorized peer make the other side allocate that much.
7. **A lease is a snapshot.** Every read of a lease gives the bytes the tensor had when the lease
   was registered. `LeaseCopies` has three values, `None`, `Results` and `All`, and `Results` is the
   default: a result lease is copied when it is registered, an argument lease serves the caller's
   own tensor by reference. A lease that returns to its owner is not changed. Changed on 2026-12-10
   by `pre-freeze-changes.md`; before it, every lease served by reference, "the owner must not
   change a leased tensor" was advice, and `LeaseCopies` was a boolean, off by default.
8. **Results outlive the call.** A result lease can be read later and in parts, or passed back to the
   node that made it without moving its elements (return to owner), which keeps it alive. A handle
   passed to a third peer is loaded by the library and sent as any tensor; only a relay forwards a
   handle without loading it (forwarding lease), and it holds no elements.
9. **Events stay refused**, and every library now refuses an oversized event argument on the
   sender, per connection, instead of throwing into the emitter or making the receiver close.

## Why

Before K, a tensor above the receiver's `MaximumAllocationSize` (4 MiB by default), or a set of
tensors above the packet limit, could not be an argument or a return value (`tensor-type.md`,
"Limits"). An image batch, a KV cache or the output of an encoder passes 4 MiB easily. A .NET or
TypeScript caller failed the call before sending (`ParserLimitExceeded`), and a node ran the
function, computed the result and answered `ParserLimitExceeded` instead of it. Python and Go
checked only the packet limit, so a tensor between the two limits was sent and refused by the
receiver's decoder. The ways out were to raise the limits on both sides, which stops working where
the limits are there for a reason (`tensor-large.md`, "Why") and above 8 MiB toward esiur-ts, whose
framing caps every inbound packet at 8 MiB, or to write the function around a resource or a pull
stream of regions.

`tensor-large.md` already moves a large property value as a head and region reads, at the
receiver's pace. This design gives arguments and return values the same treatment, without the
parts of a property load that exist because a property changes.

## Goals and non-goals

Goals:

* A function takes and returns tensors of any size the two processes can hold, with the default
  limits, in all four libraries, including a Python or Go client with no warehouse.
* No receiver allocates more than it agreed to, and the agreement is local to the receiver and
  checked before any element moves.
* Every packet of a transfer is within the limits both sides advertise; with the defaults none
  carries more than 1 MiB of elements.
* The bytes of a transfer queued on a socket are bounded in both directions, by the reader's window
  and by the sender's own socket, not by the socket's bound.
* A function that needs part of a large argument reads only that part; a caller that needs part of
  a large result reads only that part.
* Lease reads and property region reads share one request tail and one reply shape, so F's codecs
  and Q2's bulk streams reach arguments and results with one change each.

Non-goals:

* Events with large tensors (see "Events and stream items").
* Heads in stream items (`Chunk` replies).
* Large values that are not tensors, and tensors nested deeper than one record or tuple.
* Fragmenting packets (`tensor-large.md`, non-goals).
* `SetProperty` with a head (open question 4).
* Keeping a lease across a reconnect. A call is not resumed either.
* Atomic snapshots of a tensor its owner keeps changing (decision 7).

## Concepts

**Lease.** A tensor that one side of a connection makes readable to the other side for a time,
under a lease id. It is read with `GetLeaseRegion` and ended with `LeaseEnded`. It exists only on
the connection it was created for, and it never changes: it has one revision, 0.

**Snapshot.** A rule of the protocol, since 2026-12-10: every read of a lease, at any time until it
ends, gives the bytes the tensor had when the lease was registered. `Age` 0 already says so on the
wire, and no byte changed with the rule. The owner keeps it by copying or by not changing the
tensor (see "Owner: serving a lease", `LeaseCopies`). It is what makes decision 3 sound: a holder
could have loaded the whole value at once, so a read of it later gives nothing new, and a lease is
never a view of something that changes.

**Owner and holder.** The owner serves the lease; the holder was given its id. For an argument the
caller owns and the node holds; for a return value the node owns and the caller holds.

**Leased value.** A head in a call request or a `Leased` reply, together with the lease that serves
its elements. A message lists its lease ids once, in `Leases`, in the order its heads appear in the
bytes.

**Handle.** The holder's local object for a lease (`TensorLease`): the head, `GetRegion`, `Load`,
`Release`. A library gives it to code that asks for one instead of a loaded tensor. A handle belongs
to the session it was received on (one connection from its opening to its close), not to the
connection object: a reconnect of the same object is a new session.

**Load.** The holder reading a whole lease into a buffer of the head's shape, in chunks.

**Forwarding lease.** A lease whose owner holds no tensor and answers each read by reading a lease
it holds on another connection. Only a relay creates them (see "Relay").

**Return to owner.** A handle sent back on the session it came from. The message names the
receiver's own lease id, and no elements move. The receiver gets the leased tensor and must not
change it: a function that wants a changed tensor returns a new one, which is a new lease. State
that changes belongs in a tensor property, which has region writes, ages, `RevisionConflict` and
the managers.

## Choice of form

The roadmap asks for the temporary-resource form of `tensor-large.md` (open question 4) to be
compared with a transfer built into the invoke path. Four designs were worked out.

* **A real temporary resource** (a resource with a tensor property in the sender's warehouse,
  attached and read by the receiver). It needs an attach round trip and a type definition fetch,
  a warehouse on the sender (so a Python or Go client without one, and a browser, cannot send a
  large argument), the managers on attach and on every read, the 128 pending-attachment limit, the
  property-load machinery (ages, ordering behind notifications, resynchronization) and cleanup
  through `ResourceDestroyed`, which Python and Go neither send nor handle. The lease keeps its
  shape (an id, region reads, an end) and drops all of that.
* **A pull transfer addressed by the call's callback id.** A `HeldResult` non-ending reply keeps
  the caller's entry alive, a pull names `(Invocation, Side, Item)`, and `TerminateExecution`
  releases. It is close to this design and shares its bounds. It needs a table of received calls
  and `TerminateExecution` in Python and Go, a `Side` item because callback ids are per requester,
  a third meaning for `TerminateExecution` without a manager check, and its result elements live
  only as long as the request.
* **A push transfer with credit.** The receiver grants credit after its checks and the sender
  pushes regions in plan order. It sends each byte once and needs no request per chunk. It is a
  second way of moving regions beside `GetPropertyRegion` (F and Q2 would cover both), has no
  partial reads of a result, adds a request that is never answered and needs a paced sender with an
  unsent-byte count on every socket for every region.
* **Generic fragments** (any request or reply above the packet limit sent as Extension packets and
  reassembled). It touches no value-layer rule, but reverses the non-goal of `tensor-large.md`,
  makes the receiver buffer the whole message (twice in .NET while it parses), makes a relay store
  and forward, gives no partial access, and puts F's codec on whole messages beside the one on
  region reads.

The lease wins on the points that decide K:

1. **`Completed` ends the request, as today.** `Leased` is an ending reply; the reads that follow
   are independent requests with their own callback ids. No entry outlives its reply in any
   library, and no reply code that does not end a request is added.
2. **The reader pulls**, so it controls its memory and the bytes queued for it, as a property load
   does. The owner adds a guard on its own socket (from the push design), so a read reply is never
   dropped by a full socket.
3. **One region shape.** `GetLeaseRegion` ends in the `Offset` and `Size` of `GetPropertyRegion`
   and is answered with the same `[Age, Value]`. F and Q2 change that shape once.
4. **Python and Go need nothing they lack.** No table of received calls, no `PullStream`,
   `TerminateExecution` or streaming. A pure client answers lease reads at the connection level,
   next to `KeepAlive`. Lease reads and their replies are handled at the connection level, so the
   ordering hazard of their concurrent handlers (a packet dispatched before the handler of the
   request it belongs to has run) does not arise for them. The one unrequested packet, `LeaseEnded`,
   can overtake a call handler that runs later (Python, Go and TypeScript decode a call's `Leases` in
   that handler). A holder never releases a handle that a request in flight carries ("Caller",
   step 5), so only a caller giving up or an idle timeout can do that, and both mean the call should
   fail: the handler's later read, or its lookup of a return-to-owner id, fails and the call is
   answered `TransferFailed`.
5. **No callback-id namespaces on the wire.** A lease id says whose it is by its low bit.
6. **A result can outlive the call**: read later, in parts, passed back without moving (a KV cache
   that stays on the node), or passed on.
7. **A cancellation lever.** A caller that gives up ends its argument leases, and a node that is
   still loading fails the call without running the function. A non-stream call that runs is
   cancelled only at its deadline (`call-deadline.md`).

What the lease costs: an explicit release (a few bytes per result), an idle timeout for leases the
holder forgets, heads paired with ids by byte order rather than in place, and a request code.

## Wire

### Call requests

No document described the call requests until now; this section is that description, and
`tensor-large.md` and `protocol-compatibility.md` refer to it. Each request's value is one `List`:

| Request | Code | Items |
|---|---|---|
| `InvokeFunction` | `0x0` | `ResourceId`, `Index`, `Arguments`, `Leases`, `Deadline` |
| `ProcedureCall` | `0x19` | `Name`, `Arguments`, `Leases`, `Deadline` |
| `StaticCall` | `0x1A` | `TypeId`, `Index`, `Arguments`, `Leases`, `Deadline` |
| `IndirectCall` | `0x1B` | not implemented in any library; takes `Leases` and `Deadline` after its arguments when it is |

Only .NET has procedures, so only a .NET node serves a `ProcedureCall` and leases its arguments and
result. Go can send one as a caller, and every library reads and refuses its bytes as the fixture
pins them.

* `ResourceId` (unsigned, fewest bytes), `TypeId` (`UInt64`), `Name` (`String`) and `Index`
  (unsigned, fewest bytes) are as today.
* `Arguments` is a positional `List` (item *i* is argument *i*) or a `TypedMap<UInt8, Dynamic>`
  keyed by argument index, optional arguments left out (decision 5). Any other value (a bare value,
  a dynamic `Map`) is answered with the Management error `ParseError`: "The arguments must be a
  list or an indexed map." A map that names an index twice is answered `ParseError` too
  ("Argument 1 is given twice.").
* `Leases` is a `TypedList<UInt32>` of lease ids, one per head in `Arguments`, in the order the
  heads appear in the bytes, or `Null` when `Arguments` has no head (never an empty list). It is
  always present.

* `Deadline` is the milliseconds the call has left when the request is composed, an integer from 0 to
  2,147,483,647 in the fewest bytes. It is left out when the call has no deadline, and `Null` is
  read as none. Any other value is answered `ParseError`: "The deadline must be an integer from 0
  to 2147483647." What both sides do with it is in `call-deadline.md`.

Every item after `Leases` is optional, `Null` is read as absent, and a relay sends on only the
items it knows. The tail stays positional (`review-follow-ups.md`, item 1): an item that is absent
before one that is sent is written `Null`, and a relay does not pass on an item it cannot read,
since a deadline is recomputed at every hop and a later item may have to be too.

### Where a head is valid

A head is the TDU of `tensor-large.md` ("Head"): a complete typed tensor value (`0x80` class, tensor
TRU `0x49`, every size fixed) with at least one element and no content. After this design it is
valid in eight positions:

| # | Position | Its elements come from |
|---|---|---|
| 1-4 | the four property positions of `tensor-large.md` | `GetPropertyRegion` on the property |
| 5 | an item of the `Arguments` list, or a value of the `Arguments` map, of a call request | the lease `Leases` names |
| 6 | a field of a `Record`, or an element of a `Tuple`, that is in position 5 | the lease `Leases` names |
| 7 | the `Value` of a `Leased` reply | the lease `Leases` names |
| 8 | a field of a `Record`, or an element of a `Tuple`, that is in position 7 | the lease `Leases` names |

A ragged head (`tensor-ragged.md`, "Heads"), a ragged TDU (TRU `0x4A`) whose content is its
offsets and nothing else, is valid in positions 1 to 3 and 5 to 8, and not in position 4: the
`Value` of `PropertyRegionModified` is a region of the values tensor, so it is a tensor or a tensor
head, and a ragged head there cannot be decoded. Its elements come from the same requests, which
read the values tensor.

Rules for positions 5-8:

* A head is always written in the complete typed form. A record or tuple composer never writes a
  head as `TypeOfTarget` or `TypeContinuation`, even where the declared field has every size fixed
  or the previous element has the same shape; a reader recognizes a head only in the complete
  form, and an empty `TypeOfTarget` or continuation tensor keeps today's content-length error.
* The number of heads in positions 5-6 of a request, or 7-8 of a reply, equals the number of ids in
  `Leases`. Fewer ids, more ids, an empty list, a repeated id of the sender's parity, the id 0, or
  `Null` beside a head is a parse error of the whole message. An id of the receiver's parity (a
  return to owner) may appear more than once: the same handle passed back twice.
* The text of each of these refusals ("Leases is null beside 1 head.", "Lease 2 is named twice.",
  "0 is not a lease id." and the others) is pinned word for word by `leaseRejects`, and every
  library gives it as the message of its `ParseError`.

Anywhere else a head is a value that cannot be decoded: the bare value of `Arguments`, a list item
or map value inside an argument, a field two records deep, the value of `Completed`, `Chunk` or
`Progress`, an argument of `EventOccurred`, a journal entry, a written value or region, and the
`Value` of a region reply (`GetPropertyRegion` or `GetLeaseRegion`, reserved for Q2, see "Room for
F, Q2 and I"). This settles the wording that `tensor-large.md` ("parse error") and
`protocol-compatibility.md` ("cannot be decoded") disagree on, in favour of the second. The outcome
is the same in every library, and a misplaced head never closes the connection: a request is
answered `ParseError`, a reply fails its request with `ParseError`, a notification is dropped.

A reply whose value fails to decode fails its request by one rule in every library: an error that
is already a remote exception keeps its type and code, a parser limit becomes `ParserLimitExceeded`,
and anything else becomes `ParseError`. Before K, .NET's `TensorParser` raised a parser-limit error
for a tensor without content, which failed a `Completed` with `ParserLimitExceeded` and closed the
connection for `EventOccurred`, and TypeScript failed a `Completed` with no code.

### Lease ids

A lease id is a non-zero `UInt32`, allocated by the owner, unique among its live leases on the
connection. Its low bit names the owner:

| Low bit | Allocated by |
|---|---|
| 0 (2, 4, 6, ...) | the side that opened the connection |
| 1 (1, 3, 5, ...) | the side that accepted it |

The split goes by the connection's role, not the call's: a node that calls its client allocates
odd ids if it accepted the connection. An owner counts up in steps of 2, wraps within its parity,
skips ids still live and never uses 0. Ids are per connection and live in their own space: a lease
id is never a resource id, and no warehouse is affected.

A `Leases` entry of the sender's parity is a lease the sender owns. An entry of the receiver's
parity is a **return to owner**: the receiver's own live lease, sent back. The receiver uses its
own tensor and reads nothing. An id of the receiver's parity that it does not hold fails the
message: a node answers the call with Management `TransferFailed`; a caller fails the call with it.
A return to owner in a call request keeps the lease alive until that call's ending reply (see
"Owner: serving a lease").

A caller resolves the return-to-owner ids of an ending reply before it ends the call's argument
leases. A `Leased` reply may therefore return an argument lease of the call it answers (a function
that returns its `TensorLease` parameter, or a field of a record it received); such an id yields the
caller's own tensor.

### Reply: `Leased` (0x3)

A success reply that **ends the request**, in the success group after `Stream` (0x2). It answers a
call request whose result has at least one head; a result without a head is `Completed` as today.

| # | Item | Type |
|---|---|---|
| 0 | `Value` | the return value, with heads in positions 7-8 |
| 1 | `Leases` | `TypedList<UInt32>`, one id per head in `Value`, in byte order |

`Leased` answers only `InvokeFunction`, `StaticCall`, `ProcedureCall` and `IndirectCall` of a
function that does not stream. A `Leased` reply to any other request, or one whose `Value` has no
head, fails its request with `ParseError`.

### Request: `GetLeaseRegion` (0x7)

In the invoke group, after `GetPropertyRegion` (0x6). Sent by a holder to the owner.

| # | Argument | Type | Notes |
|---|---|---|---|
| 0 | `LeaseId` | unsigned, fewest bytes | a lease the receiver of the request owns on this connection |
| 1 | `Offset` | `TypedList<UInt32>` | one item per dimension, as in `GetPropertyRegion` |
| 2 | `Size` | `TypedList<UInt32>` | one item per dimension, as in `GetPropertyRegion` (written with a type continuation) |

The reply is `Completed` with `[Age, Value]`, the reply of `GetPropertyRegion`: `Age` is 0, since a
lease has one revision, and `Value` is the region as a tensor with a fixed shape and its elements,
never a head. A holder that reads an age other than 0 fails its load with `TransferFailed`.

A region may be empty: a size of 0 in a dimension fits at any offset up to the end of that
dimension, as in `GetPropertyRegion` (`tensor-large.md`). A read of it answers `[Age, Value]` with a
tensor of no elements.

| Case | Error |
|---|---|
| The id is not a live lease of the receiver on this connection (never held, ended, of the other parity) | Management `LeaseNotFound`: ``Lease 5 is not held on this connection.`` |
| The region does not fit the lease's shape | Execution `RuntimeException`: ``Lease 1 is Tensor<Float32>[2,3] and has no region of size [1,4] at offset [1,0].`` |
| The region's bytes are above the owner's own bound (the smaller of its `MaximumAllocationSize`, half its `MaximumPacketSize` and, encrypted, half its `MaximumEncryptedRecordSize`) | Execution `ParserLimitExceeded`, answered before any copy |
| The region does not fit the holder's limits | Execution `ParserLimitExceeded`, as for `GetPropertyRegion` |
| The owner has `MaximumPendingLeaseReads` reads of this connection waiting | Management `RateLimitExceeded` |
| The owner's socket refused the reply | Execution `GeneralFailure` |

On a lease of a ragged value `Offset` and `Size` address its values tensor
(`tensor-ragged.md`, "Leases"), and the region error names both:
``Lease 1 is Ragged<Float32>[2,~,1024] with values Tensor<Float32>[4000,1024] and has no region of size [1,2048] at offset [0,0].``

A lease read is never attached, never seen by the managers (decision 3), takes no journal lock and
is not ordered against notifications. A lease may be read any number of times, in any order, until
it ends.

### Notification: `LeaseEnded` (0xC)

In the manage group, after `SystemFailure` (0xB). Sent by either side, never answered.

| # | Item | Type |
|---|---|---|
| 0 | `Leases` | `TypedList<UInt32>`, the ids that end |
| 1 | `Code` | `UInt16` exception code, or `Null` |

An id of the sender's parity is a lease the sender owns and has ended; an id of the receiver's
parity is a lease of the receiver that the sender held and releases. `Code` is `Null` for a release
or a give-up and the reason otherwise (`Timeout` for `LeaseIdleTimeout`); a reader keeps an unknown
code as its number. An id the receiver does not know is ignored.

Argument leases end with their call and need no `LeaseEnded`, except when the caller gives up
(below).

An owner that receives an id of its own parity ends that lease, whatever the lease is: a result
lease, a forwarding lease, or an argument lease, which a conforming node never ends ("Node"), and
also one the holder is still reading. Reads of it that are waiting at the owner, and reads that
arrive later, are answered `LeaseNotFound`. The call an argument lease belongs to goes on: the
notification neither fails nor ends it, and it ends at its reply like any other call. A holder
whose read is answered `LeaseNotFound` fails that read with `TransferFailed`, as for any read that
fails. Every library does this; .NET and TypeScript were read for it on 2026-12-10 and agree
(`review-follow-ups.md`, item 7).

### Exception codes

* `LeaseNotFound` = 48, after `RevisionConflict` (47), Management: a lease read named an id that is
  not live.
* `TransferFailed` = 49, Management: a leased value could not be read (a read failed, the lease
  ended, a wrong age, an unknown return-to-owner id). A node answers a call with it; a caller fails a
  call or a handle with it locally.
* `DeadlineExceeded` = 50, Management: the deadline of a call passed before its reply
  (`call-deadline.md`).

Every library also answers an inline argument tensor above its allocation limit with the
Management error `ParserLimitExceeded`. Before K, TypeScript, Python and Go answered `ParseError`,
and a .NET node closed the connection for the bare-value form, which has left the baseline.

### Bytes

An `InvokeFunction` from the side that opened the connection, callback id 5, on resource 7,
function 0, with one argument `Tensor<Float32>[2048,1024]` (8 MiB) leased as 2:

```
60 05000000                        request 0x0, has value, callback id 5
4a 18                              List, 24 bytes
   08 07                           ResourceId 7
   08 00                           Index 0
   4a 0d                           Arguments: List, 13 bytes
      88 0b 49 0a 02 00080000 00040000      head Tensor<Float32>[2048,1024]
   88 03 48 08 02                  Leases: TypedList<UInt32> [2]
```

The same call with an argument that fits ends in `00` (`Leases` is `Null`) after the inline
tensor. The node answers with a `Tensor<Float32>[4096,1024]` (16 MiB) leased as 1:

```
a3 05000000                        reply 0x3 Leased, has value, callback id 5
4a 12                              List, 18 bytes
   88 0b 49 0a 02 00100000 00040000         Value: head Tensor<Float32>[4096,1024]
   88 03 48 08 01                  Leases [1]
```

The first chunk of that result, read by the caller with callback id 9 (offset `[0,0]`, size
`[256,1024]`, 1 MiB):

```
67 09000000 4a 0f  08 01  88 04 48 08 00 00  c8 05 85 00 01 00 04
```

A read of a small lease 1 holding `Tensor<Float32>[2,3]` (a lease below the limits exists when
`InlineTensorLimit` is set), whose reply is the `float32-whole` reply of `regionReads` with age 0,
then its release by the holder and, instead, its end by the owner's idle timeout (`Timeout` = 37):

```
67 09000000 4a0c 0801 880448080000 c8020203
a0 09000000 4a27 0800 8823490a020200000003000000 <24 bytes of elements>
2c 4a06 8803480801 00                         LeaseEnded [1], Code Null
2c 4a07 8803480801 0825                       LeaseEnded [1], Code Timeout
```

The fixture pins every byte of these examples: `doc-example` in `leasedCalls` and in
`leasedReplies`, and the `doc-` entries of `leaseReads`.

## Semantics

### Sender: head or inline

A sender decides per tensor and per message, from the limits the peer advertised, for tensors in
positions 5-8 only. It is the rule of `tensor-large.md` ("Node: head or inline") applied to a
message:

1. A tensor larger than the peer's `MaximumAllocationSize` is leased.
2. If the tensors left inline would together pass half of the peer's `MaximumPacketSize`, the
   largest are leased first, stable by byte order, until they do not.
3. A tensor above `InlineTensorLimit` is leased. The setting moves from `EpServer` to
   `EpConnection`; a server's value is the default of its connections, so a client can set it too.
4. A handle sent on the session it was received on is always a head: a return to owner. A handle
   sent on any other connection is loaded by the library first (as `Load` does, under the sender's
   own limits; a load that fails fails the message locally with `TransferFailed`, nothing sent) and
   is then a tensor like any other, under rules 1-3. Only a relay composes such a handle as a
   forwarding lease instead (see "Relay"). A handle whose session has closed is dead, even if the
   same connection object has reconnected (.NET and TypeScript keep the object, and the new
   session's owner allocates its ids from the start again): composing it fails locally with
   `TransferFailed`, a read on it fails locally with `TransferFailed`, and releasing it, by the code
   or by a finalizer, sends nothing.
5. A tensor at any other position that does not fit is refused as today: the caller fails locally
   with Management `ParserLimitExceeded`, the node answers Execution `ParserLimitExceeded`.
6. Added by `tensor-ragged.md` ("Leases"): a message in which one ragged value's offsets alone are
   above the smaller of the peer's `MaximumAllocationSize` and half its `MaximumPacketSize`, or in
   which rule 2 has leased every tensor and every ragged value with elements and the offsets left
   inline still pass half the peer's `MaximumPacketSize`, is not sent, with the outcomes of rule 5.

A ragged value is leased by these rules with its content length (offsets and elements) as its
size. Its offsets stay inline when it is leased, so rule 2 counts them as inline bytes, and rule 2
ends at rule 6 when nothing is left to lease. A ragged value with no elements is never leased.

Every library checks the peer's allocation limit when it composes, which rule 1 needs (before K,
Python and Go checked only the packet limit). The `leaseChoices` vectors pin the outcome across
libraries.

The sender registers every lease in its table **before** the message is queued, since a read can
arrive as soon as the head has. The composer collects the ids as it writes the heads, which gives
byte order by construction.

### Caller

1. Composes the call, leasing as above. Argument leases belong to the call.
2. Serves reads of them until the call ends.
3. **The call ends** at its ending reply (`Completed`, `Leased`, `PermissionError`,
   `ExecutionError`, or the final `Completed` of a stream) or at the connection's close; its
   argument leases end then, with no packet, after the reply's return-to-owner ids are resolved
   (see "Lease ids"). When the caller **gives up** (a local timeout, a cancel, its deadline), it
   ends the argument leases and sends `LeaseEnded` for them, so a node that is still loading stops
   at once, answers `TransferFailed` and never runs the function. A node already running is not
   stopped by it; its later reads fail. A `Leased` reply whose callback id the caller no longer
   tracks (it gave up) is still parsed for its `Leases`, and the ids of the node's parity are
   released with one `LeaseEnded`.
4. On `Leased`, by default, checks every head against the declared return type
   (`DescribeHeadMismatch`, which takes a ragged declaration and a ragged head) and against what
   the library can hold (a .NET `Tensor<T>` has at most 2^31 - 1 elements, and so do the values
   tensor and each offset list of a .NET `RaggedTensor<T>`), adds up their bytes, and if the sum passes `MaximumResultLoad` reads nothing,
   releases every lease and fails the call locally with `ParserLimitExceeded`. Otherwise it loads
   them (below), releases each lease as its load completes, and resolves the call with the loaded
   value. A load that fails releases the rest and fails the call with `TransferFailed`.
5. With the handle API (`InvokeLeased`, or a declared return type of `TensorLease`), resolves at
   once with handles in place of the leased tensors, reads nothing and loads nothing. Releasing is
   the caller's job; `LeaseIdleTimeout` on the node is the safety net, and TypeScript also releases
   a handle the garbage collector finalizes. A holder does not release a handle it has sent in a
   request until that request ends; a library keeps such a handle reachable until then.

### Node

1. Reads the target and `Index`, resolves the resource and function and applies the `Execute`
   managers. .NET does this before it reads `Arguments` and `Leases`. TypeScript, Python and Go
   decode the whole request first; that is harmless because heads have no elements, and no read
   starts before the managers pass. One difference shows on the wire: a request whose target
   fails and whose `Arguments` or `Leases` cannot be read is answered `ParseError` by a library
   that decodes first and with the target's error (`ResourceNotFound`, `MethodNotFound`, the
   denial) by .NET. Either answer conforms: only a broken caller sends such a request, and it gets
   an error either way. The fixture does not pin which.
2. Reads `Arguments` with heads in positions 5-6, and `Leases`. A mismatch is `ParseError`.
3. Checks each head before any read, as it checks an inline tensor: against the declared parameter
   type (`DescribeHeadMismatch` in every library, which takes a ragged declaration and a ragged
   head; Execution `RuntimeException`; a `TensorLease` parameter declares its element type, see
   "Compatibility"), against a maximum
   the function declares for the parameter (a local attribute or registration option), and against
   what the library can hold (in .NET, at most 2^31 - 1 elements in a tensor, and in the values
   tensor and each offset list of a ragged value).
4. Adds up the bytes of the heads it will load: all but those whose parameter is declared
   `TensorLease` and returns to owner. A sum above `MaximumArgumentLoad` is answered with Management
   `ParserLimitExceeded` before any read. A sum that fits alone but not beside the loads of the other
   calls in progress on the connection waits, first come first served; a call that waits longer than
   `LeaseStallTimeout` is answered with Management `Timeout`. The process bound,
   `WarehouseConfiguration.MaximumArgumentLoad`, is applied the same way over the calls in progress
   on every connection ("Limits and memory bounds", "The process bounds").
5. Loads the heads (below). A failed load answers `TransferFailed`, a stalled one Management
   `Timeout`; the function is not called.
6. Binds and calls. A `TensorLease` parameter receives the handle and reads what it wants while the
   call runs; the handle ends with the call's reply. Returning that handle as the result is a
   return to owner, which the caller resolves before the lease ends (see "Lease ids"). Every other
   parameter, typed or untyped, receives the loaded tensor, in every library.
7. Applies the head rule to the result and replies `Completed`, or `Leased` after registering the
   result leases. A result lease that would take the connection's result leases past
   `MaximumLeasedBytes` or `MaximumLeases`, or the process past its bound, is not created;
   the reply is Execution `ParserLimitExceeded`, as for a too-large return value. A result that
   resolves after the caller's session has ended registers no lease and sends nothing: its ids
   would mean nothing in the next session.

The node never ends argument leases with `LeaseEnded`; they end when it replies. What a caller
does with one that a node sends anyway is under "Notification: `LeaseEnded`".

### Holder: loading a lease

A lease load is the load of `tensor-large.md` without what serves a changing property:

* the destination is allocated from the head when the load starts; the shape is cut by
  `TensorChunks.Plan` with the connection's `ChunkBytes`, and chunks are read in row-major order;
* chunks are planned lazily, one as each window slot frees, never as a list of the whole plan, so a
  peer that advertises tiny limits costs the load time (many reads), not memory;
* at most `LeaseReadWindow` lease reads are outstanding **per connection**, shared by every lease
  load and handle read of the connection, so ten leased arguments do not mean forty chunks in
  flight (property loads keep their per-tensor `TensorFetchWindow`);
* replies are delivered as they are parsed, not through the queue that orders notifications;
* there is no age beyond "0", no load number and no resynchronization; a failed chunk fails the
  load;
* a read with no reply for `LeaseStallTimeout` fails the load with Management `Timeout`: a node
  answers the call with it, and a caller fails the call with it; every outstanding read of that
  load then leaves the pending-request table and frees its window slot, and a late reply to it is
  ignored, as a reply to an unknown callback id is;
* `Progress(done, total)` is reported as for a property load.

`GetRegion(offset, size)` on a handle is one read, or the chunks of one box, answered from the copy
once the handle is loaded.

`ChunkBytes` gains one term, for property loads too: on an encrypted session it is also at most
half of either side's `MaximumEncryptedRecordSize`, since a packet above the record limit fails in
`Send` after composing. With the defaults the record limit is the packet limit plus 1 KiB and the
plans do not change.

### Owner: serving a lease

The owner keeps, per connection, a table of the leases it owns: id, tensor (or the handle it
forwards to), element type and shape, byte size, and either the call it belongs to (argument
leases) or its idle deadline (result leases, and forwarding leases composed into a reply). A
forwarding lease composed into a call request is an argument lease: it belongs to that call and has
no idle deadline.

An owned lease need not be a tensor in memory. Since 2026-12-15 esiur-dotnet also leases a
`TensorSource`, a rank-1 `UInt8` value read from a file or a seekable stream on each read
(`file-transfer.md`). It is never copied whatever `LeaseCopies` says, counts 0 bytes against
`MaximumLeasedBytes`, and a read it cannot answer is `TransferFailed` and ends the lease. The wire
cannot tell it from a tensor.

* A read whose region is above the owner's own bound is answered `ParserLimitExceeded` before any
  copy (see "Request: `GetLeaseRegion`"). Otherwise it is answered from the tensor with a region
  copy, outside any journal lock, made only when the guard admits the read; a waiting read holds no
  copy.
* **The sender guard.** A read reply is queued only while the socket's unsent bytes plus the reply's
  size stay at or below half of its bound (the high mark of "Slow subscribers" in `tensor-type.md`),
  or the socket has no unsent bytes. Otherwise the read waits, first come first served, until the
  socket drains. At most `MaximumPendingLeaseReads` reads of a connection wait; one more is answered
  `RateLimitExceeded`. A reply the socket refuses anyway is answered with Execution
  `GeneralFailure`, never dropped (`NetworkConnection.Send` drops a refused packet silently today).
  A socket with no bound of its own (Python, Go, the esiur-ts WebSocket) is given the .NET default,
  16 MiB, for the guard alone; sockets that report no unsent count (esiur-ts HTTP polling) are
  bounded by the holder's window and the owner's bound per read alone. The wait never blocks the
  packet reader: a waiting read is an entry in the owner's queue, and the socket's drain, reported by
  its write path, sends the waiting replies. Two peers that load from each other therefore keep
  reading while their replies wait.
* A result or forwarding lease's idle deadline is `LeaseIdleTimeout` after its creation, after
  each read reply, and after each received call that names it as a return to owner; a lease with a
  read in flight, or named by a call in progress (until that call's ending reply), is never idle. At
  the deadline the owner ends it and sends `LeaseEnded` with `Timeout`. A lease whose deadline passed
  before the call naming it was decoded (Python, Go and TypeScript decode a call in a later task)
  has ended, and the call is answered `TransferFailed`, as one sent after the deadline is. Argument
  leases have no idle deadline.
* **`LeaseCopies`** says how the owner keeps the snapshot rule ("Concepts"). It has three values:

  | `LeaseCopies` | Argument leases | Result leases |
  |---|---|---|
  | `None` | by reference | by reference |
  | `Results` (default) | by reference | copied when the lease is registered |
  | `All` | copied | copied |

  * A result lease is copied once, when it is registered and before any table changes, so a copy
    that fails leaves nothing registered. A ragged value is copied whole, offsets and elements.
  * An argument lease stays by reference. The tensor is the caller's own, the caller chose to send
    it, and the lease ends with the call. A caller that changes an argument while its call runs
    gives the node torn bytes of its own data.
  * A tensor that a library had to make to send the value (a .NET rectangular array, a strided
    NumPy array, a plain list returned where a tensor is declared) is not copied twice: the
    conversion is the copy, made when the value is converted, and it is what is leased.
  * A forwarding lease holds no elements and is not affected.
  * `None` is a statement by the operator: no function of this node returns a tensor that anything
    else can change. It is the setting for a serving node that returns fresh outputs. Where the
    statement is false, reads are torn and nothing detects it.
  * The copy counts against `MaximumLeasedBytes` and the process bound exactly as the reference
    did. What grows is the peak: the function's tensor and the copy both exist until the
    function's tensor is collected.
  * The cost is one copy at memory speed of bytes that then cross a link, and only for a tensor
    above the inline limits. Measured in esiur-ts (Node 22, x64, one run of seven, median): 2.3 ms
    for 16 MiB of `Float32` and 34 ms for 256 MiB, about 7 GiB/s. `None` is judged against that.
* A forwarding lease (at a relay only) holds the handle it forwards to and counts 0 bytes against
  `MaximumLeasedBytes`, but counts against `MaximumLeases` of the downstream connection whose call
  or reply caused it, whichever connection it is on. A read of it is a read of that handle; its end
  releases that handle.

### Relay

A relay holds no leased tensor; it forwards.

* **Arguments.** A call arrives from downstream with leases. The relay does not load them: its
  binding keeps them as handles. Forwarding the call upstream composes each handle as a forwarding
  lease on the upstream connection, an argument lease of the upstream call; a handle whose owner is
  the origin's connection (a return to owner through the relay) composes as the origin's own id. An
  inline tensor from downstream that the upstream peer's limits refuse becomes a lease the relay owns
  (it parsed the elements, so it has them). A forwarding lease that would take the downstream
  connection past `MaximumLeases` is not created: the upstream call fails locally with Management
  `ParserLimitExceeded`, nothing is sent upstream, and the relay answers the downstream call with
  that error.
* **Results.** A `Leased` reply from upstream gives the relay handles; replying downstream composes
  them as forwarding leases on the downstream connection; when that would pass the downstream
  connection's `MaximumLeases`, the relay releases the upstream leases and answers Execution
  `ParserLimitExceeded`, as a node does (step 7). A downstream `LeaseEnded` or idle timeout
  releases the upstream lease; an upstream `LeaseEnded` or close ends the forwarding lease and is
  passed down with its code. A close has no code of its own: it goes down as `LeaseEnded` with
  `TransferFailed`.
* **Sizes.** A read of a forwarding lease asks for a region planned with the relay's own limits. When
  it does not fit the next hop's `ChunkBytes`, the relay reads it in several pieces
  (`TensorChunks.Plan` of the box) into one buffer of the requested size, which its own bound per
  read limits, and answers once. The buffer is allocated when the first upstream read is issued,
  not when the read arrives.
* **Reads waiting.** A read of a forwarding lease counts against `MaximumPendingLeaseReads` of the
  connection it arrived on from its arrival until its reply, including the time it waits for the
  upstream window and for upstream replies; one more is answered `RateLimitExceeded`. One downstream
  connection therefore holds at most that many reads at the relay, whatever the others do. A
  holder's `LeaseStallTimeout` runs from sending a read to its reply, so through a relay it includes
  the time the read waits there; a relay that serves many holders over one slow upstream connection
  raises its upstream `LeaseReadWindow`, or its holders raise their `LeaseStallTimeout`.
* **Errors.** A relay passes an upstream error down as it is, and an upstream `Leased` as forwarding
  leases. Before K the .NET relay forwarded only success, so a failed upstream call left the
  downstream caller pending.

Each hop adds one round trip per chunk to a relayed read. A relay that wants to avoid that loads the
tensor and leases its own copy; that is a choice of the relay, not of the wire.

.NET and TypeScript relay. Python and Go have no relay, so they never create a forwarding lease.

### Events and stream items

Events stay refused. A notification has no reply that could end a lease and no call whose life
bounds it; it goes to every subscriber, so an owner would hold the value once per connection; and a
`[Historical]` event is replayed from a journal that does not retain values above
`maximumBytesPerResource`. A resource that publishes a large tensor uses a property, which travels
as a head.

What changes is the sender. Every library checks an event argument against the peer's packet and
allocation limits and, when they refuse it, skips that connection, logs it and counts it
(`EpConnectionMetrics.RefusedEvents`); the other subscribers still receive it and nothing is thrown
into the code that raised the event. Each library also tells the application (`OnEventRefused`
in .NET and Go, `onEventRefused` in TypeScript, `on_event_refused` in Python). In .NET this holds
at both call sites, the live event and the journal replay. Before K, .NET and TypeScript threw into
the emitter and skipped later subscribers, and Python and Go sent the value and made the receiver
close the connection. A head in `EventOccurred` stays a value that cannot be decoded.

A stream item cannot carry a head. A `Chunk` is `[Value]` (`stream-items.md`), and its `Value` is
decoded as any other value. An item that does not fit ends the stream with `ParserLimitExceeded`,
and the stream stops (before K the TypeScript node kept pulling after such an error). The list
around the item leaves room for `Leases` after it; leased items are sketched in `stream-items.md`
and not part of 4.0.

Python and Go have no streaming functions and no journal replay, so of this section only the
refusal of a live event applies to them.

## Room for F, Q2 and I

* **F (codecs).** `GetLeaseRegion` and `GetPropertyRegion` end in the same `Offset` and `Size` and are
  answered with the same `[Age, Value]`. This is one region shape: F places its codec items (the
  codecs the reader accepts, the codec used) once, in the same place in both, and a change to one is
  made to the other. That place is not the item after `Size`: it is reserved as `Component`
  (`protocol-compatibility.md`, "Reserved identifiers"), and F's codec items follow it. An owner
  compresses a lease read as a node compresses a property read.
* **Q2 (bulk streams).** A head as the `Value` of a region reply is undecodable in K (see "Where a
  head is valid"). Q2 can give it a meaning under its feature without changing the shape: "the
  elements of exactly this region follow on the bulk stream bound to this reply's callback id". A
  lease read has no ordering duty toward notifications and a constant age, so it is the easiest case
  to move.
* **I step 3 (deadline).** `Deadline` is the last item of a call request, after `Leases`
  (`call-deadline.md`). Time a node spends waiting for admission and loading argument leases counts
  against the deadline; at the deadline the node stops reading and answers `DeadlineExceeded`, and
  the caller's argument leases end with that reply. A caller whose deadline passes gives up as in
  "Caller", step 3. Result leases outlive the call by design and are bounded by the idle timeout,
  not by the deadline.

## Limits and memory bounds

What bounds a large transfer, in each direction. No value here is sent; each is local to the side
that keeps it.

| | Argument (caller owns, node holds) | Result (node owns, caller holds) |
|---|---|---|
| Owner memory | the caller's own tensor, until the call ends | the returned tensor, until released, idle or closed; all result leases of a connection within `MaximumLeasedBytes` and `MaximumLeases`, and of the process within `WarehouseConfiguration.MaximumLeasedBytes` |
| Reads waiting at the owner | at most `MaximumPendingLeaseReads` per connection | the same |
| Bytes queued on the owner's socket | at most `LeaseReadWindow` x `ChunkBytes` per connection by a conforming holder's window (4 MiB by default), and whatever the holder does, never past half the socket's bound by the owner's guard (one reply alone on an empty socket at most) | the same |
| Holder memory | the loaded arguments of all calls in progress on the connection, within `MaximumArgumentLoad`, and on all connections of the process, within `WarehouseConfiguration.MaximumArgumentLoad`; a `TensorLease` parameter allocates what it reads | the loaded result of one call, within `MaximumResultLoad`; a handle allocates what it reads |
| Largest packet | one chunk: at most `ChunkBytes` (1 MiB by default), never above either side's allocation limit, half its packet limit or half its encrypted record limit; the owner refuses a read above its own bound before copying | the same |
| Stall | `LeaseStallTimeout` at the node | `LeaseStallTimeout` at the caller; `LeaseIdleTimeout` at the node |

Why this is enough where the slow-subscriber marks are not:

* Replies are not counted by the marks, and a .NET socket drops a packet that passes its 16 MiB bound
  silently, leaving the request pending forever. Here the holder decides how much it asks for, the
  owner's guard keeps lease read replies under half the socket bound whatever the holder does, and a
  reply that is still refused becomes an error reply. Half of the socket bound is what the marks
  already leave to requests and replies.
* The window is per connection, not per tensor or per call.
* Every packet stays small, which keeps the quadratic receive-buffer copy of Python and Go and the
  8 MiB inbound framing cap of esiur-ts out of the picture.
* The same window bounds the delay a transfer adds to every other packet on the connection:
  `LeaseReadWindow` x `ChunkBytes` divided by the link's rate. On a link slow enough for that to
  approach `KeepAliveTime` (30 s; `connection-state.md`), the window should be smaller.

A holder may read a region more than once. A hostile node can therefore make a caller serve an
argument again and again while the call runs; the caller's cost is bounded by its guard (the link's
rate) and by the call's life, which the caller ends by giving up (open question 8).

**`MaximumTensorSize` does not apply to arguments or results.** It answers "load this property
without being asked", and a property that is not loaded stays usable. An argument cannot stay
unloaded unless the function asked for a handle: the node accepts it and allocates it, or refuses
the call. So the node's bound is an acceptance bound, checked from the heads before any read, per
connection because the calls are the peer's doing. A result was asked for by the caller's call, but
not at any size, so the caller's bound is per call. A parameter whose declaration fixes every size,
or declares a maximum, bounds its head by that declaration first.

A ragged value (`tensor-ragged.md`, "Leases") is bounded by the element bytes of its values tensor
in `MaximumArgumentLoad` and `MaximumResultLoad`, which are known from the head, whose offsets the
holder already has. A ragged result lease counts its content length, offsets and elements, against
`MaximumLeasedBytes` and the process bound, since the owner holds both until the lease ends.

**The process bounds.** A bound per connection bounds nothing across connections. A peer that
sends a head of a few bytes and serves one chunk just inside every `LeaseStallTimeout` holds
`MaximumArgumentLoad` of its connection for hours, and many connections hold that many times it.
Every library therefore has two bounds on `WarehouseConfiguration`, which is what the connections
of a process share. Both are 1 GiB by default, four connections' worth, and 0 is no bound
(`review-follow-ups.md`, item 3).

* `WarehouseConfiguration.MaximumArgumentLoad`: the leased arguments being loaded or held by the
  calls in progress, on all connections. Python and Go have no `WarehouseConfiguration` and keep
  it, and the process bound on result leases, on their `Warehouse` (`maximum_argument_load`,
  `SetMaximumArgumentLoad`); in Go 0 or a negative value is no bound. A .NET connection with no
  warehouse of its own uses the bound of `Warehouse.Default`; in the other three it has none. It is applied exactly as the connection's bound ("Node",
  step 4). A call that alone is above it is answered Management `ParserLimitExceeded` before any
  read. A call that fits alone but not beside the others waits, first come first served, and is
  answered Management `Timeout` after `LeaseStallTimeout`.
  * A call is admitted by its connection first and by the process second. While it waits for the
    process it counts against its connection.
  * The process has one queue for all its connections, in the order their connections admitted
    the calls. The call at its head is admitted when it fits, and no call passes it.
  * `LeaseStallTimeout` runs once over both waits, from the start of the first. The connection's
    own value is used.
  * A call leaves both counts when it ends, when its wait times out and when its deadline
    passes while it waits; all calls of a connection leave both when the connection closes.
  * A call above both bounds alone is answered with the connection's message.
* `WarehouseConfiguration.MaximumLeasedBytes`: the result leases of all connections. It was unset
  by default until 2026-12-10; a bound that is unset bounds nothing for whoever does not read
  this document.

There is no floor on the rate of a load. A peer at any honest rate holds the same memory by
calling again, and a floor high enough to matter refuses slow links.

| Setting | Side | Default | Meaning |
|---|---|---|---|
| `MaximumArgumentLoad` | node | 256 MiB | leased arguments loaded for the calls in progress, per connection |
| `WarehouseConfiguration.MaximumArgumentLoad` | node | 1 GiB | leased arguments being loaded or held by the calls in progress of the process, all connections |
| `MaximumResultLoad` | caller | 256 MiB | leased tensors of one result loaded by default |
| `MaximumLeasedBytes` | owner | 256 MiB | result leases held for one connection |
| `MaximumLeases` | owner | 1024 | result and forwarding leases held for one connection; a relay's forwarding lease counts against the downstream connection that caused it |
| `WarehouseConfiguration.MaximumLeasedBytes` | owner | 1 GiB | result leases held by the process, all connections |
| `LeaseIdleTimeout` | owner | 60 s | a result or forwarding lease with no read and no call naming it for this long ends |
| `MaximumPendingLeaseReads` | owner | 64 | reads of one connection waiting behind the guard; at a relay, reads of a forwarding lease from arrival until reply |
| `LeaseCopies` | owner | `Results` | which leases are copied when they are registered: `None`, `Results` (result leases) or `All` (argument leases too) |
| `LeaseReadWindow` | holder | 4 | lease reads outstanding per connection |
| `LeaseStallTimeout` | holder | 30 s | a lease read, or a call waiting for admission, with no progress for this long fails |
| `TensorChunkSize` | holder | 1 MiB | existing; target of `ChunkBytes` |
| `InlineTensorLimit` | sender | 0 (unset) | moved to `EpConnection`; leases every tensor above it |

A setting of 0 means no bound for a size or a count, and never for a timeout. `LeaseReadWindow` is
at least 1: a smaller value counts as 1. Go's `ep.Config` keeps its own convention for what it is
given, where 0 is the default and a negative value no bound; the settings a Go connection applies
(`Connection.LeaseSettings`) follow the rule above.

## Failure, timeout and connection loss

| Event | What it leaves |
|---|---|
| The connection closes | Both lease tables of the connection end. Calls waiting for admission or loading argument leases fail and do not run; their reply is not sent. Lease reads in flight fail as pending requests do ("Connection closed"); a caller loading a result fails the call; handles report `TransferFailed`. A reattach restores no lease, and a reconnect is a new session even on the same connection object: every handle of the closed session is dead (composing it or reading it fails locally with `TransferFailed`, releasing it sends nothing, see "Sender: head or inline", rule 4), so no id of the old session reaches the new one, and the caller calls again. A function that had already run has done its work once, and the caller cannot tell, as for any call whose reply is lost today. |
| The holder never reads or releases a result | `LeaseIdleTimeout` ends it with `LeaseEnded` `Timeout`. |
| The node never replies | The argument leases live as long as the call: until the connection closes, the caller gives up, or the call's deadline passes. The caller pins its own tensor, which it holds anyway. |
| The caller gives up | Its argument leases end and `LeaseEnded` is sent. A node still loading answers `TransferFailed` (the caller drops it) and does not run the function; a node already running is not stopped, and its later reads fail. A `Leased` reply that arrives after it is parsed for its `Leases`, which are released with `LeaseEnded`. |
| The owner stops answering reads | The holder's `LeaseStallTimeout` fails the load with Management `Timeout`: at a node the call is answered with it and does not run, at a caller the call fails with it and the other result leases are released. The load's outstanding reads leave the pending table and free their window slots; late replies are ignored. |
| The upstream connection of a relay closes | The forwarding leases it fed end; `LeaseEnded` with `TransferFailed` goes downstream. |
| A result resolves after the caller's session ended | No lease is registered and nothing is sent. |
| A read fails (ended lease, region error, wrong age) | The holder's load fails with `TransferFailed`; at a node the call is answered `TransferFailed`; at a caller the call fails and the other result leases are released. |
| `MaximumArgumentLoad`, of the connection or of the process, would be passed by one call | `ParserLimitExceeded` before any read. |
| `MaximumArgumentLoad`, of the connection or of the process, would be passed with the other calls | The call waits for admission, up to `LeaseStallTimeout`, then `Timeout`. |
| A holder sends `LeaseEnded` for an argument lease, or for a lease it is still reading | The owner ends the lease. Reads of it that wait or arrive later are answered `LeaseNotFound`; the call goes on. |
| `MaximumResultLoad` would be passed | Local `ParserLimitExceeded`; the result leases are released. |
| `MaximumLeasedBytes`, `MaximumLeases` or the process bound would be passed | Execution `ParserLimitExceeded`; the function has run. |
| A relay's forwarding argument lease would pass the downstream connection's `MaximumLeases` | The upstream call fails locally with Management `ParserLimitExceeded`, nothing sent; the relay answers the downstream call with it. |
| A read is above the owner's own bound | Execution `ParserLimitExceeded`, before any copy. |
| `MaximumPendingLeaseReads` would be passed | That read is answered `RateLimitExceeded`; the holder's load fails. |
| A function's result tensor is changed after it was leased | Nothing: the lease serves the copy made when it was registered, and the holder reads the old bytes. With `LeaseCopies` `None` the reads are torn and nothing detects it; the operator said it would not happen. |
| A caller changes an argument while its call runs | Torn reads of the caller's own data at the node (an argument lease is by reference unless `LeaseCopies` is `All`). |

A head where none is valid is answered `ParseError` and never closes the connection (see "Where a
head is valid").

No library has a default request timeout, and K adds none: `LeaseStallTimeout` and
`LeaseIdleTimeout` are the only new timers here, and `call-deadline.md` adds the deadline a caller asks
for. Each library already lets a
caller give up locally (`AsyncReply.Timeout` in .NET and TypeScript, cancelling the request's future
in Python, a cancelled context in Go); that is the point "Caller", step 3 hooks.

## Network cache

A call with a leased argument is not cached (its key would need the elements), and a `Leased`
result is not cached, as calls that return streams or resource references are not
(`network-cache-interceptor.md`). A call whose tensors are all inline is cached as today.

## Compatibility

* Baseline of protocol version 2. Nothing is negotiated and no feature number is used: every peer
  reads heads in positions 5-8, `Leases` and `Leased`, answers `GetLeaseRegion` and handles
  `LeaseEnded`.
* Previews of 4.0 before K do not interoperate with K, which `ml-roadmap.md` accepts: every call
  request has a fourth item, an older node answers a leased argument with `ParseError`, an older
  caller fails a `Leased` reply with `NotSupported` (and the result lease ends by its idle timeout),
  `GetLeaseRegion` is answered `NotSupported`, and `LeaseEnded` is ignored.
* A deployment that raised its limits to move large tensors inline keeps working: tensors that fit
  are inline as before.
* No type definition changes, so no signature changes. `TensorLease` as a parameter or return type,
  and a declared maximum for a parameter, are local declarations; the type definition still says
  `Tensor` with the element type the declaration gives. Where a library builds the type definition
  by reflection, the handle type carries the element type: `TensorLease<T>` in .NET (a
  `TensorLease<float>` parameter is `Tensor<Float32>`, as a `Tensor<float>` one is) and
  `*ep.TensorLease[E]` in Go, read as the element type of `*data.Tensor[E]` is. A ragged argument
  (`tensor-ragged.md`) has its own handle types there, `RaggedLease<T>` in .NET and
  `*ep.RaggedLease[E]` in Go, which declare `Ragged<element>` as the tensor handles declare
  `Tensor<element>`. TypeScript and
  Python take the TRU of a parameter from its explicit declaration, which a `TensorLease` parameter
  keeps, and use the one `TensorLease` for a ragged lease. That TRU is what node step 3 checks a
  head against.

Documents changed with K, in `esiur-dotnet/docs/` and `esiur-ts/docs/` alike:

* `tensor-large.md`: "Head" lists the eight positions of this document (or refers to it) and says
  "a value that cannot be decoded" instead of "parse error"; the non-goal on arguments and return
  values refers here; open question 4 is answered here; "Request: `GetPropertyRegion`" says that
  `GetLeaseRegion` shares its tail and reply, and that a head as the `Value` of its reply is reserved
  for Q2; "Chunks" gains the encrypted-record term; "Node: head or inline", item 4:
  `InlineTensorLimit` is on `EpConnection`, a server's value being the default of its connections;
  "Conformance": the `as-an-argument` entry of `headRejects` moves to `leaseRejects` (see
  "Conformance" here).
* `tensor-type.md`: the last paragraph of "Limits" (arguments and return values are leased; events
  stay refused, on the sender); "Inside other values": in positions 5-8 a head is always in the
  complete typed form, never `TypeOfTarget`, even where the declaration fixes every size; "Slow
  subscribers" notes that lease read replies are paced by the owner's guard; the entry count under
  "Conformance".
* `protocol-compatibility.md`: "Baseline" gains the call request items, `Leases`, `Leased`,
  `GetLeaseRegion`, `LeaseEnded` and exception codes 48 and 49; the row on a misplaced head names
  the eight positions and the region-reply value; the argument forms (list or indexed map); "Where
  each library stands" gains a row for leases and one for refusing oversized events on the sender;
  "What a peer does" gains Management `ParserLimitExceeded` for an inline argument above the
  allocation limit, where it said `ParseError`.
* `network-cache-interceptor.md`, "Function calls": calls with a leased argument and `Leased` results
  join the calls that are not cached.
* `ml-roadmap.md`, E: tensors in head positions of one call are no longer bounded together by
  `MaximumPacketSize`; K: status.
* `esiur-ts/docs/dotnet-parity-matrix.md`: rows for leased arguments and results, `GetLeaseRegion`,
  `LeaseEnded` and the refusal of oversized events on the sender.

## Implementation notes

Common to all four:

* **A call-value reader.** For each item of the `Arguments` list or value of the map, and for the
  `Value` of `Leased`, it tries the head reader before the general parser, and for a `Record` or
  `Tuple` does the same for each field or element, one level only. It counts heads in byte order and
  then reads `Leases`. The general parser still never reads a head. Heads come out as handles.
* **Two lease tables per connection**: leases owned (with the guard's queue of waiting reads) and
  leases held (handles, loads, the shared read window). Both are cleared on close, and every handle
  of the closing session is marked dead, so a reconnect of the same object starts with none.
* **A `Leased` reply to an unknown callback id** (a call given up) is not dropped before decoding,
  as replies to unknown ids were before K: its `Leases` item is read and the ids of the sender's parity
  are released with `LeaseEnded`, in the unknown-id path of each library's reply dispatch.
* **`GetLeaseRegion` and `LeaseEnded` are handled at the connection level**, before any hosted
  session or warehouse lookup, like `KeepAlive`, so a pure client serves argument leases.
* **A lease load** is a property load without ages, load numbers or the ordered queue: a buffer of
  the head's shape, chunks cut by the rules of `TensorChunks.Plan` one at a time as the window
  frees a slot, and `AssignRegion`. Reused as they are: `ChunkBytes`, `CopyRegion`, `AssignRegion`,
  the region fit check and its message shape, `DescribeHeadMismatch`, the head-or-inline code of
  attach.
* **The sender guard** reads the socket's unsent byte count and keeps waiting reads in a queue that
  the socket's write path drains; nothing waits on the packet reader.
* **Giving up.** The local give-up of each library (the reply's timeout or error in .NET and
  TypeScript, `forget_if_cancelled` in Python, `forget` on a cancelled context in Go) ends the call's
  argument leases and sends `LeaseEnded`.
* **A misplaced head** is a parse error of its message in every library, never a parser-limit error
  and never a reason to close. A reply that fails to decode keeps a remote exception as it is, maps
  a parser limit to `ParserLimitExceeded` and anything else to `ParseError`.
* **Callback ids and lease ids** are compared as `UInt32`.

### .NET

* Codes: `EpPacketRequest.GetLeaseRegion = 0x7`, `EpPacketReply.Leased = 0x3`,
  `EpPacketNotification.LeaseEnded = 0xC`, `ExceptionCode.LeaseNotFound = 48`, `TransferFailed = 49`.
* `Data/Leases.cs` reads and writes call values, `Leased` values, `GetLeaseRegion` and
  `LeaseEnded`, and holds the head-or-inline rule and the refusal texts (`LeaseErrors`);
  `LeaseRef.cs` is a head in a value, and `LeasedRecord` and `LeasedTuple` (`LeasedComposite.cs`)
  hold handles where a record's or tuple's own type cannot.
* The invoke, static and procedure handlers parse the target and apply the managers before they
  read `Arguments` and `Leases`. A bare value or dynamic `Map` is answered `ParseError`; it no longer
  reaches `BindArguments`' "assume first argument" path or the `TensorParser` throw that closed the
  connection.
* `Protocol/EpConnectionCalls.cs` is the caller and the node of a call: `InvokeLeased`,
  `InvokeWith` with `EpCallOptions`, `StaticCallLeased`, the reply case for `Leased`, the head rule
  for results, and the refusal of oversized events (`OnEventRefused`,
  `EpConnectionMetrics.RefusedEvents`) at both `SendNotification` call sites.
* `Protocol/EpConnectionLeases.cs` holds the settings, the two tables, allocation by parity from the
  connection's role, the idle and stall timers, the admission of argument loads, the lease loads
  and the sender guard. `Disconnected()` clears the tables beside `TerminateInvocations`.
* `LeaseCopies` is the enum `Esiur.Protocol.LeaseCopies` (`None`, `Results`, `All`), on
  `EpConnection` (default `Results`) and, nullable, on `EpConnectionContext`. It was a `bool`
  before 2026-12-10, and the `bool` is no longer accepted: C# has no natural way to take both.
  `RegisterOwnedLeases` copies a `Tensor` or a `RaggedTensor` (whole, offsets and values) when it
  registers it: a result lease (`LeaseOwnership.Idle`) under `Results` and `All`, an argument
  lease under `All` only. A rectangular array, which is converted to a tensor for sending, is not
  copied a second time.
* The guard reads `IBoundedSendSocket.PendingSendBytes`; lease read replies go through a send that
  reports a refusal instead of `NetworkConnection.Send`'s catch-all.
* `TensorLease` and `TensorLease<T>` (`Protocol/TensorLease.cs`) are the handles: `LeaseId`, `Head`,
  `GetRegion`, `Load`, `Release`, and `Dispose`. `BindArguments` passes a handle to a
  `TensorLease<T>` parameter and the loaded tensor otherwise; the type definition maps
  `TensorLease<T>` as it maps `Tensor<T>`; `[MaximumBytes]` on a parameter declares its maximum.
  `InlineTensorLimit` is on `EpConnection`, `MaximumLeasedBytes` on `WarehouseConfiguration`.
* The relay branch of the invoke handlers forwards errors and `Leased` and keeps handles unloaded.
* `TensorParser` raises a parse error, not `ParserLimitException`, for a value in the head form.

### TypeScript

* `data/Leases.ts` reads and writes the call values, `Leased`, `GetLeaseRegion` and `LeaseEnded`
  and holds the head-or-inline rule; its head reader is the one `parseStateAsync` uses.
  `data/LeaseRef.ts` is a head in a value, `protocol/EpCallLeases.ts` the head positions of a call's
  arguments and result, and `protocol/EpConnectionLeases.ts` the tables, the loads, the guard and
  `TensorLease`.
* `processRequest` handles `GetLeaseRegion` before it looks at `this.warehouse`; the notification
  dispatch handles `LeaseEnded` at connection level.
* A call with a JS `Map` composes `TypedMap<UInt8, Dynamic>`, not the dynamic `Map` `0x46`.
  `invokeLeased`, `staticCallLeased` and `EpCallOptions.leased` are the handle API; an exported
  function declares a handle parameter and its maximum with `arguments: [{ lease: true,
  maximumBytes }]`.
* The guard reads `bufferedAmount` and, for a WebSocket that reports no drain, looks again every
  50 ms, as the slow-subscriber rule does. HTTP polling sockets report no count and are bounded by the
  window.
* The pending map is keyed by the wire id (`>>> 0`).
* Handles use `FinalizationRegistry` to release a lease whose handle was collected; the idle timeout
  remains the guarantee. A pending request keeps the handles it was composed with reachable until
  it ends, and a finalizer of a dead handle sends nothing. A browser allocates a loaded tensor as one
  typed array, as a property load does, and fails the load with the size in the message.
* `pumpStream` stops after a `Chunk` that failed to compose; `onEvent` catches the compose error per
  connection and reports it to `onEventRefused`.
* The inbound framing cap of 8 MiB is not changed by K; chunks are at most half the packet limit.
* `leaseCopies` is `"none"`, `"results"` or `"all"` (the constants `LeaseCopies.None`,
  `LeaseCopies.Results`, `LeaseCopies.All`, exported from the package root), on `EpConnection` and
  in `EpConnectionOptions`; the default is `"results"`. The option still takes the boolean of the
  first previews, `true` as `"all"` and `false` as `"none"`; the property holds one of the three
  values, and any other value is refused with ``leaseCopies is "none", "results" or "all", not
  x.``. The copy is made in `registerOwnedLeases`. The one conversion the library makes itself is
  a plain array returned where a tensor is declared; `sendCallResult` names that tensor to
  `registerOwnedLeases` (`converted`), which does not copy it again. A typed array returned there
  is wrapped, not converted, and is copied. A node that gets its own result lease back
  (`resolveReturned`) is given the copy.
* The process bounds are `maximumArgumentLoad` and `maximumLeasedBytes` of
  `WarehouseConfiguration` (`warehouse.configuration`), 1 GiB each. The counts are kept per
  configuration object, which the connections of a warehouse share; a connection with no
  warehouse has no process bound. `admitArguments` admits a call against the connection and then
  against the process, with these messages:
  ``The leased arguments of the call are 16384 bytes, above maximumArgumentLoad (8192).``,
  ``The leased arguments of the call are 16384 bytes, above maximumArgumentLoad of this process (8192).``
  and ``The call waited 100 ms for 12288 bytes of argument load.``
  `connection.leases.processArgumentLoad` reads the process count.

### Python

What Python lacks for the other forms (a table of received calls, `PullStream`,
`TerminateExecution`, streaming) is not needed.

* `data/leases.py` reads and writes the call values, `Leased`, `GetLeaseRegion` and `LeaseEnded` and
  holds the head-or-inline rule; `data/lease_ref.py` is a head in a value, `net/call_leases.py` the
  head positions of a call, and `net/leases.py` the tables, the loads, the guard and `TensorLease`.
* `connection.py`: `LEASED = 0x3` in `_dispatch_reply` as an ending reply; `GET_LEASE_REGION` and
  `LEASE_ENDED` handled next to `KEEP_ALIVE`, before `HostedSession`; idle and stall timers with
  `loop.call_later`; `network_close` clears the tables. `invoke_leased`, `static_call_leased`,
  `EpResource.call_leased` and `call_with` are the handle API and the indexed form.
* The guard counts unsent bytes (`unsent_bytes()`, from `transport.get_write_buffer_size()`); one
  task per connection awaits `drain()` and sends the waiting replies, so the reader never awaits
  it.
* `TensorLease` (`lease_id`, `head`, `get_region`, `load`, `release`, and a context manager, plain
  or async); the read window is an `asyncio.Semaphore` per connection.
* `hosting.py` loads leased arguments inside the call's task before the function runs, counting
  `maximum_argument_load`; a parameter annotated `TensorLease` gets the handle;
  `@function(maximum_bytes={...})` declares maxima by parameter name; the result goes through the
  head rule. The node reads the `TypedMap` argument form.
* Events: the allocation check, and a refused event skipped for that connection
  (`on_event_refused`, `refused_events`).

### Go

* `data/leases.go`: `Parser.ParseCallValue` and `ParseLeasedReply`, the composers of call values
  and `Leased` with the peer allocation check, the head-or-inline rule and the refusal texts.
* `ep/calls.go` is the caller and the node of a call: `InvokeLeased`, `StaticCallLeased`,
  `InvokeWith` with `CallOptions`, `Leased` in `dispatchReply` as a final reply, and the refusal of
  oversized events (`OnEventRefused`, `Metrics().RefusedEvents`).
* `ep/leases.go`: the tables, the loads, the read window per connection, the guard, the timers
  (`time.AfterFunc`) and `*ep.TensorLease[E]` (`LeaseID`, `Head`, `Region`, `Load`, `Release`).
  `processRequest` answers `GetLeaseRegion` and handles `LeaseEnded` before `hosted.handles`;
  `NetworkClose` clears the tables.
* `streamSocket` counts its unsent bytes in `Send` and `writeLoop`; when the count falls, the write
  loop wakes the guard's queue, which sends the waiting replies from there, never from `readLoop`.
* `ep/hosting.go` loads leased arguments before `function.Call`; `resource/hosted.go` passes a
  `*ep.TensorLease[E]` to a parameter of that type, and `Signature.MaximumBytes` declares maxima.
  The type definition reads the handle's element type as it reads that of `*data.Tensor[E]`.
* Go serves no static functions and no procedures; leased static calls are tested with Go as the
  caller only.

## Conformance

`tensor-v1.json` (generated by `tools/gen-tensor-fixture.mjs` in esiur-ts; all four copies
regenerated in one change) gains:

* `leasedCalls`: call request bodies with their heads (position, element type, shape) and lease ids:
  one head in the list form (the bytes of the former `as-an-argument` of `headRejects`, now with
  `Leases`); the same in the `TypedMap` form with the head at index 1; two heads with an inline tensor between them (byte
  order); a head as a record field and as a tuple element of an argument; `StaticCall` and
  `ProcedureCall`; a return to owner; the same return-to-owner id twice; a call with no head
  (`Leases` `Null`).
* `leasedReplies`: `Leased` packets: a tensor result; a record with two heads and one inline tensor;
  a tuple.
* `leaseReads`: `GetLeaseRegion` requests and replies (age 0) built from a tensor as `regionReads`
  is, `LeaseEnded` from the owner and from the holder, and the bytes of the examples above.
* `leaseChoices`: the peer's limits, `InlineTensorLimit` and the tensors of a message, and which of
  them every library leases (rules 1-3 of "Sender: head or inline"). `tensor-ragged.md` added
  ragged items: an entry gains `offsetBytes`, the offset bytes of each item (0 for a tensor), and
  `refused`, true when rule 6 refuses the message, so the section covers rule 6 as well.
* `leaseScripts`: packet sequences an owner or a holder receives, with the expected answer or
  outcome: a read after `LeaseEnded` (`LeaseNotFound`); a read of an id of the reader's own parity
  (`LeaseNotFound`); a region outside the shape (the message); a read after the call's ending reply
  (`LeaseNotFound`); `LeaseEnded` from the owner during a load (`TransferFailed`); a reply with an age
  other than 0 (`TransferFailed`); an unknown return-to-owner id (`TransferFailed`); a `Leased`
  reply that returns an argument lease of the call it answers (the caller's own tensor); a region
  above the owner's own bound (`ParserLimitExceeded`); a `LeaseEnded` for an unknown id (ignored).
* `leaseRejects`, each with its message where the refusal has one (the text is pinned word for word;
  a misplaced head has none): a head with `Leases` `Null` (the former `as-an-argument` entry moved
  here with a new reason; its bytes gain the `00` item, and its `List` length grows by one); more
  ids than heads; fewer; an empty `Leases` list with no head; a repeated id of the sender's parity;
  the id 0; `Leases` that is not a `TypedList<UInt32>`; `Leases` missing; a bare `Arguments` value,
  with and without a head; a map that names an argument twice; a head in a list
  inside an argument; a head in a map inside an argument; a head two records deep; a head written as
  `TypeOfTarget`; a head in continuation form after an equal tensor in a tuple; a head in
  `Completed`, in `Chunk`, in `EventOccurred`; a head as the `Value` of a region reply; a `Leased`
  value without a head; `Leased` answering a request that is not a call.
* `chunkPlans` gains entries with an encrypted record limit below the packet limit.
* `headRejects` keeps its other entries.

The entry count under "Conformance" in `tensor-type.md` is corrected: with these sections the file
had 832 entries. `tensor-quantized.md` later added `quantized-values-leased` and
`quantized-scale-and-values-leased` to `leasedCalls` and `leasedReplies` (25 and 8 entries), two FP8
entries to `leaseReads` (17), and the value kinds `{"null":true}`, `{"uint8":n}` and
`{"uint32":n}`; it also writes every K-section TypeDef id as a decimal string, which made 1019
entries. `tensor-ragged.md` then added `ragged-leased` to `leasedCalls` and `leasedReplies` (26 and
9 entries), `ragged-values-read` to `leaseReads` (18), `ragged-region-outside-the-values` to
`leaseScripts` (15), four ragged entries to `leaseChoices` (21), and the value kind
`{"ragged": {dtype, shape, offsets, data}}` and `offsets` in a `head`. `call-deadline.md`
added the section `callDeadlines` (20 entries), which made 1166 entries. `pre-freeze-changes.md`
changed no entry of the K sections for leases (the snapshot rule changes no byte) and changed the
`QuantizedTensor` record in them: `quantized-values-leased` and `quantized-scale-and-values-leased`
in `leasedCalls` and `leasedReplies` have the six fields, and the value kinds gain
`{"uint32List":[n, ...]}` for `Blocks` (`tensor-quantized.md`, "Conformance"), which made 1197
entries. `review-follow-ups.md` changed no entry of the K sections and added three to
`quantizedRejects` (`tensor-quantized.md`, "Conformance"), which made 1200. The sections of
`session-token.md` (45) and of `stream-items.md` (25) change no entry of the K sections either. The
file now has 1270 entries.

Tests, in each library and across them (the esiur-ts interop .NET node, which needs a mode with
small limits as the journal mode is a separate node; the Python and Go harnesses against esiur-ts
and .NET):

* an 8 MiB argument and a 16 MiB result with default limits, in both directions, in the list and map
  forms, with two heads and an inline tensor in one call and a head as a record field; a pure Python
  and Go client as caller;
* a function with a `TensorLease` parameter that reads one region;
* a result read through a handle in parts, then released; a return to owner with no lease read on the
  wire;
* the refusals before any read: declared shape, declared maximum, `MaximumArgumentLoad`,
  `MaximumResultLoad`; admission waiting and its timeout; `MaximumLeasedBytes` and `MaximumLeases`;
* the process bound on argument loads, with small configured bounds: a call above it alone refused
  before any read, a call on a second connection that waits for the first and is admitted in
  order, its timeout, and a connection that closes giving back what was counted for it;
* a read of an empty region of a lease: `[0, Value]` with a tensor of no elements;
* `LeaseEnded` from a holder for an argument lease with a read waiting behind the guard: the
  waiting read and a later one are answered `LeaseNotFound`, and the call completes;
* the idle timeout with `LeaseEnded`; a result lease passed back to its owner more often than
  `LeaseIdleTimeout` and never read, which stays alive; the stall timeout of an owner that stops
  answering, after which the connection's other lease reads proceed;
* a handle from before a reconnect of the same connection object: composing it fails locally and
  its release sends nothing;
* a `Leased` reply to a call the caller gave up: its leases are released;
* a slow holder socket: no read reply dropped, the call completes; two peers loading from each
  other over slow sockets both complete;
* the connection closing mid-load in both directions, with no lease left in either table;
* a caller giving up while the node loads: the function does not run;
* a leased argument and result through a .NET and a TypeScript relay, and an upstream error reaching
  the downstream caller;
* an oversized event: not sent on that connection, the other subscribers receive it, the emitter is
  unaffected, no connection closes.

The benchmark of `tensor-large.md` gains a 256 MiB argument and a 256 MiB result over loopback and
the 100 Mbit link, against the same bytes inline with raised limits.

## Open questions

1. **Mutation of a leased tensor.** Closed on 2026-12-10 by `pre-freeze-changes.md`: a lease is a
   snapshot, and a result lease is copied when it is registered unless `LeaseCopies` is `None`
   (decision 7, "Owner: serving a lease"). The question was: by reference is fast and silently
   wrong if the owner changes the tensor, as a function that returns a property's own tensor does.
2. **Return to owner and change.** Closed on 2026-12-10 by `pre-freeze-changes.md`, on the side of
   "forbid": a node that receives its own lease back must not change the tensor ("Concepts",
   "Return to owner"). A KV cache that is appended to is a tensor property.
3. **Release without a packet.** A holder that loaded a result could let its last read end the lease,
   saving a `LeaseEnded`. It would add an item to `GetLeaseRegion`, which F and Q2 then share.
4. **`SetProperty` with a leased value**: the node loads, then sets atomically. This answers
   `tensor-large.md`, open question 3, with one more head position and no new mechanism.
5. **Window on long fat links.** Four 1 MiB chunks per round trip cap a 100 ms link at about
   40 MiB/s. Should the window adapt, or is Q2 the answer?
6. **Leases in stream items and map values.** A stream item could be leased (its stream bounds the
   lease's life), and E's `Map<String, Tensor>` for dynamic names would want map values as a head
   position. Neither is in K; nothing in this wire forbids adding them. A `Chunk` has a place for
   the `Leases` of an item since `stream-items.md`.
7. **Audit.** With decision 3 no manager sees a lease read. A deployment that audits every read loses
   that for leases.
8. **Repeated reads.** A holder may read a region again (a `TensorLease` parameter that revisits
   rows). A cap on the bytes served per argument lease, a multiple of its size, would bound a hostile
   node's amplification further; it would also refuse a legitimate revisit.
9. **One window or two.** Property loads keep `TensorFetchWindow` per tensor; lease reads have a
   window per connection. One window per connection for both would bound their sum.
10. **Reads per transfer.** The number of reads of one transfer is not capped. A peer that
    advertises tiny limits makes each chunk tiny, so a load takes many reads; lazy planning keeps
    that from costing memory, but not time or packets. A cap on the reads of one transfer, or a
    floor on the chunk size below which a load is refused, is not in the baseline.
