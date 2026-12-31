# Blocking, exhaustion, and dispatch: problem space and options

**Status: problem definition, in progress.** This document defines the problem space, the
constraints that bound the valid solution space, and the options under consideration. It is
complete when the problem space is fully explored — not when there is a minimum sufficient to start
implementing. Exploration means both breadth (areas not yet examined) and depth (iterating each
option until its shape, variants, and failure modes are worked out). Decisions are recorded in the
final section as they are made; the unexplored-areas section tracks what has not yet been worked
through. The release-level question — whether this ships as a dual-surface major or as an
async-only RD vNext — is compared in [rd-vnext.md](rd-vnext.md).

## Background

ReactiveDomain's threading model is SEDA by deliberate choice, not accident: deterministic thread
management with discipline — a bus dispatching to defined queues, dedicated named threads, explicit
hand-offs — was the best available answer when the framework was designed, and it bought real
properties: predictable scheduling, legible thread dumps, no reliance on a shared pool whose
behavior the framework could not control. The problems in this document are not indictments of that
choice; they are the places where its premises have aged.

What changed is the platform. .NET's async support has matured from the era that made SEDA the
disciplined option into a standardized model — `Task`, `async`/`await`, `System.Threading.Channels`,
`IValueTaskSource`, a work-stealing pool as the default substrate — that now provides, as
infrastructure, what SEDA builds by hand. This effort revisits the patterns in that light.

Because ReactiveDomain is a public framework with consuming projects, the revisit is **additive and
opt-in**: existing consumers keep the behavior they have until they choose otherwise (constraint 5).

One repo-wide pattern this document leans on throughout: **advanced mode**. High-level constructs
(`ReadModelBase`, the dispatcher, the repository) carry the guarantees; the low-level constructs
they are built from stay public, and implementing against one is a deliberate choice to own what
the layer above would have handled. The framework owes advanced-mode consumers documented behavior,
not protection.

## The mechanism

The three problems — **starvation**, **pinning**, and **head-of-line blocking** — are one mechanism
at different layers: **threads parked waiting on completions that themselves need threads.** The KurrentDB gRPC client completes every operation on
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

### Starvation — the gRPC wrapper blocks the pool its completions need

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

This is the canonical sync-over-async thread-pool starvation mode — the failure the "don't block on
async code" guidance exists for. The known remedy is async end-to-end on the blocking path; a
dedicated scheduler for the bridges only raises the ceiling.

### Pinning — command handlers and senders hold threads for the full round trip

`IHandleCommand<T>.Handle` is synchronous. A handler performing a long external query (another
service, a projection query, an aggregate load through the starving wrapper) holds its thread for
the query's full duration:

- With publish queues, the handler holds a dispatcher queue thread — dedicated, so not pool
  starvation, but it serializes that queue: every command behind it stalls and can hit `AckTimeout`
  or `ResponseTimeout` without ever being at fault.
- The sender side blocks symmetrically: `Send` / `TrySend` sit in a blocking wait on the response
  task, so callers on pool threads (e.g. ASP.NET requests) park one pool thread per in-flight
  command. `SendAsync` frees the sender, but nothing frees the handler.

This is the thread-per-operation model that promises/futures and `async`/`await` were built to
replace: concurrency is capped at thread count because every in-flight operation owns a waiter. The
known remedy is making the waiter free — a continuation instead of a thread.

Starvation and pinning couple: a handler loading an aggregate over gRPC is a dedicated queue thread
blocked on pool-thread completions. When starvation exhausts the pool, commands stall queue-wide.

### Head-of-line blocking — queue assignment is load-oblivious and permanent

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

This is not a new problem; it has a solution lineage. Head-of-line blocking is the core queuing
problem of staged event-driven architectures (SEDA): a stage with its own queue and its own threads
stalls on one slow item while capacity elsewhere idles. The responses, in historical order, are the
options on this table: work-stealing schedulers, which let idle capacity take queued work (Cilk,
the .NET thread pool's work-stealing deques), and then the standardized async models — promises /
futures, `Task`, `async`/`await` — which dissolve the problem's premise by making the *waiter*
cheap: a continuation parked on a promise occupies no lane and no thread, so there is no line to
block the head of. `MultiQueuedHandler` is a SEDA stage with static partitioning and neither
remedy; the two options below are those two remedies, applied in lineage order — competing
consumers is the stealing step, channels + pool workers with async handlers is the
promises step.

## Constraints — the valid solution space

Any design must respect all of these.

1. **Correctness linearizes at the log commit.** The `expectedVersion` check in `AppendToStream` is
   the system's serialization point, and `WrongExpectedVersionException` is the published contract
   for losing that race. Upstream of `repo.Save` there is no ordering guarantee — command dispatch
   and handler execution are free to run concurrently.
2. **`IQueueAffineMessage` is an opt-in for when hot-aggregate ordering matters.** Serialization
   per `QueueId` must remain available and strict within a key. It is a contention/throughput knob
   (queueing instead of optimistic-concurrency retries), chosen by the publisher — the default is
   no affinity and no ordering. Opting in means accepting the lane's semantics in full, waiting
   behind other keys sharing the lane included: consumers who opt into affine get what they asked
   for.
3. **Read models own their ordering.** The store delivers in log order and `ReadModelBase` gives
   consumers the enforcement they need; the dispatcher does not carry ordering on anyone's behalf.
4. **The per-command response protocol holds under concurrency**: `AckCommand` at pickup, then
   exactly one `Success` / `Fail`, response after ack. `Send`, `TrySend`, `TrySendAsync` and
   `SendAsync` keep their documented semantics, including the inline nested-send guarantee on
   publisher queue threads.
5. **New changes are additive and opt-in.** Every library is a published NuGet package with
   consumers not visible from this repo. The synchronous `IStreamStoreConnection` / `IRepository` /
   `IHandleCommand<T>` surfaces are V1 contracts and keep working; everything new is additive; and
   beyond compiling, existing consumers keep the *runtime behavior* they have — concurrency,
   scheduling, and ordering characteristics change only where a consumer opts in. Internal rework
   that preserves observable behavior remains fair game.
6. **net8.0 is out for this design (decision 5).** The design assumes a net10.0 floor; the repo's
   target list drops net8.0 when this work lands. See the platform-floor section under options for
   what the floor buys and the net11 question.
7. **Dependency order: the persistence async surface lands before pool-scheduled dispatch.**
   Moving handler execution onto the thread pool while the wrapper still starves that pool
   transfers the failure, not the fix.
8. **Read-model delivery is already absorbed; do not redesign it.** The queue funneling (one
   `QueuedHandler` per model; pumps enqueue and release; handlers single-threaded on the model's
   own thread) is the easy part. The work that actually absorbed async delivery is the machinery
   above it: **read-model dependencies** (`RelayTo` — model-to-model relays with source checkpoints
   carried through the target's queue), **snapshotting** (the capture barrier — a consistent cut
   with checkpoints that name it, fenced against starts and attaches racing the capture), and the
   **read → subscription transition** (catch-up reads handing off to live listeners with
   sentinel-sequenced `IsLive`/`OnceLive`, generations against abandoned streams, resume-from-
   version on drops, drain-on-dispose). A model queue is an affinity lane of one, which is the
   correct shape. Consuming the low-level constructs directly (raw `StreamListener.EventStream`,
   connection subscribe callbacks) is advanced mode: the consumer owns their threading and
   ordering, and the framework owes them the documented behavior, not protection. The one edge
   still in play is the unbounded model queue — the same backpressure gap as the dispatch queues,
   tracked once under unexplored areas.
9. **Drops are expected, not exceptional: subscriptions and connections must be restartable.** The
   design assumes the server may drop a subscription — or the connection — at any time, stalled
   streams under backpressure included, and recovers from checkpoints rather than depending on any
   server-side stall or keepalive policy. Subscription-level machinery exists: `StreamListener`
   resumes a dropped live subscription from its last version, and an unrecoverable resume faults
   the model's `Subscriptions` task instead of stalling silently. Connection-level restart
   (recreating the wrapper and re-establishing every subscription on it) has no machinery yet —
   tracked under unexplored areas.
10. **Nothing is dropped without very explicit consumer opt-in.** The `Drop*` full modes are never
    a default anywhere: a queue's defaults are backpressure (`Wait`) or unbounded, and loss is a
    deliberate, visible choice — a distinct type or an explicit configuration a consumer writes,
    the posture `QueuedHandlerDiscarding` already models today. On lanes carrying stream
    deliveries, dropping is not opt-in-able at all: a dropped event is a silent gap in a read
    model, which no consumer can mean.
11. **Async style (per review guidance):** `ExceptionDispatchInfo` when transferring captured
   exceptions across a boundary; `task.GetAwaiter().GetResult()` over `task.Result` at blocking
   bridges; pooled `IValueTaskSource` for internal single-awaiter sources (e.g. the per-command
   response source in `CommandTracker`); public async members return `Task`, since library
   consumers may multi-await.

## Options

### Starvation — native async persistence surface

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

#### Iterating the async surface shape

Points where the async surface should not just mirror V1, each needing a worked answer:

- **Per-call credentials do not carry over.** The gRPC wrapper already throws on them
  (`RejectPerCallCredentials`); the async interface can omit the parameter entirely rather than
  inherit a slot that only ever throws.
- **`params EventData[]` conflicts with `CancellationToken`.** A trailing token cannot follow
  `params`; the async append takes `IEnumerable<EventData>` (or `ReadOnlyMemory<EventData>`) and a
  defaulted token.
- **Slice reads vs. streaming reads.** `Task<StreamEventsSlice>` mirrors V1 and drops into the
  repository's paging loop unchanged. `IAsyncEnumerable<RecordedEvent>` is the native gRPC shape
  and dissolves the slice bookkeeping — including the second RPC the wrapper makes today to recover
  `LastEventNumber` on empty pages — but the repository's version checks consume slice metadata
  (`NextEventNumber`, `IsEndOfStream`, `LastEventNumber`). Candidates: slice-only (smallest step),
  both members (two ways to do one thing, each needing a when-to-choose doc), streaming-only with a
  repository rework (largest step, best end state). Unresolved.
- **Async subscribes.** `Task<IDisposable> SubscribeToStreamAsync(...)` etc., where the task
  completes when the subscription is established — replacing `EnsureEstablished`'s blocking wait
  with the same never-a-live-handle-for-a-dead-subscription contract. Callback signatures initially
  unchanged (sync `Action<RecordedEvent>`); an async delivery contract is a separate, still-open
  question (see unexplored areas).
- **Exception surface is identical.** The async methods throw the same mapped RD exception types
  (`WrongExpectedVersionException` etc.). No EDI is needed on the native path — there is no bridge;
  EDI concerns remain confined to the surviving sync bridges.
- **`TryGetByIdAsync` cannot use `out`.** Shape options: `Task<TAggregate?>` with null-as-missing,
  or a result record. Nullable return reads cleanest against the existing `NotNullWhen` pattern's
  intent.
- **Returns are `Task`, not `ValueTask`** (constraint 11): the surface is public and consumers may
  multi-await; pooling stays internal.

#### The three-part split: consuming, writing, management

The async surface is designed as three role interfaces, not one connection interface (decision 4):

- **Consuming (read / subscribe).** Stream reads, `$all` and filtered subscriptions, checkpoint
  delivery, subscription establishment. This is the part where delivery semantics live — pull-paced
  so that a bounded queue behind it propagates backpressure (see the backpressure analysis), and
  restartable from checkpoints per constraint 9.
- **Pushing / writing.** Append with `expectedVersion` — the linearization point (constraint 1).
  The smallest and most stable of the three.
- **Management.** Stream deletes (soft and hard, today misfiled as peer operations of append),
  stream metadata when it surfaces, and whatever connection lifecycle belongs on a contract rather
  than the implementation. The part most likely to vary per backend.

What the split buys:

- **Role-based injection.** A read model needs consuming only; a repository needs consuming and
  writing; ops tooling needs management. Each component states its needs exactly, and test fakes
  implement one role, not a connection.
- **Capability honesty per backend.** The KurrentDB gRPC wrapper is the first implementation, not
  the specification — the contracts stay backend-neutral (RD types only: `Position`,
  `StreamStoreEventFilter`, `RecordedEvent` — never client-library types), and a backend that can
  consume but not manage implements two interfaces instead of lying about the third.
- **A defined home for integration duties.** The wrapper, not the consumer, owns making whatever is
  behind the interface work smoothly with the system's elements: pull-paced delivery into bounded
  queues, checkpoint pairing, drop recovery, establishment semantics. The interfaces promise system
  behavior; the wrapper absorbs backend behavior.

Open within the split: exact member allocation (where subscription establishment reporting lives;
whether management includes lifecycle or lifecycle stays on the implementation), naming under the
repo's reserved-words discipline, and how `IConfiguredConnection` composes the roles for consumers
that want one object.

#### The read side: channels under the model, backpressure in the wrapper

Decision 6's shape, worked through the existing machinery:

- **The model queue ports intact.** Everything `ReadModelBase` guarantees rides on one FIFO with a
  single consumer — sentinels, generations, capture barriers, relays, and checkpoint-paired
  delivery are all just messages in order. A bounded single-reader `Channel<IMessage>` preserves
  exactly that, so the hard-won machinery (constraint 8) moves unchanged; what changes is the
  substrate: the drain loop is an async task instead of a dedicated thread, writes are awaitable,
  and the overload policy is a constructor argument.
- **Port details, not redesigns:** the `_dequeuing` thread-static that fences `Emit` works only
  because set/clear brackets a fully synchronous `Route` — keep the drain's handler invocation
  synchronous or move the fence to `AsyncLocal`; `Idle` / `MessageCount` come from counters
  instead of the thread's queue (already tracked under observability).
- **Backpressure is the wrapper's duty, per backend** (decision 4's integration clause):
  - *KurrentDB gRPC:* the pump awaits the bounded channel write; the pull-paced client and HTTP/2
    flow control carry the pressure to the server's log reader.
  - *SQLite / Postgres:* subscriptions are query-paced by construction (polling or
    LISTEN/NOTIFY-prompted reads) — the wrapper simply does not read ahead of channel capacity.
    The same bounded-channel hand-off gives both backends one delivery architecture.
- **The sync side is unaffected by the substrate, touched only by the bound.** The queue is
  internal — sync consumers see `Start`/handlers/`IsLive`, and an unbounded channel reproduces the
  current queue exactly, so the default changes nothing for anyone (constraint 5). Choosing a bound
  is the opt-in, and for a sync producer (a reader or listener thread on a local store) pressure is
  expressed by blocking that dedicated thread — one deliberate sync bridge, on threads built to
  wait, no pool starvation. What is genuinely lost is the named dedicated drain thread in a thread
  dump; diagnosability moves to counters and task naming.
- **What this does not cover,** so the "fully covers the read side" claim stays honest: the
  dispatch/command queues (same channel substrate, separate design — pinning and head-of-line
  blocking options above), raw-listener consumers (advanced mode), and the read → subscription
  transition logic itself, which is preserved, not replaced.

#### Combined interface vs. separate interfaces vs. separate wrappers

Three postures for how sync and async relate, and where each one bites:

| | Combined interface (both member sets on one contract) | Sibling interfaces, one wrapper implements both | Async wrapper + sync adapter (separate objects) |
|---|---|---|---|
| Who can exist | Every implementation must ship both; a natively-async store is forced to carry blocking bridges — starvation in the type system | Sync-only local stores and async-only stores both valid | Same as sibling interfaces |
| Bridge visibility | Hidden inside the object; sync calls look native, cost a parked thread | Hidden, but injection points declare which surface they use | Structural: bridging lives in one named adapter, visible at construction |
| Ownership / lifetime | One object, one `Close()` | One object, one `Close()` | Split identity over one client: an owner rule is required or connections silently double |
| Mixed-mode cutover | One reference, migrate call-site by call-site | Same | Half-migrated components need both injected; "one connection" becomes DI configuration |
| Test doubles | Mocks implement everything | Fakes implement only what the component declares | Same, plus the sync adapter is reusable over async fakes |

The deciding asymmetry: **sibling interfaces foreclose nothing; a combined interface forecloses
both the adapter posture and honest async-only implementations.** Behind sibling contracts,
"one wrapper implements both" and "async core + sync adapter" are interchangeable implementation
choices — refactoring from one to the other never touches a consumer. This requires the async
interface to be a sibling of `IStreamStoreConnection`, not derive from it: inheritance would
remake the combined interface's foreclosure with extra steps.

### Pinning — async command handlers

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

### Head-of-line blocking — dispatch and work distribution

| Option | Shape | Trade-off |
|---|---|---|
| Competing consumers (minimal) | One shared queue, N dedicated threads, for non-affine messages; affine messages keep hashed queues | Work-stealing's effect without the machinery; small and self-contained; no public surface change. Leaves pinning untouched — threads still held by slow handlers. |
| Channels + pool workers (convergent) | `Channel<IMessage>` per affinity key for serialized lanes; non-affine work scheduled on pool workers; async handlers compose directly | Resolves pinning and head-of-line blocking in one design: the pool does the stealing, an awaiting worker holds no thread, dedicated threads stop being the unit of dispatch. Largest change; gated on the starvation fix by constraint 7. |

#### Iterating the channels + pool workers design

- **Worker model.** Two sub-shapes for non-affine work: (i) fixed worker tasks competing over one
  channel — stable stats, natural `Idle` detection, bounded concurrency by worker count; (ii)
  per-message pool dispatch bounded by a semaphore — maximal stealing, but idle detection and
  queue stats need rebuilding from counters. (i) is the smaller conceptual change; with async
  handlers, its workers are tasks, not threads, so a worker awaiting a slow handler still costs
  nothing.
- **Affinity lanes: modulo-N preserves the contract; channel-per-key changes it.** Today an affine
  message lands in queue `QueueId % N` — distinct keys deliberately share lanes, and the published
  behavior is "same key ⇒ same lane", not "a lane holds one key". Keeping a fixed set of N affinity
  channels reproduces that exactly, keeps lane count bounded, and eliminates the
  creation/idle-disposal/teardown lifecycle questions entirely. Channel-per-key is the semantic
  upgrade (no cross-key head-of-line blocking) at the cost of unbounded cardinality and a
  lifecycle design. Modulo-N first is the conservative iteration; per-key remains a follow-on
  option, not a prerequisite.
- **The nested-send hazard shrinks instead of moving.** The inline path exists because a blocking
  nested send from a queue thread could land behind its own sender in a FIFO lane. Under pool
  workers, non-affine commands have no FIFO lane — a nested send just schedules and completes, and
  the inline mechanism becomes unnecessary for them. The deadlock survives only in one corner: a
  handler inside an affinity lane blocking on a nested send of a command that hashes to the *same
  lane*. Options there: an `AsyncLocal` lane marker enabling inline execution (preserves today's
  guarantee across `await`), detect-and-fail-fast (turn a silent timeout into an immediate
  diagnostic), or document-and-forbid. This reframes open question 2: it is about affinity lanes
  only, not the dispatcher at large.
- **Shutdown.** `Stop()` today joins dedicated threads; channels complete their writers and the
  drain is `await`-able. In-flight handler tasks at shutdown either get drained (bounded by a
  timeout) or abandoned with their `Fail` published — interacts with `CommandTracker` disposal and
  belongs with the unexplored shutdown item.

### Platform floor and the web-app profile

Dropping net8.0 with this shift is on the table, and is cheap: .NET 8 LTS support ends
2026-11-10, so the floor moves to net10.0 (LTS through 2028); .NET 11 is an STS and adds little as
a library floor. What the move opens for this design: `System.Threading.Lock` on the hot locks,
`params` collections and collection expressions for the append signatures, `Task.WhenEach` for
await-streams-as-they-drain coordination, and the runtime's direction — experimental runtime async,
successive pool and GC improvements — compounding the standard-primitives decisions without RD
changing anything. Single-targeting also halves the CI matrix and removes the silent net8-testhost
trap.

**What .NET 11 specifically adds for async / tasks / channels** (as of its release candidates;
GA expected 2026-11): the one material item is **runtime async** — suspension and resumption
managed by the runtime instead of compiler-generated state machines. In 11 it no longer needs the
opt-in flag on a net11 project (though it remains labeled a preview feature), the runtime libraries
are themselves compiled with it, the JIT produces runtime-async versions of synchronous
task-returning methods, and continuations skip `ExecutionContext` capture when no ambient state is
in use — which directly discounts the AsyncLocal-flow-cost concern under mechanism alternatives,
and runtime-managed frames give materially better async stack traces, recovering some of the
diagnosability the dedicated threads had. `Task` and `System.Threading.Channels` gain no public
API of consequence in 11: every primitive this design stands on (bounded channels and `FullMode`,
prioritized unbounded channels, `Task.WhenEach`) is complete on net10. So 11's pull for this design
is performance headroom and diagnostics from runtime async — still a preview-labeled feature even
in 11 — plus the AOT-side reasons referenced from decision 5, not any capability the design
requires.

Supporting web apps for UI is a named consumer profile, and it promotes three unexplored items to
requirements rather than options:

- **Request threads are pool threads**, so a blocking `Send` from a controller is the starvation
  scenario verbatim: web consumers need `SendAsync` and the async repository end-to-end, and the
  analyzer diagnostic stops being a nice-to-have.
- **Cancellation has its canonical wiring**: `HttpContext.RequestAborted` → the command's token on
  the async handler contract.
- **Hosted lifecycle**: RD components as `IHostedService` with graceful shutdown from the host's
  token — the shutdown/disposal item gains a defined integration target, and the role interfaces
  register cleanly in `Microsoft.Extensions.DependencyInjection`.
- **Trace continuity composes for free**: ASP.NET Core auto-instruments requests with `Activity`;
  a command span parented to `Activity.Current` at `Send` puts every command, event, and read-model
  update inside the request's trace. UI push (Blazor / SignalR) rides `SubscribeToDelivery` as a
  consumer pattern, not framework work.

#### The command dispatch shape (decided — see decision 7)

The pieces the constraints have already fixed, assembled; the forks below are ruled:

- **Contract.** `IHandleCommandAsync<T>`: `Task<CommandResponse> HandleAsync(T command,
  CancellationToken ct)`. One handler per command type across both contracts (the existing rule).
  The async `CommandHandler` wrapper publishes the ack at pickup, awaits the handler, maps a
  faulted task to `Fail` (same wrapping as a thrown-before-first-await exception — one error
  surface), and guarantees exactly one response (constraint 4). The token means pre-commit
  cancellation only. A sync `IHandleCommand<T>` runs on a worker and holds it — supported,
  documented as the migration state (residual 3).
- **Lane topology (as ruled; substrate revised in r1).** Non-affine work is **per-message dispatch
  on a fixed set of dedicated worker threads** reading one shared admission channel — `maxInFlight`
  workers, `ProcessorCount` by default. The ruling first chose semaphore-bounded *pool* dispatch for
  maximal stealing; the 2-core CI runners overturned the substrate: every pool hop makes dispatch
  *progress* contingent on pool availability, and RD's own blocking senders are what exhausts the
  pool, so the dispatcher stopped moving exactly when it was needed most (zero messages dispatched
  in five seconds; publishers that could not drain on dispose). Worker-equals-slot keeps the ruled
  bounded-DOP semantics exactly — a handler holds its slot for its duration under either substrate —
  and dedicated threads make pool starvation *unable* to stop dispatch rather than unlikely to.
  Idle detection and queue stats are rebuilt from counters, which the `Meter`/`ActivitySource` plan
  already specifies. The worker count's default is the one remaining default to confirm
  (`ProcessorCount` is the natural candidate). Affine lanes stay modulo-N fixed channels with one
  pump thread each, `queueCount` as the knob. Channel capacities default unbounded (today's
  behavior); bounding is the consumer's opt-in, `Wait` only (constraint 10) — and the bounded write
  is the admission-control point from the pipeline section. The worker model is deadlock-safe only
  together with the inline nested-send rule below (see the worked deadlock).
- **Lifecycle.** Register tracker → write to lane (admission) → dispatch → ack → handler →
  response → tracker completes → `SendAsync` awaiter resumes. Timeout machinery (`LaterService`,
  the timeout bus) stays private, with one r1 correction: a fired timeout is routed onto the
  manager's queue instead of straight to the tracker, so acks, responses and timeouts are one
  ordered stream and a timeout can never overtake an ack or response published inside its window —
  on the timer's thread it could, and on a saturated 2-core runner it did. The ack window splits by route: a non-affine command's
  opens once the dispatcher's hand-off to the bus returns — admission wait is global scheduling, not
  the command's queue, and a directly subscribed handler acks inside the synchronous hand-off, ahead
  of any timeout on the ordered queue, so only a handler behind another queue can leave the window
  open (the 2-core CI runners proved both alternatives) — while a queue-affine command's opens at the
  send,
  because its lane *is* the arrival-order queue the sender opted into and lane congestion is what
  the ack timeout is for. The response timeout runs from registration either way, so a command that
  never reaches the bus still fails instead of waiting forever. The tracker's
  TCS swaps for the pooled `IValueTaskSource` **in r1**, shipping with the dispatcher rework — the
  net11 runtime-async benchmark showed suspension paths trading allocation for CPU (TCS 305→451
  B/op), which argues for one migration, not two.
- **Nested sends: the inline rule survives, on `AsyncLocal`.** Fixed workers introduce a new
  deadlock shape: an awaiting handler releases its thread but not its *worker slot*, so with all
  workers awaiting nested response-bearing sends, the nested commands starve in the channel. Per-
  message dispatch bounded by a semaphore has the same shape; unbounded concurrency does not, but
  violates the bounded-DOP posture. The robust answer is today's: a response-bearing send from
  inside a handler executes the nested handler inline on the current flow — detection moves from
  `[ThreadStatic]` to an `AsyncLocal` marker scoped to handler invocation, which now survives
  `await`. Affine commands are never inlined: pulled onto its sender's flow, a nested affine send
  would jump arrival order within its own key, so the same-lane case keeps its documented fail
  posture — affinity is preserved over liveness. `TrySendAsync` keeps enqueue-and-return.
  Cost to name: an `AsyncLocal` in use is ambient state, so handler-execution awaits pay
  `ExecutionContext` capture (forgoing the runtime-async elision there) — the marker is scoped to
  exactly that window, and nothing else in the design is ambient.
- **Senders.** `SendAsync` is primary; sync `Send` / `TrySend` remain as the sender-side bridge
  (block on the tracker task, `ConfigureAwait(false)` invariant making that context-safe).
- **Consequence for the consumer workaround:** with nested sends working under concurrency, the
  deadlock that forced repository-direct aggregate writes evaporates. Both postures become valid;
  repository-direct stays first-class (it is just the repository); nothing needs reinstating.
- **Packaging (as ruled): in place, in 0.21.0.** The version boundary is the opt-in — `Dispatcher`
  becomes the channel implementation, no parallel types, no mode flag — while 0.20.x keeps the
  thread-per-queue dispatcher unchanged. 0.21.0 already breaks (net8 dropped,
  `MockStreamStoreConnection` removed), so the boundary is already doing this job.

The worker-slot deadlock, worked:

- A fixed worker is a loop task (`ReadAsync` → handler → loop). A handler's `await` frees the
  *thread* but not the *slot*: the loop cannot return to `ReadAsync` until the handler's task
  completes, so N workers are N concurrency slots held across awaits.
- Minimal case, N = 1, deterministic: handler(A) awaits `SendAsync(B)`; B sits in the channel; the
  only worker is inside A; nobody reads; A never completes. Zero threads blocked, pool idle — the
  old deadlock starved threads, this one starves slots while every thread is free.
- General case: N parents concurrently awaiting children that each need a slot — the textbook
  wait-for cycle through a shared bounded executor, the sync-over-async exhaustion graph
  reincarnated one level up, and the fixed N has no thread-injection escape valve.
- Failed outs: semaphore-bounded per-message dispatch is the identical graph; unbounded dispatch
  breaks the cycle but surrenders bounded concurrency and admission; timeouts downgrade deadlock to
  mass `ResponseTimeout` — which is what the consumer evidence actually describes. Growing the
  worker pool (injection — cheap, since workers are tasks) also fails: it is reactive where inline
  is deterministic (a stall of heuristic length, the hill-climbing posture this design exists to
  escape), a guarantee needs unbounded growth because nesting depth is unbounded (the DOP bound
  goes soft), it cannot cover affine lanes at all (one worker is what ordering means, so growth
  there is meaningless), and the injector is hand-rolled scheduling machinery of
  the kind the channel swap just deleted — a mitigation, failing the root-and-branch bar. Inline
  execution is the fix because the parent's await runs the child on its own logical flow: no second
  slot is requested, slot count stays exact (one slot = one active call chain at any nesting
  depth), and the child runs before anything the parent published (today's contract).
- Affine variants: the inline rule never covers an affine child — inline is *unsound* there, not
  just unchosen. Same-lane, the child pulled onto its sender's flow jumps every command already
  queued ahead of it on the lane, breaking the arrival order its key promises; cross-lane, inline
  puts two B-lane commands in flight at once (A→B while B→A), breaking the serialization B's lane
  promises. Both keep the documented posture: the send fails on its ack timeout, and the queued
  child drains once its sender frees the lane — failed, not dropped. The corner is narrow twice
  over: a consumer opts in twice (affine, and nested affine), and only a sender holding the child's
  own lane starves it — a non-affine sender holds an admission slot, not a lane, so its nested
  affine send runs on its free lane and completes.
- Detection: invisible to thread dumps by construction (no blocked threads); the lane gauges fire
  (depth > 0, dequeue-age growing, workers busy) and `dumpasync` shows the chain worker → handler →
  `SendAsync` await → tracker task. The stall instrumentation specified under observability is this
  shape's detector.

All four forks are ruled (decision 7): in-place packaging in 0.21.0; inline-on-`AsyncLocal`
confirmed with the scoped `ExecutionContext` cost accepted (`TrySendAsync` keeps
enqueue-and-return); per-message dispatch for non-affine work with affine modulo-N lanes on the
`queueCount` knob — its substrate revised in r1 from the semaphore-bounded pool to dedicated worker
threads on the CI starvation evidence (lane-topology bullet above), same bounded-DOP semantics;
tracker IVTS in r1. The one default still to confirm is the worker count (`ProcessorCount`
proposed).

Measured basis (drain-only harness over a pre-filled shared channel, net10/net11 with
runtime-async on 11, 24 cores; stopwatch-based — directions reliable, magnitudes approximate):

- Per-message semaphore dispatch costs roughly **2× fixed workers on suspending handlers** —
  ~400ns and ~220–280B absolute per message (yielding handler at DOP 24: fixed ~360–370ns, permsg
  ~750–780ns). That is 0.04% of a 1ms handler: the SEDA shape's microbenchmark edge buys nothing a
  command path can feel, and the high-rate affine lanes stay reader loops anyway.
- The `AsyncLocal` inline marker adds **+10–20ns and ~85B** over an unmarked yielding handler —
  ruling (b)'s accepted cost, quantified as small.
- DOP sweep (permsg, yielding): throughput is flat from ~cores/2 through 4× cores, so
  `ProcessorCount` is a fine default and the semaphore's real job is **bounding in-flight state,
  not tuning throughput** — which supports merging the concurrency knob with the admission bound.
- Per-message allocation grows under net11's runtime-async lowering (suspension trades memory for
  CPU) — the r1 IVTS rationale showing up again at the dispatch layer.

#### Shutdown and drain (the state machine the implementation codes to)

Today's contract, which the channel dispatcher preserves: `Stop` finishes the message in flight and
**abandons the rest of the queue** (the thread exits on its next loop check; queued messages are
never handled, and their commands expire through tracker timeouts or manager disposal). The new
machine, per publisher:

1. **Running** — writes admitted (affine lanes by `TryWrite` to their channel; non-affine by
   `TryWrite` to the shared admission channel); every pump thread reading.
2. **Stopping** (entered once; `Stop`/`Dispose` idempotent) — every channel writer is completed,
   the admission channel's included, so no one new is admitted. A publish after this point is a counted no-op for plain
   messages (today they are silently absorbed by a dead queue; the counter is the improvement) and
   a `Fail` routed through the manager for a command (strictly better than today's silent expiry).
3. **Draining** — each affine loop finishes its in-flight message (and, for an async handler,
   awaits its task) and exits without reading further; already-admitted non-affine dispatches run
   to completion. The publisher waits for loops and in-flight count with the existing bound
   (`DefaultStopWaitTimeout`, 10s); exceeding it throws `TimeoutException` naming the lane, as
   `QueuedHandler.Stop` does today. The self-stop rule carries over: a flow that is itself inside a
   dispatch (the `AsyncLocal` scope is present) sets the flags and skips the wait, since waiting on
   yourself always times out.
4. **Stopped** — counters are final; `Idle` is true by construction.

Disposal order is preserved from today's `MultiQueuedPublisher.Dispose`: later-service, manager
(cancels every pending tracker), timeout bus, then the dispatch machinery — so responses arriving
from still-draining handlers after manager disposal are no-ops via the pending-table miss, exactly
as now.

#### The gesture → command → event pipeline

The write path stage by stage under the decided design, with the open calls each stage exposes:

- **Gesture → `SendAsync`.** UI boundaries (requests, Blazor circuits) are pool-thread contexts, so
  the async send is the only correct entry; the token comes from `RequestAborted` or component
  disposal. Open: admission control — a bounded command lane with `FullMode.Wait` queues a gesture
  flood at the door (senders await space) instead of growing unbounded in-flight state, composing
  with constraint 10.
- **Dispatch → ack.** Ack at pickup is a UI-renderable signal ("working" vs "done"), not just
  protocol. Open: whether the framework exposes it cheaply — the tracker already observes it.
- **Handler.** Async contract; aggregate via the async repository; `SaveAsync` is the commit.
  **Cancellation is pre-commit only**: the token is honored up to the log commit, and once
  `SaveAsync` succeeds the events are facts — the response is `Success` even if the token fired
  during the append; a handler never reports `Canceled` after commit. Falls out of constraint 1.
- **Response → UI.** `SendAsync` returns the response rather than throwing (`Fail` carries the
  exception): the error surface is data, not control flow.
- **Event → UI confirmation.** `Success` does not mean the read model shows the change.
  Read-your-writes: `SendAsync` → `Success` → await the read model reaching the commit position
  (the checkpoint / `WaitForCatchUp` machinery, already settled). `Success` carrying the write
  position would make that a one-liner — flagged for a design review, not assumed.
- **Tracker scale.** One TCS plus timeout messages per in-flight command was sized for serialized
  dispatch; concurrent dispatch at per-gesture rates is where the pooled `IValueTaskSource` work
  lands (constraint 11).

#### The sync bridge, precisely

A sync bridge is any place a synchronous contract is satisfied by blocking on the async
implementation beneath it. After the decided changes exactly three remain, all at consumer entry
points: the sync connection methods on the gRPC wrapper (`GetAwaiter().GetResult()` over the async
client), sync `Send` / `TrySend` (the sender parks on the tracker's task), and a sync producer's
blocking write to a bounded lane. Two distinct risks:

- **Starvation is a population risk**: bridges on pool threads at scale compete with the
  completions they await. With RD's internals never bridging, the population is the consumer's
  un-migrated call sites — self-blocking, except in web apps where callers are pool threads en
  masse, which is what the analyzer diagnostic is for.
- **Deadlock is a context risk**: blocking on a task whose continuation captured the blocked
  context. Blazor Server circuits have a `SynchronizationContext`, so a sync `Send` on a circuit
  thread deadlocks if any await in the chain captured it. The defense is a **library-wide
  `ConfigureAwait(false)` invariant** (analyzer-enforced), which makes every bridge deadlock-free
  by construction and leaves only the throughput risk.

Bridge rules: it exists for compat; it is never on a framework-internal path; it never captures
context; the analyzer flags it from async-capable call sites.

#### Residual blocking under the decided design — and why stealing is not built

Work stealing is inherited, not built: non-affine work is taken by any free worker, workers are
pool-scheduled, and the pool's work-stealing deques are the stealing. The lineage's first remedy is
included in its second. What can still block, exhaustively:

1. **A slow handler serializes its own affinity lane** — the contract the lane exists to provide
   (constraint 2), not a defect.
2. **Keys sharing a modulo-N lane wait behind each other** — and that is the documented contract,
   not a defect to remedy: affinity is an opt-in, and a consumer who opts in gets what they asked
   for, shared-lane waiting included. Stealing is never the answer (stolen affine work breaks the
   lane's ordering promise); channel-per-key remains only a possible future semantic change, not
   something the framework owes.
3. **A sync handler holds its pool worker** for its duration: bounded by worker count, failing as
   visible queue growth into backpressure, never a deadlock cascade; shrinks as handlers migrate to
   the async contract.
4. **Opted-into sync bridges park their caller** (decision 2) — but with internal callers async and
   completions no longer competing with parked callers for a starved pool, a blocked sync caller
   blocks itself, not the system.

The structural change: every residual is local, bounded, and instrumented (depth, dequeue-age,
write-wait), where today's blocking is global and invisible. The design eliminates the exhaustion
*cascade*; waiting survives only where someone chose it. The same-lane nested blocking send remains
the recorded exception: it fails on its ack timeout, by the ruling that affinity is preserved over
liveness.

### Packaging

Orthogonal to the options above: new dispatch types alongside `Dispatcher` /
`MultiQueuedPublisher` (consumers opt in; both models coexist) versus reworking the existing types'
internals in place (every consumer gets the new behavior; bigger blast radius under constraint 5).
Constraint 5's opt-in requirement narrows this: an in-place rework that changes existing consumers'
concurrency or scheduling behavior is outside the valid space, so the open question is really *how*
the opt-in is expressed — new types, or new modes on the existing types that defaults leave off.

## Open questions

Both original open questions are ruled (decision 7): packaging is in-place in 0.21.0 with the
version boundary as the opt-in, and the nested-send contract is inline-on-`AsyncLocal`. Remaining
to confirm: the non-affine dispatch semaphore's default size (`ProcessorCount` proposed). The
design-review and still-to-work items tracked in their own sections stand.

## Not yet explored

Areas of the problem space that have been named but not worked through. Each either graduates to a
problem/option/constraint above or is recorded as out of scope with a reason.

### Persistence side

- **Subscription establishment.** `EnsureEstablished` blocks up to 30s per subscribe; an async
  subscribe variant has not been designed. Delivery is settled: read models absorb it
  (constraint 8), and direct subscribe callbacks are advanced mode — they stay sync, and the
  consumer owns yielding. No async delivery contract is owed.
- **Internal caller migration map.** Which of RD's own call sites (`StreamReader`,
  `StreamListener`, `ReadModelBase` startup/catch-up, `CorrelatedStreamStoreRepository`) move to
  the async path, in what order, and which are stuck sync because a V1 contract above them is sync.
- **Testing surface.** What `MockStreamStoreConnection` / `NullConnection` and the Testing package
  implement so both the sync and async paths are testable, including the mixed cutover case.
- **Connection-level restart.** Constraint 9 assumes a connection may need recreating, and no
  machinery exists: listeners and repositories hold the connection reference, `Close()` is
  one-way, and nothing re-establishes subscriptions on a replacement. Whether this is a managed
  reconnecting wrapper, a factory consumers own, or out of scope (restart the process) needs
  working through.

### Command side

- **Sender-side pressure.** `SendAsync` frees the sender thread but places no bound on in-flight
  commands; whether the solution space includes backpressure (bounded in-flight, queue depth
  limits) or leaves admission control to the caller.
- **Tracker scale and allocation.** One `CommandTracker` + TCS per in-flight command, plus timeout
  messages through `LaterService`/the timeout bus. Behavior and allocation profile when
  concurrency raises in-flight counts by an order of magnitude; the pooled `IValueTaskSource`
  design for the response source.
- **Cancellation propagation.** What a `CancellationToken` on the async handler contract is wired
  to (`command.IsCanceled`, response timeout, dispatcher shutdown), and what cancelling an
  in-flight handler means for the response protocol.
- **Error semantics for async handlers.** Faulted handler tasks vs. thrown-before-first-await;
  unobserved exceptions; whether `Fail` wrapping is identical on both paths.

### Dispatch redesign

- **Concurrency limits.** Whether non-affine execution is bounded (max degree of parallelism per
  dispatcher) or pool-limited; what the knob is and its default.
- **Affinity lane lifecycle.** Channel-per-key implies key cardinality questions: creation,
  idle disposal, fairness between a hot lane and the non-affine pool, and ordering during lane
  teardown.
- **Queue bounds and overload.** `QueuedHandler` is unbounded today; whether channels stay
  unbounded (memory as the failure mode) or bound and surface overload (block, shed, or fail the
  publish). The two sides differ in what sits beneath them:
  - *Subscription delivery:* the protocol already provides backpressure. HTTP/2 flow control
    stalls a server whose client stops reading, KurrentDB's subscriptions are log-paced
    server-side, and the client surface is pull-based (`Messages` as `IAsyncEnumerable`) — pressure
    reaches exactly as far as the pump's pull loop. RD severs it at the unbounded enqueue: the pump
    always returns immediately, so it always pulls at full speed. A bounded hand-off (the pump
    awaiting a bounded channel write) propagates model-queue depth to the server's log reader with
    no new protocol mechanism needed from KurrentDB. What the server does with a long-stalled
    stream needs no verification: constraint 9 assumes drops and recovers from checkpoints, so the
    design is independent of server stall policy. Still open: whether slowing checkpoints is
    acceptable to every consumer (it is the natural semantics of being behind).
  - *Dispatch and command queues:* in-process, nothing beneath them — overload policy
    (bound-and-block, shed, fail the publish) is entirely this framework's design choice.
  - *`System.Threading.Channels` provides every policy above as a constructor option.* A bounded
    channel's `FullMode` is the overload policy: `Wait` (an async writer awaits space without
    holding a thread — backpressure), `DropNewest` / `DropOldest` / `DropWrite` (shedding), and
    `TryWrite` returning false (fail the publish). The reader side is a pull-based
    `IAsyncEnumerable`, which is what lets a pump awaiting a bounded write compose with the HTTP/2
    flow control below it. Choosing channels for dispatch makes the overload question configuration
    rather than machinery.
- **Observability.** Queue stats, idle detection (`Idle` is polled by tests and shutdown), and
  slow-message watch assume the thread-per-queue model. The candidate replacement is the in-box
  diagnostics stack — zero dependencies for a published package, zero cost with no listener,
  consumer-exported (OTel or `dotnet-counters`), which keeps it inside the opt-in constraint:
  - *`Meter`* for the gauges: channel depth per queue/model (tagged by name — the identity that
    lived in a thread name moves to a metric tag), enqueue→dequeue latency and handler-duration
    histograms (the slow-message watch becomes threshold logging off that histogram), counters for
    published / handled / dropped-by-`FullMode`.
  - *`ActivitySource`* for per-message tracing: a span per handle, enqueue→dequeue linked, with
    RD's `CorrelationId`/`CausationId` mapped onto trace and parent — the framework already carries
    propagation on the message, which is the W3C pattern. Exceeds the lost thread-dump view: a
    trace shows a command's causal chain across queues, including time waiting in a channel vs
    executing.
  - *Runtime counters* (`dotnet-counters` ThreadPool instruments) as the documented production
    diagnostic for the starvation archetype itself.
  Still to work: exact metric/span names, where envelopes get timestamped, what `Idle` becomes for
  tests (counter equality vs a drained-sentinel await), and whether `QueueStatsCollector` stays as
  a shim over the meters.
  The runtime-async targeting decision adds four tracing consequences:
  - *Trace context must travel on the message, not ambiently.* `Activity.Current` is `AsyncLocal`,
    and runtime async elides `ExecutionContext` capture only when no ambient state is in use — a
    flowed ambient Activity re-buys the capture cost on every await it crosses. Propagating the
    `ActivityContext` in the message envelope (RD's own "it travels on the message" rule) and
    starting a span at dequeue keeps the hot path elision-eligible, and is required across channel
    hand-offs anyway, where `AsyncLocal` never flowed.
  - *Spans scope to handler execution*, opened at dequeue with the envelope's parent, closed when
    the handler completes — ambient only inside that scope.
  - *Stack shapes differ between the builds* — runtime-managed frames on net11 (cleaner, no
    `MoveNext` noise), state-machine frames on net10. Nothing may assert on stack text, and support
    docs see two regimes; the EDI guidance is unaffected (it preserves whichever stack exists).
  - *Tooling maturity is a watch item*: in-box diagnostics (`dotnet-trace`, `dotnet-counters`,
    `Meter`/`ActivitySource`) understand runtime async; third-party APM agents may not yet — the
    net10 asset doubles as the classically-shaped fallback for consumers whose tooling lags.
  The channel substrate adds three of its own:
  - *Channels ship no hooks.* `Count` and `CreateBounded`'s `ItemDropped` callback are the entire
    observable surface — no events, no names. Latency, rates, and identity are measured at the two
    ends the framework owns (stamp on write, measure on read); observability is designed in, never
    inherited from the primitive.
  - *A stalled consumer is invisible to a thread dump.* A stuck `QueuedHandler` was a named thread
    with a stack; a stalled drain is a task parked on `ReadAsync` — nothing in a classic dump, and
    the hang diagnostic moves to `dotnet-dump`'s `dumpasync` (whose output runtime async also
    reshapes). Mitigation: stalls become alertable instead of findable — a time-since-last-dequeue
    gauge per lane.
  - *Backpressure is a new state needing its own instrument.* An engaged bound shows upstream as
    mystery latency; write-wait duration (call → completion of `WriteAsync`) makes engagement a
    first-class signal distinguishing "full" from "slow", and `ItemDropped` feeds the drop counter
    under the `Drop*` modes.
  The patterns those two impacts resolve to:
  - *Lanes are only constructed instrumented.* One framework-owned wrapper pairs the write side
    (envelope stamp, counters, write-wait) with the drain side (queue latency, handler duration,
    span). The wrapper is the lane type, not optional dressing on a raw channel.
  - *Names come from the OTel messaging semantic conventions* (`messaging.system`,
    `messaging.destination.name`, `messaging.operation`, `<lane> process` spans) over the BCL
    `ActivitySource`/`Meter` — conventions are attribute names, not a package dependency — so every
    APM backend renders RD lanes like any queue system, with no invented vocabulary.
  - *Liveness is emitted, never discovered*: per-lane depth and time-since-last-dequeue gauges,
    alerting on "depth > 0 and dequeue-age growing" (stalled, not idle) — `QueueMonitor` reborn on
    metrics. Spans wrap processing only, never the idle `ReadAsync` wait; a hang appears in traces
    only as absence, so the gauge is the detector and exemplars link it to the last completed
    trace.
  - *Forensics*: `dotnet-dump`/`dumpasync` for parked task chains (the thread-dump successor),
    `dotnet-counters` live, `dotnet-trace` sampled; consumer-side export through the OTel
    collector.
- **Mechanism alternatives.** `System.Threading.Channels` is assumed; TPL Dataflow and a custom
  scheduler have not been weighed, nor has `ExecutionContext`/`AsyncLocal` flow cost through the
  dispatch path.

### Cross-cutting

- **AOT and trimming (removing reflection).** Under consideration for the new major. The inventory
  is five categories, each with a known remedy:
  - *Type-name round-tripping in serialization* — `JsonMessageSerializer` writes
    `AssemblyQualifiedName` into event metadata and `Type.GetType(name)` on read;
    `StreamStoreRepository` stamps `AggregateClrTypeNameHeader` the same way. Remedy: an explicit
    event-type registry (wire name → type/factory), which is also a versioning win independent of
    AOT — today renaming a CLR type breaks replay of its own history.
  - *Newtonsoft.Json* — reflection-based throughout (`ContractResolver`, serializer settings); the
    AOT path is System.Text.Json source-generated contexts. The serializer is already behind
    `IEventSerializer`, so this is an implementation swap, opt-in per decision posture.
  - *Assembly scanning* — `MessageHierarchy` builds the message type tree by scanning loaded
    assemblies at startup; `CustomConfigLoader` scans the AppDomain. Remedy: a source-generated
    per-assembly registry (module initializer), which also deletes the startup scan cost.
  - *`Activator.CreateInstance`* — aggregate construction through a non-public constructor in
    `StreamStoreRepository`. Remedy: generated or registered factories.
  - *Out of AOT scope by role* — the Shovel tool's `Assembly.LoadFrom` plugin loading (a tool, not
    a library), reflection-invoke in the Testing package, and environment introspection
    (`OS.cs`, entry-assembly paths), which is guardable.
  The repo already ships analyzers, so a source-generator package fits its shape. The gRPC stack is
  AOT-friendly by construction; the KurrentDB client dependency needs an AOT/trim audit. The
  pattern that keeps this opt-in: interfaces take the registry/map as a dependency, the reflection
  implementation stays the default, and the generated one is the AOT consumer's choice. The payoff
  lands squarely on the web profile: Native AOT ASP.NET Core, faster cold starts, smaller
  containers.
- **Consumer migration tooling.** Whether `ReactiveDomain.Analyzers` ships diagnostics for the
  cutover (blocking `Send` from async contexts, sync connection calls on gRPC-backed stores).
- **Shutdown and disposal ordering.** Today `Stop()` joins dedicated threads; under pool workers,
  what drains, what is abandoned, and how that interacts with `Close()` on the connection.

## Decisions

1. **The starvation fix is new `*Async` interfaces** (`IStreamStoreConnectionAsync`, an async
   repository contract), not DIMs on the V1 interfaces. Consumers generally use RD's
   implementations rather than implementing the interfaces themselves, so the DIM advantage (no
   implementor breaks) buys little, and a separate interface is the cleaner capability signal — a
   component that needs async can require it in its signature instead of `is`-checking. The async
   interfaces are **siblings** of the V1 interfaces, not derived from them (see the
   combined-vs-separate analysis under the starvation options): inheritance or a combined interface
   would force every async implementation to carry blocking bridges and foreclose the sync-adapter
   posture.
2. **Sync and async are supported concurrently, as a requirement, not a courtesy.** Projects
   cutting over run mixed for extended periods, and projects on sync local backing stores may never
   cut over. The gRPC wrapper implements both surfaces on one connection instance; the sync surface
   is not deprecated. A sync-only implementation (a local backing store) stays fully valid by
   implementing only the V1 interfaces.
3. **The TCP wrapper is legacy.** `EventStoreConnectionWrapper` does not get the async surface;
   async is gRPC-forward. Its dedicated-reactor-thread model also means it does not starve the
   pool.
4. **The async streamstore surface is three role interfaces**: consuming (read / subscribe),
   pushing / writing, and management — not one connection contract (see the three-part split under
   the starvation options). The contracts are backend-neutral and system-facing: the KurrentDB gRPC
   wrapper is the first implementation, not the specification, and the wrapper owns making whatever
   is behind it work smoothly with the system's elements — pull-paced delivery into bounded queues
   with backpressure, checkpoint pairing, drop recovery.
5. **net8.0 is dropped for this design, shipping as a new major version of RD.** The version
   boundary is the vehicle for the floor change: consumers not ready for it stay on the current
   major, which keeps the drop inside the additive/opt-in posture (constraint 5) at the release
   level. The floor is net10.0 (LTS through Nov 2028); .NET 8 support ends 2026-11-10, so the cost
   to consumers is a move they must make regardless. **net11.0 is the lead target, compiled with
   the `runtime-async` flag set explicitly** — the preview feature is the point, not a bonus — and
   **net10.0 is the cross-proof and the consumer floor**: the packages multi-target
   `net10.0;net11.0` (TFM compatibility is one-way, so a net11-only package would exclude every
   net10 consumer), and the full test suite runs on net10 every build to keep proving the identical
   source works under state-machine codegen as well as runtime async. A net10-built assembly in a
   net11 app gets the 11 runtime and BCL ambiently, but only the net11-compiled build gets
   runtime-async codegen in its own methods. On net10 the feature is double-gated — a
   `runtime-async=on` build flag plus `DOTNET_RuntimeAsync=1` in every consuming process, CoreCLR
   only, with a BCL not compiled for it — so it cannot ship in the net10 asset, but it serves as a
   development A/B lever (same code, flag on and off) ahead of 11. The CI matrix stays two jobs,
   net10/net11 replacing net8/net10, and runtime-async behavioral differences are covered by that
   matrix rather than discovered by consumers. The two builds share identical source — runtime
   async is codegen, 11 adds no API this design calls, and the delta is the TFM list and at most a
   conditioned feature flag — so the second target's cost is CI time, not divergence. AOT and the
   related platform work are additional reasons on the net11
   side; their detail lives in the AOT item under unexplored areas, not here.
6. **The read side moves to channels, with backpressure at the wrapper level, for every backend.**
   The model queue's substrate changes from the custom dedicated-thread `QueuedHandler` to a
   bounded single-reader channel — the ordering machinery ports intact — and each wrapper
   (KurrentDB gRPC; SQLite / Postgres) implements backpressure in its own idiom: pull-pacing into
   HTTP/2 flow control, or not querying ahead of channel capacity. One delivery architecture,
   proven primitives, no custom scheduling. See the read-side iteration under the starvation
   options for the port details and the honest edges.
7. **The dispatch redesign's four forks are ruled** (recorded in full under the command dispatch
   shape): (a) packaging is **in place in 0.21.0** — the version boundary is the opt-in,
   `Dispatcher` becomes the channel implementation with no parallel types or mode flag, 0.20.x
   keeps thread-per-queue; (b) nested sends are **inline-on-`AsyncLocal`**, the scoped
   `ExecutionContext`-capture cost accepted, `TrySendAsync` keeping enqueue-and-return; (c)
   non-affine work is **semaphore-bounded per-message pool dispatch** (maximal stealing; idle and
   stats from counters per the observability plan; deadlock-free only together with (b)), while
   affine lanes stay modulo-N fixed channels on the `queueCount` knob; (d) the tracker's pooled
   `IValueTaskSource` ships **in r1** with the rework. Remaining default to confirm: the
   semaphore's size (`ProcessorCount` proposed).
