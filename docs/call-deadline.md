# Call deadlines

Status: implemented in all four libraries. Step 3 of workstream I of `ml-roadmap.md`. A wire
addition, and part of the baseline of protocol version 2.

## Decisions

1. **A duration in milliseconds, counted from the arrival of the request.** An absolute time would
   need synchronized clocks, which Esiur does not have. See "Choice of form".
2. **After `Leases`, the last item of a call request.** The alternative, a place before
   `Arguments`, breaks every reader; the last place breaks none, so the deadline does
   not have to hold 4.0.0.
3. **A new exception code, 50 `DeadlineExceeded`.** `Timeout` (37) already reaches a caller for a
   lease that stalled.
4. **For a stream, the deadline covers the whole stream**, not the time to its first item.
5. **The node answers at the deadline whether or not the function can be stopped.** A function that
   ignores cancellation runs on, and its result is dropped.
6. **When.** Now, in all four libraries: the serving library of step 2 needs it, and it is small.

The owner accepted all six on 2026-12-09.

## Why

A caller that gives up tells the node nothing unless the call had leased arguments. The node then
runs work nobody waits for, and under load that is the worst moment to do it: the calls that have
waited longest are run first and dropped last. A deadline lets the node drop a call before it runs
it and stop it while it runs.

## Goals and non-goals

Goals:

* A call whose deadline passed while it waited is never run.
* A running function that can be cancelled is told.
* The caller gets one error, from its own clock or from the node.

Non-goals:

* Cancelling a call that has no deadline, or before its deadline. `TerminateExecution` on a call
  that is not a stream stays `NotAllowed`.
* Cancelling the calls of a closed connection. What each library does then stays as it is ("A
  closed connection").
* Deadlines on other requests.
* Priorities. They belong to step 2.

## Wire

| Request | Code | Items |
|---|---|---|
| `InvokeFunction` | `0x0` | `ResourceId`, `Index`, `Arguments`, `Leases`, `Deadline` |
| `ProcedureCall` | `0x19` | `Name`, `Arguments`, `Leases`, `Deadline` |
| `StaticCall` | `0x1A` | `TypeId`, `Index`, `Arguments`, `Leases`, `Deadline` |

`Deadline` is an integer from 0 to 2,147,483,647, the milliseconds left when the request was
composed, sent in the fewest bytes and read at any width. It is left out when the call has no
deadline, so such a call has the bytes it has today. `Null` is read as no deadline. Any other value
is answered `ParseError`: "The deadline must be an integer from 0 to 2147483647." The upper bound is
the longest timer JavaScript has, about 24 days.

| Code | Name | Type | Message |
|---|---|---|---|
| 50 | `DeadlineExceeded` | Management | "The deadline of 250 ms passed." |

The number in the message is the `Deadline` the request carried.

A call request that breaks several rules is answered for the first of them in this order: `Leases`,
`Deadline`, the arguments. A .NET node looks up the target and asks the managers before it reports
either of the first two, so it can answer with an error of the target instead.

## Choice of form

**A duration.** Both clocks run from their own event: the caller's from sending, the node's from
arrival. The node's deadline is therefore later than the caller's by the time in transit, which is
the safe direction: a node never drops a call its caller is still waiting for. The cost is that
time in transit is not seen. A request that spent a minute in a send queue arrives with the
deadline it left with, and a node runs it for nobody.

**An absolute time** would see that minute, and would be wrong by the difference of the two clocks.
A difference above the deadline makes every call fail. `KeepAlive` carries a UTC time, but no
library sends it on a timer, so there is nothing to estimate the difference from.

**The last item.** One reason speaks for a place before `Arguments`: a node reads the deadline
before it parses them. The request is one packet, so it has wholly arrived by
then, and parsing it is bounded by the packet limit. Only .NET reads the target first; the other
three decode the whole request at once.

## Semantics

Both sides judge lateness by a monotonic clock, not by whether a timer has fired. A timer can be
late, behind a function that holds its thread or its event loop, and a result that is ready after
the deadline is late all the same.

### Caller

1. The clock starts at the API call. The request carries the deadline `D` in whole milliseconds,
   less the time spent before it is composed on loading handles of another connection. A `D` of 0
   or less fails the call with "The deadline of 0 ms passed." and sends nothing. A `D` above the
   bound fails it with the text of the `ParseError` above and sends nothing. Go differs in both: a
   `ctx` that has ended fails the call with `ctx.Err()`, and a deadline above the bound is not sent.
2. When the deadline passes before the ending reply, the caller gives up ("Caller", step 3, in
   `tensor-arguments.md`): the call fails with `DeadlineExceeded` and its argument leases end.
3. Loading a leased result counts. The timer stops when the call resolves.
4. `DeadlineExceeded` does not say whether the function ran. A caller that retries needs a function
   that can run twice.

### Node

1. The deadline is counted from when the request is read off the connection. Everything after that
   counts: the wait of a rate policy, admission, loading leased arguments. A `Deadline` of 0 has
   passed on arrival: it is answered before the target is looked up and the managers are asked.
2. Immediately before it runs the function, the node checks the deadline. If it has passed, the
   function is not run.
3. At the deadline the call is **ended**: the node answers `DeadlineExceeded`, stops reading
   argument leases, and signals cancellation to the function. The reads in flight of the call's
   argument handles fail with `TransferFailed`, and so does a read started later. What a handle has
   loaded stays readable.
4. The call is answered once. Whichever comes first, the result or the deadline, is the answer. A
   result that comes after is dropped; it is not composed, and no lease is taken for it. Nothing
   follows the ending reply: no item, progress or warning. A function that blocks past the
   deadline is answered `DeadlineExceeded` when it returns, if the timer could not fire before.
5. The call gives back its admission and its argument handles when the function returns, not at the
   deadline, since a function that runs on may still use the tensors. A stream gives them back at
   the deadline, where it ends.
6. A result lease lives by its idle timeout. The deadline of the call that made it has no effect.
7. Cancelling one call does not cut work that calls share. An attach, a detach or a subscription
   that a function started runs to its end: only the wait of the function ends. Cutting it would
   fail the other calls that wait for it, and leave what this side knows of the peer's state
   wrong. The rule binds Python and Go, where cancelling a call cancels what it waits for.

How a function is told:

| Library | Signal | Time left |
|---|---|---|
| .NET | `InvocationContext.CancellationToken` | `InvocationContext.TimeLeft` (`TimeSpan?`) |
| TypeScript | `InvocationContext.signal` (`AbortSignal`) | `InvocationContext.timeLeft` (milliseconds, or `undefined`) |
| Python | the task of an `async` function is cancelled | no API |
| Go | `ctx` ends with `context.DeadlineExceeded` | the deadline of `ctx` |

* **.NET.** A function that declares an `InvocationContext` as its last parameter gets it.
* **TypeScript.** `@Export(type, args, { context: true })` gives the function an
  `InvocationContext` as one more argument, after the declared ones. The arguments have to be
  declared, `[]` for none, or the decorator throws. The option is not part of the definition a peer
  receives.
* **Python.** A plain function blocks the event loop and runs to its end. Asynchronous work that
  several calls of the application wait for needs `asyncio.shield`, or the deadline of one call
  cancels it for all.
* **Go.** The `ctx` of a call with a deadline is also cancelled when the function returns, so work
  it leaves behind must not depend on it. The `ctx` of a call without one never ends.

### A closed connection

Nothing is answered once the connection has closed. In .NET, TypeScript and Go a running plain
function goes on, and is still signalled at its deadline. Python cancels its asynchronous functions
as the connection closes, whether or not the call has a deadline.

### Streams

The clock runs from arrival to the final `Completed`, also while the stream is halted. At the
deadline the stream ends as `TerminateExecution` ends it, with `DeadlineExceeded` as its ending
reply, whether or not its source ever closes. Only .NET and TypeScript have streams.

### Relay

A relay (.NET and TypeScript) is a node to its caller and a caller to the next node. It sends on
the whole milliseconds that are left when it calls the next node, and ends the call itself, sending
nothing on, when less than 1 is left. An error from upstream passes down as it is, so
`DeadlineExceeded` reaches the original caller from whichever peer saw it first, and the number in
its message can be smaller than the one the caller sent.

A function that itself calls another resource does not pass its deadline on by itself. .NET and
TypeScript give the time left in the invocation context; in Go it is in `ctx`. Python gives none.

## API

| Library | Caller | Taken by |
|---|---|---|
| .NET | `EpCallOptions.Deadline` (`TimeSpan?`) | the overloads that take options: `InvokeWith`, `InvokeStreamWith`, `CallWith`, `StaticCall` and its variants on `EpConnection`; `_Invoke` and `_InvokeStream` on `EpResource`. The methods of a generated proxy do not. |
| TypeScript | `EpCallOptions.deadline` (milliseconds) | `invokeWith`, `invokeWithArguments`, `invokeStreamWith` and `staticCallWith` on `EpConnection`; `invoke` and `invokeLeased` on `EpResource`. |
| Python | `deadline=` (seconds, as `asyncio` counts) | `send_call` and `invoke_with` on `EpConnection`; `EpResource.call_with` |
| Go | the deadline of the caller's `ctx`, sent without further options | every call |

A fraction of a millisecond is dropped; Go rounds it up.

There is no default. `AsyncReply.Timeout` in .NET and TypeScript stays local and sends nothing: it
is set after the call is sent.

## Compatibility

| Caller | Node | Result |
|---|---|---|
| sends `Deadline` | knows it | as above |
| sends `Deadline` | does not | the node ignores the last item and runs the call; the caller still gives up on time |
| does not | knows it | no deadline |

Nothing is negotiated and no feature number is needed. An exception code a peer does not know is
kept as its number (`protocol-compatibility.md`).

Go is the one library whose existing callers change: a `ctx` with a deadline sends it. The caller
sees `ctx.Err()`, as without it. When the node's answer arrives just before the `ctx` ends, the
caller sees a `*core.Error` with code `DeadlineExceeded` instead, for which
`errors.Is(err, context.DeadlineExceeded)` holds too.

## Conformance

The section `callDeadlines` of `tensor-v1.json` has 20 entries, which made 1166 in the file (1197 since
`pre-freeze-changes.md` generated the `QuantizedTensor` sections again, 1200 since
`review-follow-ups.md`). An
entry is a whole call request sent by the side that opened the connection:

`{name, request, callbackId, target, arguments, leases, deadline, composed, error, packet}`

* `request`, `callbackId`, `target`, `arguments` and `leases` are as in `leasedCalls`
  (`tensor-arguments.md`, "Conformance"); `arguments` is always a positional `List`.
* `deadline` is what a node reads: the milliseconds, or `null` for none or for a refused request.
* `composed` says whether a sender composes exactly these bytes for `deadline`. The others are only
  read.
* `error` is the message of the `ParseError` that answers the request, `null` when it is accepted.
* `packet` is the bytes of the request, in hex.

The entries are the three requests with a `Deadline` of 0, 250, 70,000 and 2,147,483,647 (12); one
after a lease id; 250 as an `Int64`; `Null`; and the refusals: negative, above the bound, a string,
a Boolean, a float.

Across languages, a node of any port hosts the resource `sys/deadline`
(`esiur-ts/interop/DeadlineProbe.cs`): `Slow(ms)`, which waits and counts its cancellations,
`TimeLeft()` where the library has an API for it, the stream `Ticks()` where it has streams, and
the counters.

Tests, in each library and across them:

* a call that waits past its deadline for admission is answered 50 and the function is not run;
* a function that runs past its deadline is cancelled and answered 50 once, and its late result is
  dropped with no lease left;
* a result just before the deadline is the answer;
* a caller gives up on time against a node that ignores the deadline;
* a stream ends at the deadline (.NET, TypeScript);
* a relay sends on less than it received (.NET, TypeScript).

## Documents changed with it

* `tensor-arguments.md`: "Call requests" and "Room for F, Q2 and I" (the place), "Exception codes".
* `protocol-compatibility.md`: "Baseline" and "Where each library stands".
* `tensor-type.md` and `tensor-arguments.md`: the entry count of the fixture.
* `ml-roadmap.md`: the status of I.
* `esiur-ts/docs/dotnet-parity-matrix.md`: a row for deadlines, and the inventory of I's step 1.
