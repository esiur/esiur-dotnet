# Compressed regions and sparse tensors

Status: decided on 2026-12-09: not part of 4.0.0. Workstream F of `ml-roadmap.md`. The measurements
below are the gate that workstream sets, and "Wire" is the design for when it is built.

## Decisions

All three are accepted as recommended.

1. **Compression: after 4.0.** It is not built for 4.0.0. It passes the gate only for
   data that is mostly zeros or repetition, two of the three kinds that pass have a cheaper form
   already, and, unlike the rest of phase 2, adding it later breaks nothing ("Compatibility").
2. **Sparse values (question 1 of the roadmap): neither a TRU nor a well-known record.**
   An application declares a record with the indices and the values. The caveat is
   under "Sparse tensors": a well-known record added after 4.0 cannot be read by a 4.0 peer.
3. **zstd (question 3 of the roadmap): no.** It saves only the one case that deflate leaves on the
   line.

## Measurements

The case is a load in chunks of 1 MiB, the default `TensorChunkSize`. The gate is a gain of 2x on a
100 Mbit link. The gain is the time to send a chunk as it is, divided by the time to compress it,
send it and decompress it one after the other, so it is the least a load would see; chunks in
flight overlap these stages. `relu` at 2.3x becomes 2.6x when they do.

.NET 10, raw deflate at its fastest level, 4 MiB per case, i7-14700K. Two runs agree within 4 % on
the gains at 100 Mbit.

| Case | Size | Compress | Decompress | 100 Mbit | 1 Gbit | Gate |
|---|---:|---:|---:|---:|---:|---|
| Attention mask, `Bool`, causal and padded | 2.0 % | 4,963 MB/s | 12,063 MB/s | 42.9x | 18.1x | passes |
| The same mask as `Float32` 0 and -inf | 1.3 % | 6,036 MB/s | 6,885 MB/s | 58.0x | 19.2x | passes |
| Gradient of an embedding, 7.3 % of rows | 8.6 % | 2,026 MB/s | 4,277 MB/s | 10.5x | 5.7x | passes |
| ReLU activation, `Float32`, 27 % nonzero | 38.5 % | 372 MB/s | 723 MB/s | 2.3x | 1.1x | passes |
| ReLU activation, `BFloat16` | 44.8 % | 348 MB/s | 562 MB/s | 1.98x | 0.97x | on the line |
| Weights, `BFloat16` | 104.7 % | 139 MB/s | 501 MB/s | 0.86x | 0.46x | fails |
| Weights, `Float32` | 105.6 % | 142 MB/s | 518 MB/s | 0.86x | 0.46x | fails |
| Weights, `Int8` | 106.2 % | 139 MB/s | 513 MB/s | 0.85x | 0.45x | fails |
| Gradient of a dense layer | 105.6 % | 143 MB/s | 514 MB/s | 0.86x | 0.46x | fails |

The other libraries agree on which cases pass. At its fastest level deflate gains 2.2x to 2.3x on
both ReLU cases in Node 22 and Go, and 0.86x to 1.00x on weights.

* **A byte shuffle does not pay.** It makes weights 85 % to 96 % of their size, at most 1.05x, and
  costs the sparse cases: ReLU falls from 2.3x to 1.6x.
* **zstd does not pay.** At level 1, after a shuffle, weights and dense gradients gain 1.07x to
  1.36x, which still fails. The one case it moves over the line is the `BFloat16` activation, from
  1.98x to 2.35x. It was measured in Python (3.14, `compression.zstd`).
* **A higher level of deflate** shrinks ReLU to 32 % and takes as much longer: 2.2x.

What passes matters less than the table suggests:

* A mask that is a function of lengths is sent as the lengths. A `Ragged` batch
  (`tensor-ragged.md`) needs no mask.
* An embedding's gradient sent as its nonzero rows and their indices is 7.3 % of the tensor. That
  is the size deflate reaches, with no codec and no tensor of zeros at either end.
* ReLU activations have no such form. They gain 2x at 100 Mbit and close to nothing at 1 Gbit.

Limits of the measurement: the data comes from one small network trained for the purpose
(`Tests/Serialization/Tensor/compression_data.py`), not from a published model, and a longer or
larger training run would change how sparse the activations are. Many current models use
activations that are never exactly zero, which puts them with the weights.

    python Tests/Serialization/Tensor/compression_data.py <data> <text folder>...
    dotnet run -c Release --project Tests/Serialization/Tensor -- compression <data>

## Wire

What decision 1 would build, now or later. It applies to the reply of `GetPropertyRegion`
(`tensor-large.md`) and of `GetLeaseRegion` (`tensor-arguments.md`), which share their shape.
Inline tensors, notifications (one packet is shared by many connections) and stores stay as they
are.

| Message | Today | With a codec |
|---|---|---|
| `GetPropertyRegion` | `[ResourceId, Index, Offset, Size]` | `[ResourceId, Index, Offset, Size, Codecs]` |
| `GetLeaseRegion` | `[LeaseId, Offset, Size]` | `[LeaseId, Offset, Size, Codecs]` |
| reply | `[Age, Value]` | `[Age, Value, Codec]` |

* `Codecs` (unsigned) is the set the reader accepts: bit 0 is deflate, and a bit the node does not
  know is ignored. A reader that accepts none leaves the item out.
* `Codec` (unsigned) is the one used: 0 for none, 1 for deflate. Codec *n* is bit *n* - 1. It is
  left out when it is 0, so a reply that is not compressed has the bytes it has today.
* With deflate, `Value` is a `RawData`: a raw deflate stream (RFC 1951) of the complete tensor TDU
  that `Value` would otherwise be. The element type and the shape are therefore checked by the
  code that checks them today.
* A node compresses only for a reader that asked, and only when it gains. It tries the first
  64 KiB of a region, sends the region as it is unless they shrink to three quarters, and does not
  ask about a region smaller than that.

### Reading

* A `Codec` the reader did not ask for, a `Value` that is not `RawData` beside `Codec` 1, and a
  stream that is malformed, ends early, yields bytes past its TDU or is followed by others fail the
  read with `ParseError`. The connection stays open.
* **The size is bounded before anything is decompressed.** The reader knows the region it asked
  for, so it stops at that many element bytes plus 64, the same allowance for the header and the
  descriptor that region replies use today. `MaximumAllocationSize` applies to that bound.
* A property read keeps its order. The reply takes its place in the connection's queue when it
  arrives, not when it is decompressed, since `DecompressionStream` in a browser is asynchronous.
  A browser client may also simply send no `Codecs`.

### Encryption

The length of a compressed chunk says something about its content. On an encrypted session, someone
who can write part of a tensor and watch the traffic can learn about the rest of the same chunk
from its length. A node therefore compresses on an encrypted session only if the application turned
it on.

## Compatibility

Nothing has to be reserved for 4.0. The new items are the last of their message, and
`protocol-compatibility.md` has every reader ignore items it does not know. The readers of both
requests in all four libraries were checked: each requires a minimum number of items.

| Reader | Node | Result |
|---|---|---|
| asks | 4.0 | the node ignores `Codecs` and answers as today |
| 4.0 | compresses | the node was not asked, and answers as today |
| asks | compresses | compressed |

No feature number is needed, so feature 6 stays free. This replaces the advice of the roadmap to
reserve the fields if nothing passed the gate.

## Sparse tensors

Coordinates with a `UInt32` index per value are larger than deflate in every case measured: 14.5 %
against 8.6 % for the embedding's gradient, and 54 % against 38.5 % for a `Float32` activation. What
a sparse form does save is the dense tensor in memory, and that calls for a form that fits the
data: rows, coordinates or blocks. A record an application declares does this today, its tensors are
leased, and either field can be any of the forms:

    [Export] public record RowGradient(Tensor<uint> Rows, Tensor<float> Values, ulong Count);

A library-neutral record, `Esiur.SparseTensor`, is worth having when two parties that share no
contract exchange sparse tensors. Nothing in hand does. Waiting has a cost: the id would be one of
the reserved well-known ids, which a peer without it refuses, so after 4.0 it needs a feature
number. The TRU `0x4B` stays reserved.

## Conformance

If it is built, `tensor-v1.json` gains the two requests with `Codecs`, replies with each `Codec`,
and the refusals under "Reading". Deflate streams differ between libraries, so a vector pins what a
stream decompresses to and never the bytes a library composes.
