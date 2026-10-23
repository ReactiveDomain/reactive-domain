# ReactiveDomain vNext

**Status: framing document, in progress.** The accumulated decisions — net8.0 out, net11.0 lead
with runtime async, channels as the queuing substrate, async persistence surfaces, instrumented
lanes with OTel conventions — are no longer an incremental feature set. They are a generational
shift, and this document frames it as **RD vNext** to support comparing the two release shapes.
The problem space, constraints, and per-area options live in
[blocking-and-dispatch-options.md](blocking-and-dispatch-options.md); this document holds the
release-level comparison and the vNext composition. It is complete when the comparison is fully
explored, not when there is a minimum sufficient to choose.

## The goal

The core goal for either option is a **root-and-branch resolution of the SEDA challenges** — the
three archetypes named in the options doc: starvation, pinning, and head-of-line blocking — along
with the updates that make sense around it (the platform floor, channels, the observability stack,
hosting integration). Root-and-branch is the bar the comparison measures against: an option that
leaves an archetype mitigated rather than resolved — a dedicated scheduler shielding a blocking
path, a bound hiding an unbounded design — does not meet the goal, whichever release shape it
wears. The residual-blocking synthesis in the options doc defines what "resolved" leaves behind:
waiting that is local, bounded, instrumented, and chosen.

## The two options

### Option A — dual-surface major ("evolve in place")

One new major version carrying both worlds. The async role interfaces land beside the V1 sync
contracts; the gRPC wrapper implements both on one instance; sync local stores implement only V1
and stay first-class; the channel substrate replaces queue internals behind unchanged observable
behavior. This is the shape the current decisions record (decisions 1, 2, and 4–6 in the options
doc): sync and async supported concurrently inside one package line, forever.

### Option B — vNext clean break ("async-only core")

A new product line whose core is async-only: the three role interfaces (consuming, writing,
management) are the only connection contracts; dispatch is channels and pool workers natively;
observability, restartability, and no-silent-drops are built in, not retrofitted; reflection is out
and AOT is in from the start. The V1 sync world is served by the current major, which keeps
shipping for sync local stores and un-migrated consumers, and/or by a sync adapter package over the
async core (the bridge as one visible component, per the sync-bridge analysis). Decision 2's
"concurrent sync and async in one package" is the main casualty — it becomes "concurrent across
two package lines."

## Comparison dimensions

Each dimension gets worked until both options have an honest answer.

| Dimension | Option A — dual surface | Option B — async-only core |
|---|---|---|
| Consumer cutover | Call-site by call-site inside one upgrade; mixed-mode is ambient | Per-project choice of line; mixed-mode means referencing the compat adapter or straddling majors |
| Sync local stores (SQLite et al.) | Implement V1 only, first-class forever | Stay on the current major, or implement the async roles trivially (`Task.FromResult`) — which is cheap and honest |
| Where the sync bridge lives | Inside the new major's wrapper, invisible at construction | A named adapter package; bridging is visible and countable |
| Surface area & docs | Every capability exists twice in one package; every doc says "and the async form" | Each line says one thing; the current major's docs freeze |
| Maintenance | One line, double surface, forever | Two lines in parallel until the old one sunsets; core stays clean |
| Testing | One matrix covering sync, async, and mixed on net10/net11 | vNext matrix is async-only × net10/net11; old major keeps its existing matrix |
| AOT / reflection removal | Constrained — V1 contracts drag reflection-era patterns (type-name headers, scanning) into the new major | Free hand: registries and source-gen from day one |
| Risk | Lower per-release; the compromise is permanent | Higher up front; the clean state is permanent |
| Existing decisions affected | None — this is their shape | Decision 2 restated across lines; decisions 1, 4–6 carry over unchanged; the constraints all carry |

## The vNext composition

What is in the box if Option B is the shape (the confirmed ingredients, then the open slots):

- `net10.0;net11.0`, net11 lead compiled with runtime async; net10 as cross-proof and consumer
  floor.
- Async-only core contracts: the three role interfaces, backend-neutral (KurrentDB gRPC first;
  SQLite / Postgres named).
- Channels as the only queuing substrate; lanes constructed instrumented or not at all;
  backpressure default, drops only by explicit opt-in, delivery lanes never drop.
- Observability as OTel messaging semantic conventions over BCL `Meter` / `ActivitySource`;
  liveness emitted per lane; trace context on the message envelope.
- Restartability assumed: subscriptions and connections recover from checkpoints.
- `ConfigureAwait(false)` as a library invariant; EDI at the (adapter's) bridges; pooled
  `IValueTaskSource` for the command tracker.
- AOT direction without the V1 requirement (decision 1): V1 ships with the existing serializer and
  scanning, adds no *new* reflection, and keeps the cheap seams open (the serializer is already
  behind `IEventSerializer`; registries can arrive as implementations later). The full AOT track —
  event-type registry over type-name round-tripping, source-generated message registries, STJ
  source-gen, generated aggregate factories — is a later vNext release.
- Analyzer support: bridge-from-async-context diagnostics, `ConfigureAwait` enforcement, migration
  codefixes.
- Hosting integration: role interfaces in `Microsoft.Extensions.DependencyInjection`,
  `IHostedService` lifecycles, `RequestAborted`-wired cancellation.

Open slots (the "??"):

- The async command contract and dispatch model (pinning options and packaging, still open in the
  options doc) — vNext is their natural home either way.
- Snapshotting surface on the management role.
- Persistent / competing-consumer subscriptions as a consuming-role capability.
- Process managers / sagas over the async contracts.
- Scheduled / delayed commands (`LaterService`'s successor).
- What else earns a slot: anything that is cheaper to build into a clean core than to retrofit.

## Open questions

1. Which option — or what evidence would decide it (a consumer census? a spike of the adapter?).
2. Where sync local stores land under Option B: current major, trivial async implementations, or
   both.
3. Naming and versioning: whether vNext is a major of the existing packages or a new package line
   (`ReactiveDomain.*` vNext ids), which MinVer tagging must respect either way.
4. Sunset policy for the current major under Option B: what it receives (fixes only?) and for how
   long.

## Decisions

1. **AOT is not required for vNext V1.** The first vNext release ships on the existing serializer
   and message discovery; it adds no new reflection and keeps the registry seams open, and the
   reflection-removal / AOT track lands in a later vNext release. The comparison table's AOT row
   describes structural freedom, not V1 scope.
