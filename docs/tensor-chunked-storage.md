# Chunked tensor storage

Status: design proposal, not implemented. One of the four designs of step 9 of the "Phasing" in
`tensor-type.md`; the other three are implemented. No wire change. Applies to `Esiur.Stores.MongoDB` first; the form is
written so that other stores, and the stores of the network cache, can use it.

## Why

A stored tensor is one binary value: its descriptor and its elements (`tensor-type.md`, "Stored
form"). A binary value cannot be updated in part, so `MongoDBStore` answers a region by marking the
property and writing the **whole tensor** later, at most once per `TensorFlushInterval`.

That has three costs:

* A tensor that changes one row a second is rewritten whole every second. For 12 MiB that is
  12 MiB of writes, of oplog and of replication per second, for a few kilobytes of change.
* A MongoDB document holds 16 MiB, and the tensors of a resource share one document. A resource
  with a 20 MiB tensor cannot be stored at all.
* A reader gets all or nothing. With `tensor-large.md` a node may hold tensors it never needs in
  one piece.

## Goals and non-goals

Goals:

* A region update writes the chunks it touches and nothing else.
* A stored tensor is not limited by the size of a document.
* What a reader finds is always the tensor of one revision, with the age of that revision, also
  after a process stopped in the middle of a write. No multi-document transaction is required.
* Tensors stored in the current form are read as before, and nothing is converted until it is
  written.

Non-goals:

* `EntityStore`. An entity is saved by the application's `DbContext`, whose change tracker
  compares the tensor whole. A model with large tensors keeps them on a resource in another store.
* Compression and deduplication of chunks.
* Reading a stored tensor in part from outside the node. The store serves its node.
* Storing history. That is the journal.

## Concepts

**Chunk.** A run of consecutive elements of the tensor in row-major order, stored as one binary
value. All chunks of a tensor have the same number of elements, except the last.

**Manifest.** What stands where the binary value stood: the element type, the shape, the chunk
size and the two numbers below. It is small and it is written in one operation.

**Tensor id.** Names one stored tensor. A property that is given a new tensor (a whole-value
modification) gets a new id; region updates keep it.

**Sequence.** A counter per stored tensor that grows with every flush. A chunk is stored under the
sequence of the flush that wrote it, and the manifest names the last sequence that is complete.

## Why chunks are linear

A chunk is a range of the flat element array, not a tile of the shape.

* A region turns into ranges of the flat array with the walker the library already has
  (`TensorRegion` runs), and a range into chunk numbers by one division.
* The commonest region, a block of whole rows, is one range and touches the fewest chunks.
* Reading is a concatenation.

The cost is a region that is narrow in the first dimension and long in a later one, a column: it
touches every chunk it crosses. Tiles would serve it better and are open question 1.

## Stored form

### Manifest

In MongoDB the entry of a property is `values.<name>`, a document with `age`, `modification` and
`value`. A chunked tensor has `tensor` in place of `value`:

```
values.Weights: {
  age: 1041,
  modification: ISODate(...),
  tensor: {
    v: 1,                      // version of this form
    id: ObjectId(...),         // tensor id
    seq: 37,                   // last complete sequence
    dtype: "float32",          // the names of the JSON form
    shape: [4096, 768],
    chunk: 65536               // elements per chunk
  }
}
```

An entry has `value` or `tensor`, never both, so no value of any type can be mistaken for a
manifest. `age` and `modification` are those of the revision the chunks at `seq` hold.

A ragged value (`tensor-ragged.md`, "Stored form") has a manifest of version 2, `v: 2`, so a
reader that knows only version 1 refuses it ("the manifest names a known version") instead of
reading its values tensor as the whole value. Its `shape` writes a ragged dimension as `null`, and
it gains `offsets`, a binary value holding the offset lists exactly as they travel. The chunks are
linear runs of the values tensor's elements, so a region of the values tensor touches the chunks
it would touch for a tensor. A whole-value modification is a new tensor id with new offsets. The
offsets have to fit the document with the rest of the resource (16 MiB, about four million rows).

### Chunks

Chunks live in one collection per store, `tensor_chunks`:

```
{ _id: { t: ObjectId(tensor id), i: 12, s: 37 }, d: BinData(0, ...) }
```

* `i` is the chunk number, `s` the sequence that wrote it.
* `d` is the elements exactly as they travel: little-endian, row-major, a `Bool` as 0 or 1. It has
  no descriptor; the manifest has it.
* The default index on `_id` is the only index. It orders the chunks of a tensor by number and
  then by sequence, which is the order a reader wants.

For a store that is not MongoDB the same three things are kept under any key that sorts the same
way: `tensor id / chunk number / sequence`.

### What is current

The chunk of number `i` is the stored chunk `(t, i, s)` with the largest `s` that is not above the
manifest's `seq`. Chunks above `seq` do not exist for a reader. A chunk number with no chunk is
all zeros, so a new tensor that is mostly zeros stores only what is not.

### Sizes

| Setting | Default | Meaning |
|---------|---------|---------|
| `MongoDBStore.TensorChunkBytes` | 256 KiB | Target size of a chunk; fixed per stored tensor in its manifest |
| `MongoDBStore.TensorChunkThreshold` | 1 MiB | A tensor below this stays one binary value |
| `MongoDBStore.TensorFlushInterval` | 1 s | Unchanged |

For a ragged value the threshold compares with its content length, offsets and elements, the
size it would have as one binary value.

A tensor below the threshold is stored as today: one value with subtype `0x80`. Chunking buys
nothing for it, and the common small tensor keeps its single write. A tensor crosses the threshold
only by a whole-value modification, since a region cannot change the size.

## Writing

### A region

`ModifyRegion` does not write. It adds the chunk numbers the region touches to the property's
dirty set, in memory, and marks the property, as it marks it today.

When the flush interval has passed the store does what it does today, with chunks:

1. Inside `Instance.ReadProperty`, under the journal lock: take the dirty set, copy the elements of
   those chunks out of the tensor, and read the age and the modification time. The copy is of one
   moment and so is the age.
2. Outside the lock: insert each copied chunk under `seq + 1`.
3. Update the manifest in one operation: `seq` becomes `seq + 1`, with the age and the time of
   step 1. This is the commit.
4. Delete the chunks this flush replaced: the same numbers with a lower sequence.

A reader that comes before step 3 finds the old manifest and, by the rule of "What is current", the
old chunks. One that comes after finds the new manifest and the new chunks. There is no moment at
which it finds a mixture, and no transaction is needed for that, only the one update of step 3.

The update of step 3 names the tensor id and the old `seq` in its filter. If it matches nothing,
something else wrote the property in between (a whole value, below) and the flush discards its
chunks.

### A whole value

`Modify` with a tensor at or above the threshold: a new tensor id, every chunk that is not all
zeros inserted under sequence 1, then the manifest written with the new id. The chunks of the
previous id are deleted afterwards. A whole value is written at once, as today, and through the
same queue: it replaces what is pending for the property.

A value that is no longer a chunked tensor (null, a small tensor, another type) is written as
`value`, the `tensor` field is removed in the same update, and the chunks are deleted afterwards.

### After a stop

A process that stops between steps leaves chunks nobody refers to: above the manifest's `seq`
(stopped before the commit), below a newer chunk of the same number (stopped before step 4), or of
a tensor id no manifest names. None of them is ever read. They are removed:

* when the resource is loaded, for its own tensors: chunks above `seq` and superseded chunks;
* by `MongoDBStore.CollectTensorChunks()`, which removes the chunks of ids that no manifest names.
  It runs when the store starts and can be called by the application.

What is lost by a stop is what was not yet flushed: at most one interval, as today. What is found
is the tensor at the stored age.

### Failures

A write that fails is logged and tried again after the next interval, as today. The dirty set of a
failed flush is merged back, so the retry writes those chunks with their then current content
under a new sequence.

## Reading

`Fetch` finds a manifest, allocates the tensor from its shape, and reads the chunks of the tensor
id with one query in `_id` order. For each chunk number it takes the last chunk at or below `seq`
and copies it into place. Then it checks what it can:

* the manifest names a known version, a `dtype` of the fifteen names and a shape whose size does not
  overflow;
* every chunk has the length its number implies;
* no chunk number is beyond the shape.

For a ragged value `Fetch` first checks the offsets by rules 1 to 3 of "Validation of a value" in
`tensor-ragged.md`, and derives the values tensor's shape from them (the last offset of the last
ragged dimension, then the sizes after it); the chunks are checked against that shape.

A manifest or a chunk that fails is refused when the resource is loaded, with the property named,
like a value of subtype `0x80` that is not a stored tensor.

A rectangular array property is read back into its array type, as today.

## Other stores

The form does not depend on MongoDB. A store needs an ordered key space and one atomic write of a
small value.

* **A store of an application** implements `IRegionStore` and may keep chunks in files or rows.
  The library gives it the two pieces that are not obvious: `TensorChunks.Touched(shape, chunk,
  region)`, the chunk numbers of a region, and `TensorChunks.Copy(tensor, chunk, number)`.
* **TypeScript** has `MemoryStore` alone, so nothing is implemented there. `TensorChunks` is
  ported with the same vectors, for the stores of an application.
* **The network cache.** A mirror rewrites a tensor entry whole, coalesced
  (`network-cache-interceptor.md`, "Tensor properties"). An adapter with an ordered key space
  (IndexedDB, SQLite) can keep a mirrored tensor in this form, with the entry holding the manifest
  and its cursor in the place of the age.

## Compatibility

* A value stored as one binary stays readable, and is rewritten in chunks only when the property is
  next given a whole value at or above the threshold.
* A store of an earlier release does not know the `tensor` field and would load the property as
  missing. Going back to it needs the chunked tensors to be written whole first:
  `MongoDBStore.InlineTensors()` does that for tensors that fit a document and reports those that
  do not.
* Nothing on the wire and nothing in a type definition changes.

## Implementation notes

* `TensorFlushQueue` keeps one pending write per property; it gains the dirty set, as a bitmap over
  chunk numbers. A region that touches more than half of the chunks is not a reason to change
  anything: the flush writes those chunks.
* The lock order stays as it is: `ModifyRegion` arrives inside the journal lock and takes the
  queue's lock; the flush takes the journal lock through `ReadProperty` only to copy.
* The memory a flush needs is the dirty chunks, not the tensor.
* Inserts of one flush go out as one unordered bulk write. An insert that finds its `_id` taken
  is a chunk a stopped process left under the same sequence; the flush replaces it.
* The tests replace the methods that touch the collection, as `MongoDBStore.WriteValue` is
  replaced today, by an in-memory key space that can be told to stop after any operation. The
  operations themselves have to be run against a MongoDB server, which the current store tests
  have not been.

## Conformance

The form is shared, so its arithmetic has vectors: `tensor-v1.json` gains `chunks`, with a shape,
an element type and a chunk size, the chunk count, and for a list of regions the chunk numbers each
touches.

Tests of the store:

* a region writes the chunks it touches and no others;
* many regions inside one interval are one flush;
* stopping after every single operation of a flush and of a whole-value write, then loading: the
  tensor is the one of the stored age, every time;
* a whole value that races with a flush wins, and the flush's chunks are gone after a collect;
* a tensor crossing the threshold in both directions;
* a tensor of 64 MiB in a store whose documents hold 16 MiB;
* a tensor stored in the current form loads, and is chunked at its next whole write.

## Open questions

1. **Tiles.** Chunks that are tiles of the shape serve regions that are narrow in the first
   dimension. They need a tile shape per tensor and make every region a set of partial tiles.
   Worth it only with a workload that shows the column case.
2. **Checksums.** A hash per chunk in the manifest would detect a damaged chunk and would make the
   manifest grow with the tensor: 16 KiB per GiB at 256 KiB chunks with a 4-byte hash, and eight
   times that with SHA-256. A hash in the chunk document itself detects damage of the data and not
   a missing chunk.
3. **Transactions.** On a replica set the flush could be one transaction and the sequence would
   not be needed. The design above works on a standalone server too, and a transaction of many
   megabytes has limits of its own.
4. **Reading in part.** With `tensor-large.md` a node could serve `GetPropertyRegion` from the
   store without holding the tensor in memory. That needs a resource whose property is not a
   `Tensor<T>` but a handle, which is a change to the node API and not to the store.
