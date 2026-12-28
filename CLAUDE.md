# ReactiveDomain

Event-sourcing and CQRS framework, published as NuGet packages. Every change to a public surface is
a change to a consumer's build, and consumers are not all visible from this repo.

## Build & Test

```bash
dotnet build src/ReactiveDomain.sln -c Release
dotnet test src/ReactiveDomain.sln -c Release --no-build
dotnet format src/ReactiveDomain.sln --verify-no-changes --no-restore
```

All three are CI gates. The format check is the one most easily forgotten and it fails the build
like any other.

Libraries and tests multi-target `net10.0;net11.0` (`src/Directory.Build.props`). Both must pass — see
`CONTRIBUTING.md`. **Install both SDKs.** With only one present, `dotnet test` silently runs
that framework alone and reports green; the other half fails as `Testhost process ... exited with error:
You must install or update .NET to run this application` only if you ask for it by name. Check
`dotnet --list-sdks` before trusting a green run.

The net11.0 build compiles with `runtime-async=on` and the net10.0 build does not, so an async
method ships in both lowerings; a perf claim about one says nothing about the other — measure each.

To run one framework, narrow the list: `-p:LibTargetFrameworks=net10.0 -p:TestTargetFrameworks=net10.0`,
which is what CI does per job. **Not `-f`** — on a solution that imposes the framework on every
project in it, and `ReactiveDomain.Analyzers` is `netstandard2.0`, so the build fails there with
`NETSDK1005` before any test runs.

## Packaging

Each library is its own NuGet package, described by its own csproj; `src/Directory.Build.props`
carries what they share. `ReactiveDomain` is the package id of the Foundation project and
`ReactiveDomain.Policy` of the PolicyStorage project, so those two ids do not match the assembly
or folder name — check `PackageId` before assuming.

The version comes from the nearest `v` tag via MinVer and is written nowhere else. Pushing a `v*`
tag runs `.github/workflows/release.yml`, which packs and publishes to nuget.org.

**Never create or push a `v*` tag.** Releasing is a human decision, and the tag is what triggers the
publish. Prepare the release and say it is ready; the tag is someone else's to push.

`Docs/publishing/publishing-modernization-options.md` holds why the packaging is shaped this way
and which alternatives were set aside.

## Naming

RD's own words are reserved. `ack` is `AckCommand`/`AckTimeout` — a handler has picked the command up —
not "the handler finished"; a local holding a `Success` is `success`. The same holds for `success`,
`fail`, `live`, `position` and `version`, in test names as much as production code.

`CONTRIBUTING.md`'s Naming Guidelines carry the table of what each word means and what it does not.
Keep the two in step.

Where a type lives is a separate question from what it is called: `Docs/assembly-and-namespace-layout.md`
owns the assembly/namespace split and what moving a public type between assemblies costs.

## Comments

Write only what the code cannot say. The test: delete the comment and ask what a reader loses. If
the answer is nothing, leave it deleted.

**Do not write**

- The member's own name or signature in prose — `/// Registers handler for T` above
  `Subscribe<T>(IHandle<T> handler)`.
- The line underneath — `/// Adds it unless already present` above `if (present) return;`.
- Why the previous version was wrong, or what a change fixed. That is the commit message's job; a
  comment is read by someone who never saw the old code and does not know a PR happened.
- A test's own name. The name states the contract; a comment adds only what the name cannot hold.

**Do write**

- Contracts a caller cannot infer from the signature: idempotence, ordering, thread-safety,
  lifetime, what a returned handle owns. In a published library this is most of the value — the
  caller has the XML docs and not the source.
- Traps — where the obvious edit is wrong, and why. If a line would look like a mistake to someone
  cleaning up, say why it is not.
- Non-local constraints: what this must stay consistent with, and where that lives.

**Keep them short — a comment scrolls code off the screen.** A four-line block above a three-line
method means the method no longer fits on screen with its callers. Put the text on one line
(`/// <summary>…</summary>`) whenever it fits.

**A signal, not a gate:** when a diff's comment lines outnumber its code lines, the comments are
usually restating. Re-read them before committing.

## XML docs

`CONTRIBUTING.md` requires XML comments on every public method. That stands — this governs what they
say, not whether to write them. A method fully described by its own name still gets the tag; keep it
to one line.

These ship in the NuGet packages and are what a consumer sees in Intellisense, so write for the
tooltip:

- `<summary>` is the minimum. Never write `<param>`, `<typeparam>`, `<returns>` or `<remarks>`
  without one.
- The summary says what the member does in the normal case, in the caller's terms — not how it
  behaves in an edge case. Idempotence, ordering, thread-safety, cost and worked examples go in
  `<remarks>`.
- One or two lines. A tooltip does not wrap until it is already too wide to read comfortably. If a
  summary genuinely needs more, split it with `<para>` and keep each paragraph short.
- Where several members do the same job by different routes, each says when to choose it and links
  the alternatives with `<see cref="..."/>`. A signature does not convey a cost difference.
- No reference to a previous implementation, explicit ("now", "no longer", "previously") or
  elliptical ("unchanged", "untouched", "buckets, not places"). Comparing two things that both exist
  is fine; comparing against what the code used to do is not.
- `<exception>` for anything a caller is expected to catch.

`CONTRIBUTING.md`'s Documentation Guidelines carry the same rules for human contributors, with a
worked before/after example. Keep the two in step.
