# Region writes from a client

Status: implemented, not released. One of the four designs of step 9 of the "Phasing" in
`tensor-type.md`. A wire change, and part of protocol version 2 (see "Compatibility").

Names below are written in .NET style (`PascalCase`); the TypeScript library uses the same names in
`camelCase`.

## Why

Region updates travel one way. A node changes a part of a tensor and every subscriber receives
that part. A client that wants to change one row has two choices: `SetProperty` with the whole
tensor, or a function the application writes for the purpose. The first sends megabytes for a row
and silently overwrites what another client changed in the meantime. The second works, and every
application writes it again with its own arguments and its own idea of a conflict.

## Goals and non-goals

Goals:

* A client changes a part of a tensor property by sending that part.
* The change reaches every subscriber, the writer included, as the `PropertyRegionModified` the
  node would have published for a change of its own.
* A writer can make its write conditional on the revision it computed it from.
* A property accepts region writes only when its resource says so.

Non-goals:

* Merging concurrent writes. A conditional write that lost is refused; the writer decides.
* Transactions over several regions or several properties.
* Writing a region of a tensor the node does not hold (a property that is null). The first value
  is set whole.
* Changing the shape. That is a whole-value `SetProperty`.

## Wire

### Request: `SetPropertyRegion` (0x5)

In the invoke group, after `QueryResourceJournal` (0x4).

| # | Argument | Type | Notes |
|---|----------|------|-------|
| 0 | `ResourceId` | `UInt32` | as in `SetProperty` |
| 1 | `Index` | unsigned, fewest bytes | the property |
| 2 | `Base` | `UInt64` or `Null` | the property age the write depends on; `Null` for none |
| 3 | `Offset` | `TypedList<UInt32>` | one item per dimension |
| 4 | `Value` | tensor, fixed shape | the elements to write; its shape is the size of the region |

Arguments 3 and 4 are the `Offset` and `Value` of `PropertyRegionModified`, with the same
encoding. The request is bounded like any other: the tensor by the node's allocation limit, the
packet by its packet limit, and the client refuses to send what the node's advertised limits would
refuse.

### Reply

`Completed` with one value: the revision (`UInt64`) the write was given. The writer's copy holds
the write once the age of the property on its proxy has reached that revision.

Errors, as execution errors with the code `RuntimeException` and the message, unless a code is
named:

| Case | Message or code |
|------|-----------------|
| No such resource or property | `ResourceNotFound`, `PropertyNotFound`, as `SetProperty` |
| Permission | `SetPropertyDenied`, from the same check as `SetProperty` |
| The property does not accept region writes | ``Property `Weights` does not accept region writes.`` |
| The property holds no tensor | ``Property `Weights` holds no tensor to take a region of.`` |
| Another element type | ``Property `Weights` is Tensor<Float32>[2,3] and cannot take a region of Tensor<Float64>.`` |
| The region does not fit | ``Property `Weights` is Tensor<Float32>[2,3] and has no region of size [1,4] at offset [1,0].`` |
| `Base` is not the age of the property | new code `RevisionConflict`: ``Property `Weights` is at revision 12 and the write builds on revision 9.`` |
| The resource refused | the message of the exception it threw |

The second and fourth messages are those of `Instance.ModifiedRegion`.

On a ragged property (`tensor-ragged.md`, "Region updates and region writes") the request writes a
region of its values tensor: `Offset` and `Value` have the rank of the values tensor, and the two
messages that name the property's value name the ragged value and its values tensor:

* ``Property `Tokens` is Ragged<Int32>[2,~] with values Tensor<Int32>[4] and cannot take a region of Tensor<Float32>.``
* ``Property `Tokens` is Ragged<Int32>[2,~] with values Tensor<Int32>[4] and has no region of size [5] at offset [0].``

A ragged value as the `Value` of the request is refused before the region is looked at, answered
Management `ParseError` with ``The value of a region is a tensor, not Ragged<Int32>[2,~].``, and
nothing changes. The offsets, and so the row lengths, change only by a whole `SetProperty`.

## Semantics

### Node

The handler resolves the resource and the property and applies the managers with
`ActionType.SetProperty`, rate control included, exactly as `SetProperty` does. A manager that
allows a client to set a property allows it to set a part of it; there is no separate action.

Then, inside the journal lock of the resource:

1. The property accepts region writes, holds a tensor, and the region is one of that tensor with
   the same element type. Otherwise the errors above.
2. `Base`, when given, equals the age of the property. Otherwise `RevisionConflict`.
3. The resource is asked (below). An exception refuses the write and nothing has changed.
4. The elements are written into the tensor (`Tensor.AssignRegion`).
5. The modification is raised as by `Instance.ModifiedRegion`: the next revision, the store, the
   journal entry of a `[Historical]` property, and `PropertyRegionModified` to every attached
   connection, whose `Base` is the age the property had in step 2.

The steps are one unit under the lock, so two writes are applied one after the other and every
subscriber sees them in the order the node applied them. The region the notification carries is
the received value itself: it is the writer's buffer, already separate from the tensor, so
nothing is copied a second time.

The reply is sent after step 5. The notification of the write is queued on the writer's connection
before the reply, unless the property is stale there, in which case the writer receives the write
with the whole value when its connection drains.

**An empty region is a write like any other.** A `Value` with a size of 0 in a dimension is a
region of the tensor when it fits (`tensor-large.md`, "Request: `GetPropertyRegion`"), and it goes
through every step: `Base` is checked, so a conditional one can lose with `RevisionConflict`; the
resource is asked; no element changes; the property takes the next revision; the store and the
journal are given the region; `PropertyRegionModified` with a tensor of no elements goes to every
attached connection; and the reply carries the new revision. A node does not answer it as a no-op
with the old age: the writer waits for its copy to reach the revision of the reply, which only the
notification brings. One that does not fit (an offset past the end) is refused with the message of
a region that does not fit. .NET and TypeScript were found to agree on 2026-12-10
(`review-follow-ups.md`, item 7), and a region a node publishes itself with a size of 0 has always
taken a revision the same way.

### What a property has to say

A setter may validate, normalize or react. A region write goes around it, so it is off unless the
resource turns it on:

```csharp
[Resource]
public partial class Layer : IRegionWriteHandler
{
    [Export, TensorShape(-1, 768), RegionWritable] Tensor<float> weights;

    // Optional. Runs before the elements are written; an exception refuses the write.
    public void RegionWriting(PropertyDef property, TensorRegion region, EpConnection sender) { }
}
```

* `[RegionWritable]` on an exported tensor field or property. It requires the property to be
  writable by a client in the first place; on a read-only property it is an error when the type
  definition is built.
* A resource that wants a say implements `IRegionWriteHandler`, with the one method above.
* The hook sees the region and the tensor as it is before the write. It must not keep the region.
* TypeScript: the decorator `@RegionWritable()` beside `@Export(t.tensor(t.f32, [null, 768]))`,
  and an optional `onRegionWriting(name, region, sender)` on the resource.
* A dynamic resource implements `IDynamicRegionResource`, whose
  `SetResourcePropertyRegionAsync(index, region, baseAge)` answers with the revision, or region
  writes to it are refused.
* A rectangular array property (`float[,]`) can be region writable; the elements are written into
  the array.

Whether a property is region writable is not in the type definition. A client finds out by the
refusal. Putting it there is open question 1.

### Client

```csharp
var revision = await layer.SetRegion(nameof(Layer.Weights), new[] { row, 0 }, rowTensor);

// conditional: only if nobody changed the property since the copy this was computed from
await layer.SetRegion(nameof(Layer.Weights), new[] { row, 0 }, rowTensor,
                      baseAge: layer.GetAge(nameof(Layer.Weights)));
```

* `EpResource.SetRegion(name or index, offset, value, baseAge = null)` returns the revision.
  TypeScript: `resource.setRegion(name, offset, value, { baseAge })`.
* The client checks what it can before it sends: the element type against the declaration, the
  rank, and the region against its own copy when it holds one. The messages are the node's.
* The proxy does **not** write into its own copy, neither when it sends nor when the reply
  arrives. That differs from `SetProperty`, where the proxy stores the value on the reply. A
  region is applied only by its notification, where the `Base` check is: applying it a second time
  on the reply would be harmless for the elements and wrong for the age. The copy therefore
  changes when the notification arrives, as it does for every other subscriber. A client that
  wants to show the change at once keeps its own pending state.
* The value is a tensor. Nothing converts: a list of numbers is made a tensor by the caller.
* On a ragged property, `SetRows(name, first, rows)` (`tensor-ragged.md`) writes whole rows whose
  lengths equal the current ones: it computes the run of the values tensor from the offsets the
  proxy holds and sends it as one `SetPropertyRegion` with `Base` the age the proxy holds, so a
  whole value it has not seen yet makes the write fail with `RevisionConflict` instead of landing
  in other rows. A caller that computes a run from offsets itself and writes it with `SetRegion`
  passes the age of those offsets as `baseAge` for the same reason.

### Conditional writes

`Base` is the age of the **property**, the number the proxy keeps per property, not the cursor of
the resource. A write with a `Base` succeeds only when no modification of that property, whole or
region, by anyone, came between the copy the writer looked at and the write.

That is coarse: two writers of different rows conflict. It is also the only condition the node can
check without keeping history. A writer that works on rows nobody else touches writes without a
`Base`; a writer that edits what others edit uses it and, on `RevisionConflict`, waits for its
copy to reach the revision named in the message, computes again and retries. With the change log
of `tensor-reattach.md` the node could accept a write whose region no later box intersects; that is
open question 2.

### Relays

A proxy that relays a resource forwards the request to the origin with the same arguments and
returns its reply. `Base` and the revision in the reply are the origin's, which are the ages the
relay holds and passes on. The relay applies nothing itself; the write comes back to it as a
notification.

### Stores and the journal

Nothing new. A region write is a region modification: an `IRegionStore` receives it through
`ModifyRegion`, any other store the whole value, and a `[Historical]` property gets a
`PropertyRegionModified` entry. The journal does not record who wrote.

## Limits

A region write is rate limited as a property set of the same member. A deployment that takes region
writes from many clients should set the member's rate, since each accepted write is a notification
to every subscriber.

## Compatibility

* `SetPropertyRegion` is a request of protocol version 2, like those of `tensor-reattach.md` and
  `tensor-large.md`, so every node a client can connect to knows it.
* A request code a library does not know is answered with `NotSupported`, so a later addition to
  the protocol is refused by an older peer and does not wait for a reply that never comes.
* `RevisionConflict` is a new exception code, the next free one.
* No type definition changes, so no signature changes.

## Implementation notes

* **.NET.** `EpRequestSetPropertyRegion` beside `EpRequestSetProperty` in
  `EpConnectionProtocol.cs`, sharing its resolution and its manager call.
  `Instance.WriteRegion(propertyDef, offset, value, baseAge, sender)` does steps 1 to 5 under the
  journal lock and shares the tail of `ModifiedRegion`.
* **TypeScript.** The same in `EpConnection.ts` and `Instance.ts`; steps 1 to 5 run in one turn.
* **Large tensors.** With `tensor-large.md` a client writes a tensor that does not fit one packet
  as a series of region writes. They are separate revisions and are not atomic.

## Conformance

`tensor-v1.json` gains `regionWrites`: request packets with and without `Base`, the reply, and for
a starting tensor the tensor after the write and the notification every subscriber receives; and
`regionWriteRejects`: requests with the message or code of the refusal.

An interoperability test in both directions: two clients attached to one resource, one writes a
row, both copies equal the node's tensor; a conditional write loses against a concurrent one and
succeeds on retry; a write to a property that is not region writable is refused. A write of an
empty region is tested in each library, and from an esiur-ts client against a .NET node: it is
given a revision above the age of the property, both clients receive the notification, and no
element changes.

## Open questions

1. **In the type definition.** A flag on the property would let a client, a generated proxy and a
   user interface know that a property takes region writes. It changes the definition and its
   signature. An annotation is the cheap form.
2. **Finer conditions.** With the change log the node can tell whether any box after `Base`
   intersects the region and accept the write when none does, so writers of different rows never
   conflict. The log is coarse after merging, which only produces false conflicts.
3. **Several regions in one write.** The same question as open question 1 of `tensor-type.md`,
   from the other side: a write of 200 scattered rows is 200 requests and 200 revisions.
4. **Echo.** The writer receives its own elements back in the notification. A flag in the
   notification ("yours, apply the value you sent") would save the bytes at the cost of the proxy
   keeping every unanswered write.
