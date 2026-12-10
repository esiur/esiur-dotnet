# Tensors beyond one packet

Status: implemented, not released. One of the four designs of step 9 of the "Phasing" in
`tensor-type.md`. A wire change, and part of protocol version 2 (see "Compatibility").

Names below are written in .NET style (`PascalCase`); the TypeScript library uses the same names in
`camelCase`.

## Why

A tensor travels in one packet. It is bounded by the receiver's `MaximumAllocationSize` (4 MiB by
default) and the packet by `MaximumPacketSize` (8 MiB). A value that passes either limit is not
sent: the composer raises `RemoteParserLimitException` and the request or reply fails with
`ParserLimitExceeded`.

For a property that is worse than it sounds. The attach reply holds every property of the resource
in one packet, so one tensor above the limit makes the **resource** impossible to attach, its
other properties included. And a modification of such a property makes it unfit on every
connection: no subscriber is told anything.

Raising the limits on both sides is the answer `tensor-type.md` gives, and it stops working where
the limits are there for a reason: a browser that must not be made to allocate 500 MiB by a peer, a
gateway with a bounded receive buffer. The weights of a model, a volume, a large image are still
state that a resource should be able to hold.

The pieces are already there. A region is a part of a tensor that fits a packet, and a proxy
already applies regions to a copy. What is missing is a way to say "the tensor is here, come and
get it" and a request that reads a part.

## Goals and non-goals

Goals:

* A resource with a tensor of any size attaches, and its other properties behave as always.
* A client reads any part of a tensor property without holding the rest.
* A client that wants the whole tensor loads it in pieces, at its own pace, and ends with a copy
  that equals the node's at one revision, while the node keeps changing it.
* No receiver allocates more than it agreed to. The agreement is local to the receiver.
* Packets stay within the limits both sides advertise.

Non-goals:

* Fragmenting packets. The packet limit bounds what a peer buffers; a continuation mechanism
  would remove that bound for every value. This design moves a large tensor as many ordinary
  packets.
* Large tensors as function arguments, return values or event arguments. Arguments and return
  values are leased, by `tensor-arguments.md`; event arguments stay refused.
* Sending a large tensor from a client in one operation. A client changes one by region writes
  (`tensor-region-writes.md`).
* Large values that are not tensors.

## Concepts

**Head.** A tensor value without its elements: the element type and the shape. It stands for a
tensor the receiver may fetch.

**Inline.** A tensor sent with its elements, as today.

**Unloaded, loading, loaded.** The states of a tensor property on a proxy. `Loaded` is what every
tensor property is today.

**Chunk.** A region the proxy asks for while loading. It is a region like any other.

## Wire

### Head

A head is a tensor TDU with a fixed shape whose content is empty although the shape is not:
descriptor and no elements. Today that is the parse error "content length disagrees with the
shape". A tensor with a size of 0 has no elements and is never a head.

This design makes a head valid in four positions, all of them the state of a property:

* a property value in an attach reply;
* a property value in a reattach reply (and not the value of a box in a `RegionDelta` of
  `tensor-reattach.md`: a box that does not fit makes the node send the whole value, as a head);
* the value of `PropertyModified`;
* the value of `PropertyRegionModified`.

`tensor-arguments.md` adds four more: an argument of a call, the value of a `Leased` reply, and a
field or element of a record or tuple that is one of those ("Where a head is valid" there lists all
eight). Anywhere else (an event, an item of a list, a field two records deep, a journal entry, a
written value or region, the value of a region reply) it is a value that cannot be decoded: a
request is answered `ParseError`, a reply fails its request with `ParseError`, a notification is
dropped, and the connection stays open.

A ragged value (`tensor-ragged.md`, "Heads") has a head of its own: its descriptor and its
offsets, with no elements. It is valid in the first three positions above and not as the value of
`PropertyRegionModified`, which is a region of the values tensor and so stays a tensor or a tensor
head.

### Request: `GetPropertyRegion` (0x6)

In the invoke group, after `SetPropertyRegion` (0x5).

| # | Argument | Type | Notes |
|---|----------|------|-------|
| 0 | `ResourceId` | `UInt32` | an attached resource |
| 1 | `Index` | unsigned, fewest bytes | the property |
| 2 | `Offset` | `TypedList<UInt32>` | one item per dimension |
| 3 | `Size` | `TypedList<UInt32>` | one item per dimension |

The reply is `Completed` with `[Age, Value]`: the age of the property (`UInt64`) when the elements
were read, and the region as a tensor with a fixed shape. The value is never a head: a region that
does not fit the peer's limits is an error (`ParserLimitExceeded`), and the client asks for less.

A region may be empty: a size of 0 in a dimension fits at any offset up to the end of that
dimension, and not past it (`float32-empty-region`, `float32-empty-region-in-the-last-dimension`
and `float32-empty-region-at-the-end` in `regions`, `empty-region-past-the-end` in
`regionRejects`). A read of it answers `[Age, Value]` with a tensor of no elements. What a write
of one does is in `tensor-region-writes.md` ("Node").

Errors: `ResourceNotFound`, `PropertyNotFound`, the permission error of a property read, and as
execution errors the two messages of `Instance.ModifiedRegion`:
``Property `Weights` is Tensor<Float32>[2,3] and has no region of size [1,4] at offset [1,0].`` and
``Property `Weights` holds no tensor to take a region of.``

The request works on any tensor property, loaded or not, and needs the resource to be attached on
the connection. On a ragged property `Offset` and `Size` address its values tensor, and the errors
name the ragged value and its values tensor:
``Property `Tokens` is Ragged<Int32>[2,~] with values Tensor<Int32>[4] and has no region of size [5] at offset [0].``
A ragged value as the `Value` of the reply is refused (`tensor-ragged.md`, "Heads").

`GetLeaseRegion` (`tensor-arguments.md`) ends in the same `Offset` and `Size` and is answered with
the same `[Age, Value]`, so a change to the shape of one is made to the other. A head as the
`Value` of either reply is a value that cannot be decoded; it is reserved for Q2 of
`ml-roadmap.md`, which may give it the meaning "the elements follow on a bulk stream".

## Semantics

### Node: head or inline

The node decides per value and per connection, from the limits the peer advertised:

1. A tensor larger than the peer's `MaximumAllocationSize` is a head.
2. In an attach or reattach reply, tensors become heads, largest first, until the tensors left
   inline are together at most half of the peer's `MaximumPacketSize`.
3. A `PropertyModified` or `PropertyRegionModified` that would not fit is sent with a head.
4. `EpConnection.InlineTensorLimit` (unset by default) makes every tensor above it a head, for a
   node that wants cheap attaches whatever the peers allow. A server's value is the default of the
   connections it accepts, and a client can set its own.

A head has the same bytes on every connection, so a modification has at most two shared packets,
the inline one and the head one, each composed on first use.

A ragged value (`tensor-ragged.md`, "Properties, heads and loading") follows these rules with its
content length, offsets and elements, as its size. Its head keeps the offsets inline, so in rule 2
a ragged head still counts its offset bytes, and a ragged value with no elements is never a head.
Rule 2 can therefore end with every tensor and ragged value a head and a reply that still passes
half the packet limit; that reply, and one in which the offsets of one ragged value are above the
smaller of the peer's `MaximumAllocationSize` and half its `MaximumPacketSize`, fails to compose
with `ParserLimitExceeded` (`tensor-ragged.md`, "Limits").

With heads a property is never unfit: the recovering value of a stale property ("Slow subscribers"
in `tensor-type.md`) is a head when the whole value does not fit, and a head always fits. The
exception is a ragged head whose offsets do not fit the peer's limits: as the value of a
`PropertyModified` it is not sent, and the property is unfit on that connection until its next
whole value.

### Node: reading a region

`GetPropertyRegion` checks `GetProperty` on the member, as a journal query does. Then, inside the
journal lock of the resource, it reads the age of the property, copies the region out and
**queues the reply**. The lock is what makes the next section work:

> A reply to `GetPropertyRegion` and the notifications of the same property are on the connection
> in the order of their revisions. When a reply with age `A` arrives, every notification of the
> property up to `A` has arrived before it and every later one arrives after it.

A notification the slow-subscriber rule skipped is not an exception to this: the property is then
stale on the connection and the next thing the proxy receives for it is a whole value or a head,
which restarts the load (below).

### Proxy: three states

| State | The proxy holds | A region notification |
|-------|-----------------|-----------------------|
| `Unloaded` | the head and the age | the age advances; the elements are dropped |
| `Loading` | a buffer of the full shape, partly filled | written into the buffer |
| `Loaded` | the tensor | written into the tensor, as today |

A head makes the property `Unloaded`. Its value reads as null, `EpResource.GetTensorHead(name)`
gives the element type and shape, and a modification is raised whose value is null. The `Base`
check is the same in all three states, since it compares ages and not elements.

A ragged property (`tensor-ragged.md`) has the same three states over its values tensor:
`Unloaded` holds the head with its offsets, the buffer of `Loading` has the values tensor's shape,
and `Loaded` holds the ragged value. A received head is checked against the property's declaration
before it is compared with `MaximumTensorSize`, which counts the values tensor's element bytes.
Beside the load number the proxy keeps an offsets counter for each ragged property, incremented by
every whole value and every head it receives for it, since an `Unloaded` property that receives a
new head starts no load though its offsets change.

**Loading.** The proxy allocates the buffer, splits the shape into chunks (below) and sends
`GetPropertyRegion` for each, with at most `TensorFetchWindow` (4) requests outstanding. Then it
does the simplest thing possible: it writes whatever arrives, in the order it arrives.

* A chunk is written into the buffer.
* A region notification that passes the `Base` check is written into the buffer.

By the ordering above a chunk contains every modification up to its age, and every modification
after its age arrives later and is written over it. A notification that touches a part not yet
fetched is written and later overwritten by a chunk that already contains it. When the last chunk
is in, the buffer equals the node's tensor at the proxy's age of the property. The property
becomes `Loaded` and one modification is raised with the whole value.

Two checks keep a wrong copy out:

* The `Age` of a chunk has to equal the age the proxy holds for the property. If it does not, a
  notification was lost. The load is abandoned and the resource resynchronized, exactly as for a
  region whose `Base` does not match.
* Every load has a number. A whole value or a head for the property ends the current load: an
  inline value makes the property `Loaded`, a head makes it `Unloaded` and, if the tensor is still
  wanted, starts a new load. Replies to requests of an earlier load, successful or failed, are
  dropped by that number.

**A head in a region notification.** The region was too large to send. The proxy takes the
revision, and for a `Loading` or `Loaded` property fetches the box in chunks into the tensor it
has, under the same two checks. A box that cannot be fetched makes the proxy ask for the whole
state. Until those chunks arrive the copy is behind in that box; the
property is `Loading` and consumers are told when it is `Loaded` again.

### Chunks

A chunk is a box of at most `TensorChunkSize` bytes (1 MiB by default), never more than the
smaller of the two peers' allocation limits and half of their packet limits, and, on an encrypted
session, half of either side's `MaximumEncryptedRecordSize`, since a packet above the record limit
fails after it is composed. With the defaults the record limit is the packet limit plus 1 KiB and
the plans do not change. The shape is cut
along the first dimension into slabs of whole rows; a single row that is still too large is cut
along the second, and so on. Chunks are requested in row-major order.

With the defaults a 400 MiB tensor is 400 requests, four at a time.

### What loads

Loading is the receiver's decision. Nothing about it is sent to the node, which serves regions to
whoever is allowed to read the property.

| Setting | Default | Meaning |
|---------|---------|---------|
| `EpConnection.MaximumTensorSize` | 0 | A head up to this size is loaded without being asked for |
| `EpConnection.TensorChunkSize` | 1 MiB | Target size of a chunk |
| `EpConnection.TensorFetchWindow` | 4 | Outstanding chunk requests of one loading tensor |

* With the default of 0 nothing loads by itself. A resource with a large tensor attaches at once
  and the property is `Unloaded`. Before this design that attach failed.
* With a bound, an attach completes when the tensors within the bound are loaded, so typed code
  that reads the property after `Get` finds the tensor. A load that fails fails the attach. A
  head that arrives later, for a modification, loads in the background, and the property keeps
  its previous tensor until the new one is complete.
* A head above the bound stays `Unloaded`.
* The bound is for properties only. A leased argument or result is bounded by the acceptance bounds
  of `tensor-arguments.md` ("Limits and memory bounds"), checked from the heads before any read.

### Client

```csharp
var head = layer.GetTensorHead(nameof(Layer.Weights));       // null when the tensor is loaded

// A part, without holding the rest. Works in every state.
Tensor<float> rows = await layer.GetRegion<float>(nameof(Layer.Weights),
                                                  new[] { 0, 0 }, new[] { 16, 768 });

// The whole, whatever MaximumTensorSize says. Progress in bytes.
Tensor<float> all = await layer.LoadTensor<float>(nameof(Layer.Weights), progress);
```

* `GetRegion` is `GetPropertyRegion`. On a `Loaded` property it is answered from the copy, with no
  request. Its result is the caller's own tensor. TypeScript: `resource.getRegion(name, offset,
  size)` and `resource.loadTensor(name, { onProgress })`.
* `LoadTensor` makes the property `Loaded` and keeps it so: later heads for it load too.
* `UnloadTensor(name)` drops the copy and returns to `Unloaded`. It ends a load in flight, whose
  callers get an error.
* A consumer that works on an `Unloaded` property subscribes to its modifications. The value of
  each is null. A region update carries its `Region` when the node sent the elements, and
  `RegionOffset` with a `Head` (the size of the region) when it did not; a new tensor carries
  only `Head`. The consumer calls `GetRegion` for what it shows.

A .NET `Tensor<T>` is indexed by `int`, so a tensor of more than 2^31 - 1 elements cannot be
`Loaded` there. `GetRegion` still reads it.

On a ragged property (`tensor-ragged.md`, "Region updates and region writes") `GetTensorHead`
returns a head whose `Ragged` gives the offsets, which is how `GetRows` reads them on an
`Unloaded` property. Beside `GetRegion` and `LoadTensor` there are:

* `GetRows(name, first, count)`, which reads rows of the batch as one region of the values tensor
  and returns them as a ragged value, and `SetRows(name, first, rows)`, which writes rows whose
  lengths equal the current ones; TypeScript `getRows` and `setRows`, Python `get_rows` and
  `set_rows`.
* In .NET, `LoadRagged(name)` and `LoadRagged<T>(name)` load a ragged property, as `LoadTensor`
  loads a tensor one; TypeScript's `loadTensor` gives either.

### Relays

A relaying proxy sends its own subscribers a head for a property it holds `Unloaded`, and answers
their `GetPropertyRegion` by forwarding it to the origin. The ordering guarantee has to hold on
each hop: the relay queues the forwarded reply and the forwarded notifications in the order it
received them. For a `Loaded` property it answers from its copy, under the lock, like a node.

## Node side

Nothing changes in the API: a resource holds a `Tensor<T>` of any size the process can allocate
and calls `ModifiedRegion`.

`ModifiedRegion` copies the region for the notifications and the journal, also when every
connection will receive it as a head. Making that copy on first use is left for later.

The journal is unchanged: a whole value or a region above `maximumBytesPerResource` is not
retained, and a journal reply or a state query that does not fit the peer fails with
`ParserLimitExceeded`. A journal of large tensors is not part of this design.

## Network cache

A property that is `Unloaded` is left out of the mirror, which is then `partial`, like an excluded
tensor (`network-cache-interceptor.md`, "Tensor properties"). A `Loaded` one is mirrored if the
policy and `maxEntryBytes` allow it, and should be stored in chunks
(`tensor-chunked-storage.md`).

## Compatibility

* The head and `GetPropertyRegion` are part of protocol version 2, like `tensor-reattach.md` and
  `tensor-region-writes.md`.
* Nothing is negotiated: every peer reads a head, and whether it then loads is its own setting.
* A deployment that raised its limits to move large tensors inline keeps working. Tensors that fit
  the peer's limits are inline as before.
* No type definition changes, so no signature changes.

## Implementation notes

* **.NET.** The general parser never reads a head. The four positions look at the value's TDU
  before they parse it (`TensorHead.TryRead`) and everything else keeps the error.
  `EpRequestGetPropertyRegion` sends its reply inside the journal lock (`Instance.ReadRegion`), as
  the attach handler does. On the proxy the reply is not handed to the caller when it is parsed:
  it goes through the queue that orders the notifications of the connection, which is what
  carries the ordering to the code that fills the buffer. The proxy state is in `EpResource`; a
  load is a small class that owns the buffer and the chunk list, and a load that was ended is
  told apart by identity.
* **Two neighbouring arguments of one type** (the offset and the size of `GetPropertyRegion`) are
  composed with a type continuation, so a library has to read a continuation in request
  arguments.
* **TypeScript.** A node reads the region and queues the reply in one turn, which is the same
  ordering guarantee. A browser allocates the buffer as one typed array; a failed allocation
  fails the load with the size in the message.
* **Encryption and compression** work per packet and need nothing.

## Conformance

`tensor-v1.json` gains `heads` (head TDUs of each element type, and packets of the four
positions with a head), `headRejects` (a head as a value, in a list, in a journal entry),
`regionReads` (request and reply packets) and `chunkPlans` (a shape, the limits, and the chunks
every library must produce for them, encrypted record limits among them). The `as-an-argument`
entry of `headRejects` moved to `leaseRejects` with `tensor-arguments.md`, where a head as an
argument is valid beside `Leases` and refused beside `Leases` `Null`.

Tests, in each library and across them:

* a resource with a tensor above the peer's limits attaches, and its other properties are there;
* a load while the node writes regions at random ends with a copy equal to the node's tensor, for
  many seeds;
* a whole value and a head arriving during a load;
* a chunk whose age does not match abandons the load and resynchronizes;
* `GetRegion` on an unloaded property, and the two refusals;
* a head through a relay.

The benchmark of `tensor-type.md` gains a 256 MiB load over loopback and over a 100 Mbit link, with
the node idle and with the node writing, against the same bytes sent inline with raised limits.

## Open questions

1. **What changed since.** A head for a property the proxy already has loaded (a stale flush, a
   region too large) makes it fetch everything, or the whole box. With the change log of
   `tensor-reattach.md`, `GetPropertyRegion` could take an age and answer with the boxes changed
   since.
2. **The default of `MaximumTensorSize`.** 0 is safe and surprises typed code, which finds null
   where it declared a tensor. Any other default lets a peer make a client download that much on
   an attach.
3. **Creating a large tensor from a client.** A client can write regions into a tensor the node
   holds. It cannot give a property a new large tensor. A `SetProperty` with a head ("allocate
   this shape, zeroed") followed by region writes would do it, without atomicity.
4. **Arguments and return values.** Answered by `tensor-arguments.md`: a head in an argument or a
   return value, its elements served by a lease rather than by a temporary resource.
5. **Compression.** Chunks of weights compress poorly and chunks of sparse data very well. A
   per-chunk codec is cheap to add to `GetPropertyRegion` and costs a negotiation the protocol
   has avoided so far.
