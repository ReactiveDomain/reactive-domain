# Blocking, exhaustion, and dispatch: problem space and options

**Status: problem definition.** This document defines the problem space, the constraints that bound
the valid solution space, and the options under consideration. It is not a decision record;
decisions will be added to the final section as they are made.

## The mechanism

All three problems below are one mechanism at different layers: **threads parked waiting on
completions that themselves need threads.** The KurrentDB gRPC client completes every operation on
the .NET thread pool (HTTP/2 frame processing, response continuations). Anything that blocks a
thread waiting for one of those completions is consuming the resource the completion needs. Under
load, parked callers exhaust the pool, the completions that would release them cannot be scheduled,
and the pool's thread injection (~1–2 threads/sec) becomes the only source of forward progress —
observed as multi-second stalls that lurch forward, and as commands timing out without being at
fault.

The old TCP client masked this: it completed operations on its own dedicated reactor threads, so
sync-over-async in `EventStoreConnectionWrapper` parked callers but never starved the completer.
The gRPC wrapper inherits the same synchronous `IStreamStoreConnection` surface without that
protection.

## Problems

### P1 — the gRPC wrapper is sync-over-async on every operation

`GrpcConnectionWrapper` blocks on every call:

- `AppendToStream`, `DeleteStream`, `HardDeleteStream` — `.GetAwaiter().GetResult()`.
- `ReadStreamForward` / `ReadStreamBackward` — `ToBlockingEnumerable()`, with a second blocking RPC
  (`TryGetLastEventNumber`) on the empty-stream path.
- Every `Subscribe*` — `EnsureEstablished` waits up to 30 seconds on the establishment task.

Amplifiers:

- Subscription `eventAppeared` callbacks run on the wrapper's `Task.Run` pumps — pool threads. A
  read-model handler that performs a sync read or append from a callback parks a pump thread inside
  another pool-thread wait.
- `StreamStoreRepository.GetById` pages 500 events per blocking RPC: one aggregate load is N
  sequential parked waits, all inside whatever thread the command handler holds.

### P2 — command handlers and senders pin threads for the full round trip

`IHandleCommand<T>.Handle` is synchronous. A handler performing a long external query (another
service, a projection query, an aggregate load through P1) holds its thread for the query's full
duration:

- With publish queues, the handler holds a dispatcher queue thread — dedicated, so not pool
  starvation, but it serializes that queue: every command behind it stalls and can hit `AckTimeout`
  or `ResponseTimeout` without ever being at fault.
- The sender side blocks symmetrically: `Send` / `TrySend` sit in a blocking wait on the response
  task, so callers on pool threads (e.g. ASP.NET requests) park one pool thread per in-flight
  command. `SendAsync` frees the sender, but nothing frees the handler.

P1 and P2 couple: a handler loading an aggregate over gRPC is a dedicated queue thread blocked on
pool-thread completions. When the pool is exhausted by P1, commands stall queue-wide.

### P3 — queue assignment is load-oblivious and permanent

`MultiQueuedHandler.Publish` pins every message to a queue at publish time: `IQueueAffineMessage`
by `QueueId` hash (deliberate), everything else by a round-robin counter (arbitrary). There is no
work stealing and no rebalancing:

- A long handler on one queue stalls everything assigned behind it while the other queues drain and
  sit idle — the capacity exists, the work cannot reach it. Worst case, one slow command blocks
  ~1/N of in-flight work.
- Round-robin distributes by arrival order, not queue depth, so load does not balance even
  statistically under skewed handler durations.

Note that non-affine messages have no ordering contract today: two messages published back-to-back
round-robin to different queues and can already be handled out of order. Letting any free worker
take them loses nothing.

## Constraints — the valid solution space

Any design must respect all of these.

1. **Correctness linearizes at the log commit.** The `expectedVersion` check in `AppendToStream` is
   the system's serialization point, and `WrongExpectedVersionException` is the published contract
   for losing that race. Upstream of `repo.Save` there is no ordering guarantee — command dispatch
   and handler execution are free to run concurrently.
2. **`IQueueAffineMessage` is an opt-in for when hot-aggregate ordering matters.** Serialization
   per `QueueId` must remain available and strict within a key. It is a contention/throughput knob
   (queueing instead of optimistic-concurrency retries), chosen by the publisher — the default is
   no affinity and no ordering.
3. **Read models own their ordering.** The store delivers in log order and `ReadModelBase` gives
   consumers the enforcement they need; the dispatcher does not carry ordering on anyone's behalf.
4. **The per-command response protocol holds under concurrency**: `AckCommand` at pickup, then
   exactly one `Success` / `Fail`, response after ack. `Send`, `TrySend`, `TrySendAsync` and
   `SendAsync` keep their documented semantics, including the inline nested-send guarantee on
   publisher queue threads.
5. **Public surface is a consumer build concern.** Every library is a published NuGet package with
   consumers not visible from this repo. The synchronous `IStreamStoreConnection` / `IRepository` /
   `IHandleCommand<T>` surfaces are V1 contracts and keep working; everything new is additive.
6. **Multi-targeting is `net8.0;net10.0`**, so default interface members are available as a
   non-breaking way to grow an interface.
7. **Dependency order: the persistence async surface lands before pool-scheduled dispatch.**
   Moving handler execution onto the thread pool while P1 still starves that pool transfers the
   failure, not the fix.
8. **Async style (per review guidance):** `ExceptionDispatchInfo` when transferring captured
   exceptions across a boundary; `task.GetAwaiter().GetResult()` over `task.Result` at blocking
   bridges; pooled `IValueTaskSource` for internal single-awaiter sources (e.g. the per-command
   response source in `CommandTracker`); public async members return `Task`, since library
   consumers may multi-await.

## Options

### P1 — native async persistence surface

| Option | Shape | Trade-off |
|---|---|---|
| Grow `IStreamStoreConnectionGrpc` | `AppendToStreamAsync`, `ReadStreamForwardAsync` / `BackwardAsync`, `DeleteStreamAsync` / `HardDeleteStreamAsync`; sync methods delegate | Cheapest; interface exists for additive growth. Ties "async" to "gRPC" permanently. |
| New `IStreamStoreConnectionAsync` | Capability interface the gRPC wrapper implements | Clean capability signal; backend-neutral. Second capability-detection axis (`is` checks) in the repository layer. |
| Default interface members on `IStreamStoreConnection` | Async members with DIM bridges wrapping the sync methods; wrappers override natively | No implementor breaks; async arrives on the V1 surface everywhere. DIM bridges silently give a *blocking* "async" to implementations that do not override — the trap must be documented. |
| Dedicated scheduler for the blocking bridges (mitigation only) | Run sync-over-async waits on non-pool threads | No public surface change; caps throughput at the dedicated thread count and fixes nothing structural. Considered only as an interim shield. |

In every variant, the repository grows an async path (`GetByIdAsync` / `SaveAsync` /
`TryGetByIdAsync`, `Update*` equivalents) with the same shape question, and RD's own internal
callers (`StreamReader`, listener startup, subscription establishment) move onto the async path so
the framework stops starving itself regardless of consumer migration.

### P2 — async command handlers

- `IHandleCommandAsync<T>` returning `Task<CommandResponse>`, with a `CommandHandler` variant that
  acks on the dispatch thread and awaits the handler without holding it.
- Default is **concurrent** execution (constraint 1 permits it); affinity is the opt-in exception
  (constraint 2).
- Cancellation becomes first-class for the first time: the async contract can carry a
  `CancellationToken` wired to the command's cancellation, which sync handlers could only poll.
- Known trap: the inline nested-send path detects "on a publisher queue thread" via a
  `[ThreadStatic]` field. After the first `await`, the handler is on a different thread and a
  nested `Send` queues behind its own sender again — the deadlock the inline path exists to
  prevent. Detection must move to `AsyncLocal` (or the contract must change deliberately); this
  interacts with constraint 4 and needs a decided answer, not an accident.

### P3 — dispatch and work distribution

| Option | Shape | Trade-off |
|---|---|---|
| Competing consumers (minimal) | One shared queue, N dedicated threads, for non-affine messages; affine messages keep hashed queues | Work-stealing's effect without the machinery; small and self-contained; no public surface change. Leaves P2 untouched — threads still pinned by slow handlers. |
| Channels + pool workers (convergent) | `Channel<IMessage>` per affinity key for serialized lanes; non-affine work scheduled on pool workers; async handlers compose directly | Resolves P2 and P3 in one design: the pool does the stealing, an awaiting worker holds no thread, dedicated threads stop being the unit of dispatch. Largest change; gated on P1 by constraint 7. |

### Packaging

Orthogonal to the options above: new dispatch types alongside `Dispatcher` /
`MultiQueuedPublisher` (consumers opt in; both models coexist) versus reworking the existing types'
internals in place (every consumer gets the new behavior; bigger blast radius under constraint 5).

## Open questions

1. **Packaging for P2/P3** — new types alongside, or in-place rework.
2. **Inline nested-send contract under async** — `AsyncLocal` detection preserving today's
   guarantee, or a deliberately revised contract.

## Decisions

1. **P1 surface shape: new `*Async` interfaces** (`IStreamStoreConnectionAsync`, an async
   repository contract), not DIMs on the V1 interfaces. Consumers generally use RD's
   implementations rather than implementing the interfaces themselves, so the DIM advantage (no
   implementor breaks) buys little, and a separate interface is the cleaner capability signal — a
   component that needs async can require it in its signature instead of `is`-checking.
2. **Sync and async are supported concurrently, as a requirement, not a courtesy.** Projects
   cutting over run mixed for extended periods, and projects on sync local backing stores may never
   cut over. The gRPC wrapper implements both surfaces on one connection instance; the sync surface
   is not deprecated. A sync-only implementation (a local backing store) stays fully valid by
   implementing only the V1 interfaces.
3. **The TCP wrapper is legacy.** `EventStoreConnectionWrapper` does not get the async surface;
   async is gRPC-forward. Its dedicated-reactor-thread model also means it does not exhibit P1.
