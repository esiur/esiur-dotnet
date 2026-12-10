# Serving models

Status: implemented. `Esiur.Serving` in esiur-dotnet and `esiur.serving` in esiur-python;
`Busy` in all four libraries; TypeScript and Go clients tested against both nodes. The owner
accepted all six decisions on 2026-12-10. Step 2 of workstream I of `ml-roadmap.md`. What the two
libraries settled that this design left open is in "As built". Brought up to date on 2026-12-10 with what `main` has since
gained: the cancel of any call (`call-deadline.md`, "Cancel"), which took exception code 51, and
the bound of the process on argument loads (`tensor-arguments.md`).

No wire change. A library for esiur-dotnet (`Esiur.Serving`) and one for esiur-python
(`esiur.serving`), the two places models run. Any client in any library can call a function it
serves. One exception code is added to all four libraries ("Core changes").

Names below are written in .NET style; Python uses `snake_case`.

## Decisions for the owner

1. **A busy node answers with a new exception code, `Busy` = 52.** A caller has to tell "try
   again, or elsewhere" from "the model failed". `RateLimitExceeded` (41) says that this caller
   sends too much, which is another thing, and a relay or a balancer should treat the two
   differently. A peer that does not know the code keeps it as its number. 51 is `Cancelled`.
   Recommended: yes.
2. **An error a function raises keeps its code.** A `Busy` raised inside a function has to reach
   the caller as 52. .NET already sends the code of an `AsyncException`, but with the node's stack
   trace in the message, which is wasteful exactly when the node is overloaded. Python sends every
   error as `RuntimeException` (0). Recommended: in both, an `AsyncException` a function raises
   itself (in .NET, one with no inner exception, since `AsyncReply` wraps every failure in one) is
   answered as an Execution error with its own code and its message alone. This changes what
   existing callers see: for such an error, the trace no longer arrives from .NET, and the code
   is no longer 0 from Python. `ExceptionLevel` still hides the code or the message where the node
   says so. Go passes such a code on already; TypeScript does not, and is left as it is. Both
   libraries were read again on 2026-12-10, after the deadline and cancel work, and answer as
   described here.
3. **No added delay by default.** A batch starts as soon as the model is free, with whatever is
   waiting. Under load calls gather while the previous batch runs, so batches form by themselves;
   with no load a call waits for nothing. `MaximumDelay` makes a free model wait a little for more
   calls, which helps when calls come slowly and the model gains much from a batch. Recommended:
   default 0, and the node's author sets it.
4. **Under pressure the least important call is refused.** When the queue is full and a call
   arrives with a higher priority than one that is waiting, the newest waiting call of the lowest
   priority is answered `Busy` and the new one takes its place. Otherwise the new call is refused.
   Refusing only the new call is simpler, but then priorities stop working when they matter most.
   Recommended: as written.
5. **Priorities are strict.** A waiting call of a higher priority always goes first, so a steady
   stream of `High` calls can hold back `Low` ones until their deadlines pass. The alternative is
   to raise the priority of a call as it waits, which makes the order hard to predict.
   Recommended: strict, with three levels.
6. **Python learns which call it is serving.** `esiur.net.current_call()` gives the function its
   connection and the time left of its deadline, as `InvocationContext` does in .NET. The batcher
   does not need it, but a function needs the connection to choose a priority by caller, and the
   time left to pass a deadline on. Python still has no such function.
   Recommended: yes.

## Why

A model runs 32 inputs at once in little more time than one, and a node today runs one call at a
time. Each .NET or Python service that hosts a model writes the same queue by hand, and has to get
the same hard parts right: a call whose caller has gone should not reach the model, a burst should
not fill the memory, and the model must not stop the node from answering anything else.

What exists:

* Functions may be asynchronous in both libraries, so a call can wait in a queue without holding
  its connection. A synchronous function in .NET runs on the thread that reads the connection; in
  Python it holds the event loop, and with it every connection of the node.
* A deadline reaches the function, and so does a caller's cancel (`call-deadline.md`): a token in
  .NET, cancellation of its task in Python. A .NET function is not told which of the two it was.
* Arguments have been loaded and checked against their declared shapes before the function runs,
  and results are checked before they are sent.
* Rate policies limit what one connection asks of one member (.NET). They know nothing of how busy
  the model is.

## Goals and non-goals

Goals: batch calls to a function; bound what waits; order it; drop what nobody waits for; keep the
model off the threads that serve connections; show the load as a resource.

Non-goals:

* **Streams, and continuous batching of generated tokens.** A language model that adds and removes
  sequences at each step needs a scheduler of its own, and Python has no streams yet.
* **Loading models, devices, versions, or replicas.** The library runs a function it is given.
* **Balancing between nodes.** The status resource is what a balancer would read.
* **TypeScript and Go nodes.** They can call a served function, read its status and tell `Busy`.

## Overview

```
call -> function -> Batcher.RunAsync -> queue -> batch -> model
                          ^                                 |
                          +--------- one result each -------+
```

The function keeps its ordinary declaration. Its body hands the arguments to a batcher and waits.
`RunAsync` never throws as it is called: a refusal, like any failure, is in the task it returns.

```csharp
[Resource]
public partial class Model
{
    readonly Batcher<Tensor<float>, Tensor<float>> batcher;

    public ServingStatus Status => batcher.Status;

    public Model() => batcher = Batcher.ForTensors<float, float>(
        (batch, cancellation) => session.Run(batch),          // [n, 3, 224, 224] -> [n, 1000]
        new BatcherOptions { MaximumBatchSize = 32, QueueLimit = 256 });

    [Export("classify")]
    [return: TensorShape(-1, 1000)]
    public Task<Tensor<float>> Classify(
        [TensorShape(-1, 3, 224, 224)] Tensor<float> images, InvocationContext context)
        => batcher.RunAsync(images, context);
}
```

```python
class Model(Resource):
    def __init__(self, session) -> None:
        self.batcher = Batcher.for_tensors(session.run, maximum_batch_size=32, queue_limit=256)

    @function(t.tensor(t.f32, (None, 1000)), [t.tensor(t.f32, (None, 3, 224, 224))])
    async def classify(self, images):
        return await self.batcher.run(images)
```

A caller that sends one image as `[1, 3, 224, 224]` gets `[1, 1000]`, whatever ran beside it.

## The batcher

### Two forms

* **`Batcher<TInput, TResult>`** takes a list of inputs and returns a list of results, in order and
  of the same length. It suits inputs of any kind: a record of three tensors, a string.
* **`ForTensors`** joins the inputs along dimension 0, calls the model once with the joined tensor,
  and cuts the result at the same rows. It is the form above, written over the first one.

The joining and cutting are public, for a model with several inputs:

| Helper | Does |
|---|---|
| `TensorBatch.Join(tensors)` | one tensor of all the rows; the inputs agree on every size but the first |
| `TensorBatch.Split(tensor, rows)` | one tensor per call; its first size has to be the sum of `rows` |
| `TensorBatch.Pad(tensors, value)` | sequences `[n]` of different length as one tensor `[calls, longest]`, and a `Bool` mask of the same shape, true where there is a value |
| `TensorBatch.ToRagged(tensors)` | the same as one ragged value (`tensor-ragged.md`) |

`Split` copies, so that a result which is leased (`tensor-arguments.md`) does not keep the rows of
every other caller alive.

### Options

| Option | Default | Meaning |
|---|---|---|
| `MaximumBatchSize` | 32 | rows in one batch. A single call with more rows runs alone. |
| `MaximumDelay` | 0 | how long a free model waits for a batch to fill, counted from the oldest waiting call |
| `QueueLimit` | 256 | calls that may wait. Those in a running batch are not counted. |
| `Concurrency` | 1 | batches that may run at once |
| `Size` | 1 per call; rows, for tensors | how many rows an input counts for |
| `Key` | none; element type and trailing sizes, for tensors | inputs run together only if their keys are equal |

`QueueLimit` bounds calls, not bytes. The arguments of a call that are not leased share one packet
(`MaximumPacketSize`, 8 MiB by default). The leased ones are bounded together twice, by
`MaximumArgumentLoad` of the connection and by `MaximumArgumentLoad` of the process (1 GiB by
default, all connections), and a waiting call keeps its share of both. So a full queue of large
inputs on one connection holds back the calls of every other connection of the node, to this
batcher or not. A node whose inputs are large should lower the limit. A call that waits for admission behind others, for longer than
`LeaseStallTimeout` (30 s), fails with `Timeout`, so a queue should not take that long to empty.

### Forming a batch

The waiting calls of one key are **ready** when they add up to `MaximumBatchSize` rows, or when the
oldest of them has waited `MaximumDelay`. A batch starts when fewer than `Concurrency` are running
and some key is ready:

1. Of the first call of each ready key (the oldest of the highest priority waiting under that key),
   the one of the highest priority, then the oldest, is chosen. It fixes the key.
2. Waiting calls of that key are added, highest priority first and oldest first within one, while
   they fit. A call that does not fit is skipped, and smaller ones after it may still be added.
3. Calls that were cancelled are not in the queue any more, so they are never chosen.

The chosen call is always in the batch. A call that is skipped becomes the oldest of its priority
in time, so within one priority no call is passed over for ever.

`Size` and `Key` are called once, as a call enters the queue. If one throws, or a tensor given to
`ForTensors` has no dimension to join along, that call fails and no other.

### Where the model runs

* **.NET.** A synchronous model runs on a thread of the pool, not on the thread that reads the
  connection. An asynchronous one is awaited.
* **Python.** A plain function runs on a thread of the batcher's own pool, of `Concurrency`
  threads, so the event loop keeps serving. NumPy, PyTorch and ONNX Runtime release the
  interpreter lock while they compute; a model written in pure Python does not, and belongs in
  another process. An `async` function runs on the event loop; it is recognized
  as one, a method included, and `is_async=True` says so for one that is not.

### Priority

```csharp
batcher.RunAsync(images, context, Priority.High)
```

`Low`, `Normal` (the default) and `High`. The function decides: by the identity of the caller, by
one of its own arguments, or by which function was called. No caller can raise its own priority
unless the node's author gives it an argument that does.

### When the queue is full

The call that is refused ("Decisions", 4) fails with an Execution error, code `Busy` (52), "The
queue is full: 256 calls are waiting." Its arguments were already received, so this protects the
model and the memory of the queue, not the network. A rate policy, which refuses before arguments
are loaded, does that.

### Failures

* The model throws: every call of the batch fails with that error.
* The model returns the wrong number of results, or a tensor with the wrong first size: every call
  fails with a message that says what was expected.
* A result breaks the function's declaration: only that call fails, as for any function.

Calls of a failed batch are not run again by themselves, since the model may have done its work.

### Stopping

`CloseAsync` refuses new calls with `Busy` ("The service is stopping.") and lets those waiting and
running finish, up to a time limit; then it cancels them.

## Cancellation

A call ends early when its deadline passes, its caller cancels it, or its connection closes. The
node has answered a call that ended by its deadline (`DeadlineExceeded`) or by a cancel
(`Cancelled`) before the batcher hears of it, so the batcher answers nothing for it.

| | While it waits | While its batch runs |
|---|---|---|
| The call | leaves the queue at once and never reaches the model | its result is dropped |
| The batch | | goes on, unless every one of its calls has ended; then its cancellation is signalled |

A batch is work that calls share, so one call does not cut it short (`call-deadline.md`, "Node",
step 7). The model is signalled by a `CancellationToken` in .NET. In Python the task of an
asynchronous model is cancelled; a thread cannot be stopped from outside, so a plain model asks
`esiur.serving.batch_cancelled()` between its steps, or runs to its end.

* **.NET.** `RunAsync(input, context)` watches the token of the call, which fires at its deadline
  and at a cancel alike, and the closing of its connection; a null `context` is an error. The token of a plain call does not fire when the
  connection closes, and that stays so; the batcher listens for the close itself, to `OnClose` and
  to `OnDestroy`, since the connection of a server's caller raises only the second. It looks at
  `IsConnected` after it has subscribed, and again as it forms a batch.
  `RunAsync(input, cancellationToken)` is for code that is not serving a call.
* **Python.** All three cancel the task of the function already, so `run` needs nothing. `run`
  shields the batch from the cancellation of one of its calls.

`TerminateExecution` cancels a served call as it cancels any other (`call-deadline.md`,
"Cancel"), so a caller that gives up takes its call out of the queue without waiting for a
deadline. A Python caller's local timeout (`asyncio.wait_for`) does so too. Streams are not served
here.

The function returns as soon as its call ends, and with it goes the call's share of
`MaximumArgumentLoad`, while a running batch may still hold its tensors. The overshoot is at most
the batches that are running. An argument taken as a `TensorLease` has to be loaded before it is
given to the batcher.

## Status

`batcher.Status` is a resource, `ServingStatus`. Each library has its own, with the same members.
The node's author decides whether peers see it, by putting it in
the warehouse:

```csharp
await warehouse.Put("sys/model/status", model.Status);
```

| Property | Type | Meaning |
|---|---|---|
| `queueDepth` | `Int32` | calls waiting |
| `queueLimit` | `Int32` | the option |
| `running` | `Int32` | calls in running batches |
| `completed` | `UInt64` | calls that got a result, since the start |
| `failed` | `UInt64` | calls whose batch failed |
| `refused` | `UInt64` | calls answered `Busy` |
| `cancelled` | `UInt64` | calls that ended before their result: by a deadline, a cancel or a closed connection |
| `latencyP50`, `latencyP95`, `latencyP99` | `Float64` | milliseconds from entering the queue to the result, over the last 1,024 completed calls; 0 before the first |
| `batchSize` | `Float64` | mean rows per batch, over the last 128 batches; 0 before the first |

All are read-only, with these names in both libraries. In .NET they have no setter: a node there
lets a peer write any property that has one, also a private one or one marked read-only. `CloseAsync`
stops the timer and leaves the last values. A property is set at most every 500 ms
(`StatusInterval`), and only when it has changed, so a busy node does not flood its subscribers. A
load balancer that needs a fresher view should watch what its own calls are answered.

Watching the load tells a peer how busy the node is and how fast its model runs. The usual
permissions managers decide who may attach.

## Core changes

| Change | Libraries |
|---|---|
| `ExceptionCode.Busy` = 52 | all four |
| an `AsyncException` a function raises is answered with its code and message (decision 2) | .NET, Python |
| `current_call()` (decision 6) | Python |

## Packaging

* **.NET.** `Libraries/Esiur.Serving`, a package for `net8.0` and `net10.0`. It references the core
  as an analyzer too, as the examples do, so that `[Resource]` is generated. The core stays on
  `netstandard2.0` and gains no dependency.
* **Python.** `esiur.serving` in the `esiur` package, with no dependency. NumPy arrays are used
  where the caller's mapping gives them, and `Tensor` otherwise.

## Compatibility

Callers see an ordinary function. One that does not know `Busy` sees an Execution error with code
52. Moving a function behind a batcher, or back, changes nothing in its definition: an
`InvocationContext` parameter is not part of it.

## Tests

With a clock the tests control, in each library (the .NET test project sees the core's internals,
which it needs to make an `InvocationContext`):

* a batch starts at the size, at the delay, and at once when the delay is 0;
* priorities, keys, a call that does not fit, and a call with more rows than a batch;
* a full queue: the new call refused, and a waiting one of lower priority refused instead;
* a deadline, a caller's cancel and a closed connection while waiting (the model never sees the
  call) and while running (the other calls get their results); the signal when every call has ended;
* a model that throws, or returns too few results;
* joining and cutting every element type, and empty tensors;
* the status, and how often it changes;
* stopping, with calls waiting and running.

Across languages: TypeScript and Go clients call a .NET and a Python node, read the status, and
get `Busy`.

Measured, with a model that takes 5 ms and 0.05 ms per row, and 64 callers: throughput with the
batcher and without it. **Target:** at least 8 times as many calls a second, and at most 0.1 ms
added to a call on a node that is otherwise idle.

## As built

What the design left open, and how the two libraries settled it. Python was matched to .NET where
they first differed.

**Messages.** All reach a caller as Execution errors.

| Case | Text |
|---|---|
| Queue full (`Busy`) | "The queue is full: {limit} calls are waiting." The number is the limit, also when it is 1. A waiting call that is displaced gets the same text. |
| Stopping (`Busy`) | "The service is stopping." |
| Wrong number of results | "The model returned {n} results; {m} were expected.", or "The model returned no results; {m} were expected." |
| Wrong tensor | "The model returned {n} rows; {m} were expected.", "The model returned a tensor of rank 0; {m} rows were expected.", "The model returned no tensor; {m} rows were expected." |
| Negative size | "The size of an input cannot be negative: {s}." |

A model failure is not an `AsyncException` of the function, so each node answers it as it answers
any other error: .NET with its source and trace around the text, Python as `TypeName: text`.

**Calls.**

* A call that ended (deadline, cancel, closed connection) gives a cancelled task in .NET and
  `asyncio.CancelledError` in Python; the node has already answered it.
* A call that is cancelled as it enters counts in `cancelled` and never waits. Python can tell
  from 3.11 on.
* A failure of `Size` or `Key`, a negative size, and an input that is no tensor or has rank 0 fail
  that call only, are counted in no counter, and are reported before a closing batcher's refusal.
* For tensors, a `Key` of the author is combined with the key of the tensor (element type and
  trailing sizes); a `Size` of the author replaces the rows.
* A batch of one call is given to the model, and its result returned, without a copy. `Split`
  copies. Inputs of rank 1 are allowed.
* `Join` of no tensors is an error. `Pad` and `ToRagged` take sequences of rank 1 only; of none
  they give `[0, 0]` and an empty ragged value. Python needs the element type for that, in
  `element=`, Float32 by default.
* Options are checked when the batcher is made: `MaximumBatchSize`, `QueueLimit` and `Concurrency`
  at least 1, `MaximumDelay` at least 0, `StatusInterval` above 0.

**Status.**

* `running` counts the calls of running batches until the batch ends, those that ended early too.
* `batchSize` is counted as a batch starts, failed batches included.
* Latency runs from entering the queue to the return of the model. Percentiles are nearest-rank.
* `refused` counts the batcher's own refusals, those at the time limit of a close too. A model
  that raises `Busy` itself counts as `failed`.
* Nothing is published after a close, so refusals that follow it are not seen by a peer.
* The type is `Esiur.Serving.ServingStatus` in .NET and `ServingStatus` in Python.

**Stopping.** `CloseAsync(timeLimit)` in .NET, where the limit is required and may be infinite;
`close(timeout=None)` in Python, in seconds. At the limit every call still waiting or running is
answered `Busy`, the batches are signalled, and the close returns without waiting for the models. A
negative limit is an error. A second close waits for the first.

**Decision 2.** .NET applies it where a function fails (a call, a stream, a pulled stream), not to
parse errors. Python cannot tell an `AsyncException` a function raised from one that came out of a
call it made to another peer, so both keep their code. The answer is an Execution error whatever
the type of the exception.

**Python names.** `Batcher(model, *, maximum_batch_size, maximum_delay, queue_limit, concurrency,
size, key, status_interval, is_async, clock)`, times in seconds; `Batcher.for_tensors`;
`await batcher.run(input, priority)`; the functions `join`, `split`, `pad` and `to_ragged` of the
module `esiur.serving.tensor_batch`; `batch_cancelled()`. `esiur.net.current_call()` returns
`None` outside a served call, and inside the model of a batcher; its `time_left` is in seconds.

**Where the two differ, both within this design.**

| | .NET | Python |
|---|---|---|
| A batch starts | inside the call that completes it | on the next turn of the event loop, so calls of one turn run together |
| The status is set | by a timer every `StatusInterval`, from construction | at the first change at once, then no sooner than the interval |
| An asynchronous model is cancelled | its token is signalled; its place is kept until it returns | its task is cancelled; its place is free when the task stops |
| A refused write to the status | Execution `SetPropertyDenied` (28) where no manager allows writes; the property has no setter | Management `ReadOnlyProperty` (29) |
| Texts of `Join`, `Split`, `Pad`, `ToRagged` errors and of a bad priority | their own | their own |

**Measured** (one run each, 2026-12-10, a model of 5 ms and 0.05 ms per row, 64 callers).

| | .NET | Python |
|---|---|---|
| Calls a second, without and with the batcher | 198 and 4821: 24.4 times | 183 and 4156: 22.7 times; over 8 TCP connections 177 and 3465: 19.6 times |
| Added to an idle call | 0.033 ms | 0.003 ms in process, 0.065 ms connected (0.105 ms in a first run) |

.NET: `dotnet run -c Release --project Tests/Serialization/Serving`. Python:
`tools/bench_serving.py`.

**Tested across languages.** TypeScript and Go clients against the `sys/serving` resource of the
C# interop node (`interop/serving.test.ts` in esiur-ts, `ep/serving_interop_test.go` in esiur-go);
Go and TypeScript clients against `tools/serving_node.py` of esiur-python (Go as above, with
`ESIUR_PYTHON_SERVING` set to the interpreter and the script; TypeScript from
`tests/test_interop_ts_client.py`). Priorities are tested against .NET only. Not tested: a
`TensorLease` argument given to a batcher, and a .NET or Python client of the other's node.

Found on the way and left as it is: a TypeScript client keeps the value of a property write the
node refused; and the interop suite of esiur-ts is near the 120 connection attempts a minute a
.NET node allows one address, so its serving tests share one connection.

## Open questions

Not needed to start; none is blocked by what is above.

1. **A limit per connection**, so that one caller cannot fill the queue. A rate policy covers the
   worst of it in .NET; Python has none.
2. **Running the calls of a failed batch again, one by one**, so that one bad input does not fail
   its neighbours. It doubles the cost of a failure and needs a model that may run twice.
3. **Refusing a call whose deadline cannot be met**, from the length of the queue and the usual
   time of a batch.
4. **Functions that stream**, once Python has streams.
