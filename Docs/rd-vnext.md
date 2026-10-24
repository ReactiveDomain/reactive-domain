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
- Analyzer support — confirmed, most likely r2: bridge-from-async-context diagnostics,
  `ConfigureAwait` enforcement, migration codefixes.
- Hosting integration: role interfaces in `Microsoft.Extensions.DependencyInjection`,
  `IHostedService` lifecycles, `RequestAborted`-wired cancellation.

Open slots for r1 (the "??"):

- The async command contract and dispatch model (pinning options and packaging, still open in the
  options doc) — vNext is their natural home either way.
- What else earns an r1 slot: anything that is cheaper to build into a clean core than to retrofit.

## Long-term targets

Documented so they can inform r1 decisions: each names the seam r1 must keep open, and an r1 choice
that would foreclose one of these gets weighed against it explicitly.

- **The AOT / reflection-removal track** (decision 1). Seam: serialization stays behind
  `IEventSerializer`; message discovery and aggregate construction stay behind replaceable seams;
  r1 adds no new reflection and no new type-name round-tripping on new surfaces.
- **Channel-per-key affinity lanes** (the semantic upgrade past modulo-N). Seam: lane selection
  stays an internal policy of the dispatcher, never observable contract beyond "same key ⇒ same
  lane" — so per-key can arrive without a surface change.
- **Process managers** over the async contracts — and explicitly *not* sagas and *not* outboxes:
  process managers are the pattern, full stop. Long-running coordination follows the existing
  shape: a transient `LaterService` plus a combined watcher / reconciliation / restart service,
  with **all timeouts carried in the source events** — recovery re-derives every pending timeout
  from the log, so scheduling needs no durability of its own. Seam: the timeout bus machinery stays
  private; correlation/causation stay on every message; dispatch and subscriptions stay composable
  from library code, not host magic.
- **Snapshotting** — dedicated snapshot mirror streams paired to aggregate streams, built on demand
  and seamless to the consumer (`foo-123` and `foo|snap-123`, or similar). Much later and
  unscheduled. Seam: the management role is designed to grow, and stream naming stays owned by
  `IStreamNameBuilder` so a mirror convention can arrive without touching consumers.
- **Runtime async going stable, and the net12 retarget** — confirmed as a long-term, unscheduled
  target. Seam: nothing couples to preview flags or build-specific behavior; the net10 cross-proof
  keeps the no-runtime-async regime continuously green until the feature is unconditional.
- **SQLite / Postgres wrappers** as shipping backends (named in the options doc). Seam: the role
  interfaces stay backend-neutral and the conformance tests are written against the contracts, not
  the KurrentDB wrapper.

**Noted stance:** custom projections and persistent subscriptions are deeply suspect features for
KurrentDB. Neither is a target, and nothing in vNext designs around or depends on them: projection
is the read models' job on the client, position is the consumer's to own, and the role interfaces
expose neither capability.

## Consumer usage evidence — what vNext can cut

Real consumers define the keep/cut line better than the package manifest does. Evidence gathered so
far:

### Consumer A — a production web application (Policy / Identity usage)

**Keeps:** the enforcement core — `PolicyDispatcher` wrapping the main bus with a per-HTTP-command
permission check; `UserPolicy` built per request (memoized, `EmptyPolicy` fallback); `Role` /
`Permission` with the role→permission mapping entirely in consumer code (RD stores role *names*
only); `UserDTO` solely to construct a `UserPolicy`; `AuthorizationException` → 403. Plus the
identity aggregates: `PolicyUser` written **directly through the repository** (create, add/remove
role, deactivate, reactivate) — explicitly not via commands, *because dispatching from inside a
handler would deadlock* (live consumer evidence for the nested-send problem in the options doc);
`ApplicationMsgs.CreateApplication` / `CreateRole` once at boot; their own `PolicyUserRM`
projection; `User` created by a profile resolver and linked to Entra.

**Constructs but never exercises:** `UserSvc`, `PolicySvc` — built at startup, never sent a
command; all writes go through the repository.

**Does not use:** RD's policy read models (`PolicyUserRm`, `ApplicationRm`, `FilteredPoliciesRM`,
`UsersRm`, `SubjectsRm` and DTOs — removed on purpose: category reads at boot, in-process only);
the `Subject` aggregate and `SubjectMsgs` (lockouts / auth attempts — the identity provider owns
sign-in); the IdentityServer-facing pieces (`Client`, `ClientSvc`, `ClientStore`,
`ResourcesStore`, `UserStore`, `UserValidation`, `ActiveDirectoryUserSearch`); the `UserMsgs`
command path, `AddClientScope` / `AddClientRegistration`, application retire/un-retire;
`PolicyTool.exe` and `es_settings.json` (kept out with `ExcludeAssets`).

### PMA (Policy / Identity usage)

**Does not reference the Policy or Identity packages at all** — no `ReactiveDomain.Policy`, no
`ReactiveDomain.IdentityStorage`, direct or transitive (verified in every `project.assets.json`
and the package cache). PMA references core `ReactiveDomain` 0.18.0, `ReactiveDomain.Testing`,
and `ReactiveDomain.StreamStore` 0.5.1 with **`ReactiveDomain.StreamStore.Sqlite`** — the SQLite
backend is a shipping reality, not a plan.

**The one policy idea it uses comes from core, not the Policy package:** the audit pipe. Every
domain service passes `currentPolicyUserId` into `GetCorrelatedRepository(...)`, and
`StreamStoreRepository` stamps an `AuditRecord` with that id into each event's metadata; the
resolver is the logged-in user's Guid from its own identity layer. Writes go repository-direct —
the same posture as Consumer A, without even the `PolicyUser` aggregate.

**Everything else is its own or remote:** its own `IIdentityProvider` layer (JWT `sub` → stable
Guid; claims are name/sid/email only), authorization enforced by its cloud backend (HTTP
401/403 surfaced as client failures), no local permission gate on commands, no role→permission
model in code at all, and none of the Subject, IdentityServer, read-model, or `PolicyTool`
machinery.

### Transport

**No surveyed consumer references `ReactiveDomain.Transport`** (PMA's only trace is the DLL
sitting inside the bundled nupkg; nothing links it). Its job — spanning the in-memory bus across
processes over the legacy TCP framing — is the SEDA-era answer to a problem vNext's consumers
solve with owned transports: gRPC for the store, HTTP/SignalR for UIs, the cloud backend for
cross-service calls. The concept (bus bridging) is not carried forward; the current major keeps
the package for anyone unseen.

### Cut candidates the evidence suggests (decided — see decision 2)

- The policy read models, `Subject`/`SubjectMsgs`, the IdentityServer-facing pieces, the `UserMsgs`
  command path, and `PolicyTool` — unused by the consumer that uses the packages most seriously,
  and several actively excluded or replaced.
- The service layer (`UserSvc`, `PolicySvc`) in its current shape: consumers write the aggregates
  through the repository and treat the services as dead weight they must still construct.
- The write-aggregates-via-commands posture generally: the consumer evidence says repository-direct
  is the working pattern, and the deadlock that forced it is the nested-send item vNext resolves —
  worth deciding whether vNext fixes the reason or blesses the workaround.
- **`ReactiveDomain.Transport`** — referenced by no surveyed consumer; not carried into vNext.
- **The Policy / Identity packages as currently shaped** — one surveyed consumer uses a subset
  (enforcement core + aggregates, repository-direct), the other uses none of it; what both share
  is the **core audit pipe** (`currentPolicyUserId` → `AuditRecord` in event metadata), which lives
  in Foundation and is the part that provably earns its keep.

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
2. **vNext cuts the unused surface and keeps the useful sliver** (per the consumer usage
   evidence). Cut: `ReactiveDomain.Transport`; the policy read models and their DTOs; the
   `Subject` aggregate and `SubjectMsgs`; the IdentityServer-facing pieces; the `UserMsgs` command
   path with client scope/registration and application retire/un-retire; `PolicyTool` and
   `es_settings.json`; and the idle service layer (`UserSvc`, `PolicySvc`). Kept — the sliver both
   consumers' evidence supports: the enforcement core (per-command permission check, `UserPolicy`
   with role *names* only and the mapping in consumer code, `AuthorizationException` mapping), the
   identity aggregates (`User`, `PolicyUser`) with boot-time application/role seeding, and the
   Foundation audit pipe (`currentPolicyUserId` → `AuditRecord` in event metadata). The current
   major keeps everything for existing consumers. Open within the sliver: whether vNext's
   nested-send resolution reinstates command-path writes for the aggregates or blesses
   repository-direct as the contract.
   *Sizing:* ~6,200 of ~28,100 production LOC (~22%) plus ~2,000 of test code — Transport alone is
   4,300 LOC and the repo's third-largest project, pure dedicated-thread machinery that would have
   been the most expensive port and the big external consumer of the old queue types. The channel
   swap removes a further ~790 LOC of hand-rolled queuing in `Messaging/Bus` (`QueuedHandler` and
   its discarding variant, `MultiQueuedHandler`, the stats collector and monitor; `QueuedSubscriber`
   keeps its contract and loses its internals) — small by line count but the highest-maintenance
   kind of code in the repo (idle-poll loops, stop/join timeouts, hand-rolled stats), replaced by
   BCL channels plus one instrumented-lane wrapper that also carries the observability design. On
   the r2 / AOT track (decision 1), cutting reflection message registration removes a further ~380
   LOC (`MessageHierarchy`, the `BootStrap` shims, `CustomConfigLoader`) along with the startup
   assembly scan and the loaded-after-the-scan fragility — the real work being the source-generated
   replacement for the derived-type dispatch map that `InMemoryBus` and the subscribers depend on.
   The cuts are breadth, not depth: the archetype resolution in Foundation + Messaging +
   Persistence is the same problem at the same size.
