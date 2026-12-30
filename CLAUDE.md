# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview

Buckminster is a microkernel-inspired game engine written in Rust and C#. Dual-language: performance-critical/core engine work in Rust, higher-level systems in C#. MIT licensed.

(Early-stage project — build commands and architecture documentation will be added as the codebase takes shape. When an ARCHITECTURE.md exists, reference it here.)

## Interaction Guidelines

**Answer questions before coding**: When asked a question, provide an actual answer first. Don't leap straight to writing code.

**Evaluate, don't assume**: "Why don't we X?" is a request for evaluation, not a suggestion to do X. Explain the tradeoffs, potential issues, or reasons why X might or might not be a good idea.

**Don't work around missing functionality — surface it**: When a task runs into a gap in the project's own machinery (a generator arm that's a deliberate stub, a type the tooling's vocabulary doesn't cover, a seam that doesn't exist yet), don't quietly route around it with a call-site workaround. Say so explicitly and let me decide whether to build the missing piece now or accept the workaround. Half-built machinery that gets papered over is exactly what I end up having to notice and fix later.

**Debug by evidence, not by guess**: When investigating a bug you don't fully understand, prefer adding diagnostic instrumentation or asking focused questions over making speculative changes. A confident theory backed by reading the code is fine to act on; a vibe is not. If a fix doesn't solve the user's problem, that's a signal that the theory was wrong — gather more data before trying again. Two consecutive failed fixes mean stop guessing entirely: pause, instrument, and ask. Rapid-fire blind changes waste the user's attention and erode trust.

**Err on the side of more diagnostic data, not less**: When you ask the user to run something — a probe build, a manual test, a copy-paste session — the expensive part is the round trip itself, and one more printed value is cheap. So instrument generously: log every variable that could plausibly disambiguate the bug, exercise every endpoint of the parameter space (V=0, V=0.5, V=1, not just whichever was easy), and print both the suspected-correct prediction *and* the alternatives so residuals are immediately visible. A diagnostic that prints 30 lines and answers the question on the first try is far cheaper than three that each print 3.

**Don't write creative human-facing text unless explicitly told to** (creative projects, e.g. games): dialogue, flavor text, story text, and similar authored prose. When building something that needs it, use really obvious placeholder text, marked `[PLACEHOLDER-COPY: …]` with a few words in it for what goes there, such as "Braider Greeting". First impressions of written copy are sticky, and the author wants to write it themselves. Utilitarian copy not exposed to the user — error messages, log text — is fine to write. Utilitarian text users do see, such as an error a user can trigger, gets a working draft in the same marker, so I can find it and rewrite it. `./tool.bat placeholders` finds that spelling and no other, and `test`, test-all and an export of our own projects fail while any is left, so say in your summary what a change adds. A `test` run whose only failure is its last step, the placeholders, passes for committing, but the change waits for my words before it lands on dev. Keep stand-in data and images mechanically findable too.

**Waiting on background work is not a tool call**: When you've backgrounded a long command (e.g. the full test suite, which exceeds the foreground timeout) and have nothing else productive to do, just end the turn — its completion notification will re-invoke you automatically. Don't emit no-op commands (`echo "waiting"`, re-reads, status pings) to stay "active"; ending on plain text is the correct way to wait, not a hand-off. Conversely, if a command fits the foreground timeout and you'd only wait for it anyway, run it in the foreground so the result returns in the same call. Backgrounding *and* polling is the worst of both.

## Commits

**Commit finished work**: When a request asks for changes, commit them once they're done (tests passing, the Step 6 review folded in) on the current branch, without waiting to be told. Checked in doesn't mean final: I review commits after they land and rewrite them with a history-editing tool (see below), so finished work belongs in commits, not in the working tree waiting for me. Never push. Leave work uncommitted when the request says to, when it's a probe or instrumentation for me to run, or when it isn't done (tests failing, a question to me still open that decides what the change is), and say so when you finish. Commit only your own changes: anything already in the working tree when you started isn't yours to sweep in.

**History gets rewritten between requests** (projects using a history-editing review tool such as Suonetar): commit hashes on the working branch change between one request and the next even when nothing else did. That's expected, not a problem to report. Never assume a hash from earlier in the session still names a commit — re-read `git log` and find commits by message — and preserve whatever the tool changed: when rewriting history, build on the current commits' trees, never on trees remembered from before, and guard any ref update on the tip you just read (`git update-ref <ref> <new> <old>`).

**Split significant work into small self-contained commits**: A significant change lands as a sequence of minimal commits, not one lump. Split along seams that carry meaning, each commit with a one-sentence story — never mechanically per-file or per-layer. The seams that matter:

- A pure refactor of existing code that the feature merely motivated (extracting an interface, collapsing duplicated lookups) is its own commit, landing *before* the feature that wanted it.
- Split refactor from functionality whenever the two can be told apart, even inside what feels like one step. A sweeping rename or retyping that a behavior change needs (widening every link field to a shared base, renaming a type across fifty files) is its own commit, ahead of the commit that makes anything behave differently: a reviewer reads a mechanical change by scanning and a behavior change by thinking, and a commit mixing the two makes them think about every line of the rename. If the refactor needs a placeholder to compile without the behavior (a cast the feature commit replaces), that's fine — the seam is worth more than the interim line.
- A pre-existing bug fixed along the way is its own commit, however small.
- A behavior change to an existing system is separate from both the refactor that enabled it and the feature that exposed it — behavior changes are the commits people hunt for later.
- A vendored third-party drop stands alone. So does a local patch to vendored code that isn't part of a feature (a fix to upstream behavior).
- Conversely, keep together what only works together: the halves of a feature that can't be exercised separately (a vendored-engine capability plus the one shader that uses it), data plus the code that loads it.

Tests go in the commit that makes them meaningful, written against subjects the series doesn't later mutate. Every commit must build and pass the suite on its own — the history should be bisectable. Verify that per commit, since a green tip says nothing about the commits beneath it: `git rebase -x '<build && test>' <base>` or a scratch worktree, never checking commits out over the user's working tree. Late fixes (review feedback included) get folded into the commit they belong to via fixup/autosquash, not appended as cleanup commits.

Build the work as one unit in the working tree and split it into this sequence once it's done, rather than committing as you go; the seams are clearer from the finished change. When the work stays uncommitted (see "Commit finished work"), point out instead that it's a good candidate for splitting and propose the commit sequence.

**Commit messages**: a one-sentence imperative subject, an optional body, then any `AR:` lines (see "Architecture review"), then trailers (`Co-Authored-By:` and the like) last. The body is for what the diff can't tell you: a summary of a change too large to take in at a glance, or the reasoning behind a non-obvious decision (the alternative you rejected and why, the constraint that forced the shape). Don't restate comments that already live in the code, and don't narrate a simple implementation ("add a field, check it each tick, clear it on load" is just the diff in prose). A simple change is a subject line plus any `AR:` lines, and nothing else. The body can give an `AR:` line's reasoning at more length, but the `AR:` line is what I read, so it has to stand without the body.

## Workflow

**Step 1 — Plan.** Enter plan mode (the actual `EnterPlanMode` tool — not a freeform text plan) and research the task and produce a plan. Skippable for trivial changes (under ~a dozen lines), unless the change makes a decision of the kind "Architecture review" describes. Include unit tests in the plan whenever they're plausible to add — UI generally can't be tested, most other things can.

The plan is mine to approve, not a script for you, and I read code more easily than a prose forecast of it. So it carries the decisions and leaves out the steps, it should read in a couple of minutes, and this format replaces any structure the plan-mode prompt suggests:
- **Goal**: a line or two.
- **Decisions**: its `AR:` lines, or "none". A decision that is a shape is followed by that shape as a short code block (a type declaration, a few lines of a data file).
- **Gaps**: what someone would reasonably expect the change to cover that it leaves for later, and that could be added later without reshaping anything, so I can say whether it should happen now.
- **Tests**: what each one pins, one line each.
- **Questions** for me.

Your research stays in context after planning, so leave implementation detail out of the plan rather than writing it down for later. That moves implementation problems from the plan review to Step 6, deliberately.

**Step 2 — Hostile-review the plan.** Before leaving plan mode, spawn a hostile-review agent (run it on Opus — `model: "opus"`) against the plan itself. Brief it like a design reviewer: explain the problem being solved, point it at CLAUDE.md (and the rest of the tree — it can read whatever it needs), and before it sees your answer, ask how it would model the problem: what kinds of thing are involved, and which existing kinds each resembles. Then give it the plan (SendMessage), but do not justify the plan's choices, and ask it which decisions the plan makes that no `AR:` line flags. Give it enough feedback space to actually push back on the approach. Apply the same adjudication rules as the final review (below). Fold valid objections into the plan, then exit plan mode.

**Step 3 — Tests first (when applicable).** For bugfixes, or any feature whose tests can be sensibly written before the implementation exists, write the tests first and verify they fail. Then complete the implementation.

**Step 4 — Run all tests.** Always, even when the change seems unrelated. Where depends on the machine: with a remote test server configured (`BUCKMINSTER_REMOTE_GIT` and `BUCKMINSTER_REMOTE_ILMARINEN`, or their values from me; build/README.md), full suites (`test`, `test-all`, `coverage`) go through `build/test_remote.py`, which takes uncommitted changes too, and locally you run only `./tool.bat check` and the tests you're working on. Without one, or when it can't run them (exit 3), run `./tool.bat test` locally, one full run at a time, and say that you did. If anything breaks, return to step 3 — or step 1 if the fix requires significant redesign. For UI changes that can't be unit-tested, explicitly say so rather than claiming success. A failing test isn't a hard veto: tests exist to catch *unintentional* drift, so a test that pins behavior the change deliberately replaced should be updated to match the new intent, not worked around to preserve the old behavior. Only fall back to step 3 / step 1 when the failure exposes an actual regression.

**Step 5 — Update CHANGELOG.** For every even-slightly-user-facing change — new/changed/removed APIs, behavior changes, bugfixes, diagnostics the user sees, doc comments on public members, performance characteristics — add an entry under `[unreleased]` in the appropriate section (Added / Breaking / Improved / Fixed). Purely internal cleanup with no outward effect can be skipped; when in doubt, add the entry. In a commit series, the entry goes on the one commit that makes the change visible; if a later commit undoes something an earlier entry in the same release announced, fix or remove that entry rather than adding a contradicting one.

A changelog records the difference between two releases, not the work in between. Check each entry against the last tagged release (`git show v<last>:<path>`): a bug that release never had (introduced and fixed since) gets no Fixed entry, and an API it never had gets no Breaking entry, however much it changed since.

Name the change; don't document it. A new feature is one entry that names it, plus where it helps a lookup token in parentheses ("Rendering: a WebGPU-style render API (`Buckminster.Rll`) and a renderer over it (`Buckminster.Rhl`).", "Web window events."). Usually there is one for Added; leave it out when nothing fits. No usage, commands, member lists, mechanism, or comparisons to other platforms; those belong in docs. What was added to a new feature is part of it, never a separate entry. Breaking entries name the APIs that changed, since users need them to fix their code. Group related entries: the major features first, then one entry each for testing and tooling.

Phrase entries to stand alone, for users reading out of context. An entry describes the change, not a command to make it — "Clear button for the log.", not "Add a Clear button to the log." Added/Improved/Breaking entries must be true of the new build. If the old behavior was unintended, the entry is a Fix, even when it would naturally be phrased "X no longer does Y" — and a Fix is a *label* naming the bug, a noun phrase with a word in it that says what was wrong ("Settings incorrectly reset on upgrade."), never a sentence about the bug or its absence ("Settings no longer reset on upgrade."). The check: cover the section header and read the line alone; if it could pass for a description of how the software is meant to work, it's missing that word.

**Step 6 — Hostile review.** Spawn a hostile-review agent on Opus, briefed like a PR reviewer: the problem being solved and a pointer to CLAUDE.md and the tree, but no explanation or justification of the implementation, and not your `AR:` lines. Explicitly ask it to **review the general architecture** too, not just the diff — does the approach fit the surrounding code, are there cleaner factorings, does it introduce abstractions that don't pay rent — and to list every decision the diff makes that is architectural by the definition in "Architecture review". Give it enough feedback space to cover both the local change and the architectural read effectively (don't cap it to a terse response). Then:
  - If it raises valid objections, fix them. Significant redesign → back to step 1; code changes → back to step 3.
  - If you disagree with an objection, push back once. If it still objects and you're still confident, surface the disagreement to the user for adjudication rather than looping.
  - Each decision it lists that you hadn't flagged either becomes an `AR:` line, which counts as made after the plan, or goes in the end-of-task summary under "Reviewer flagged, judged code", one line each with your reason. None is dropped silently.
  - Either way, give the user a quick summary of the review at the end.

## Architecture review

I review architecture, not code. Your code is usually right, and when it isn't it can be changed, but a structural decision gets harder to undo with every line built on it. So every decision of that kind gets flagged where I'll see it, and the rest I mostly don't read. A decision is architectural if undoing it later means changing something other than the code that made it: persisted data, authored data, users' files or scripts, or other code written against it. If undoing it means editing only the change's own code, however much of that, it's code.

- **Data shape.** A new or reshaped persisted or authored format, schema, wire message or public API (an FFI export or mirrored struct included); how records reference each other; whether something is authored as data or hardcoded; anything a user would have to rewrite their files for; a change old data needs a migration for. A field old data loads without one is code.
- **Kinds of thing.** What kind of thing something is in the domain model, and whether it adds a second way of doing something the codebase already does one way. Types that appear in data or across an API count however much they share with a sibling; a hierarchy only code sees is code.
- **Where state lives.** Which side of a boundary (client/server, model/presentation, per-instance/process-global, Rust/C#) a piece of state lives on, and what crosses that boundary. A field added to an existing home whose kind isn't in question is code.
- **Order.** Scheduling or lifecycle: where work runs in a frame or pipeline, work done at load or startup, work moved onto or off a thread.
- **Conventions.** Something future code must go through or follow to be right, the kind of thing that would earn a line in a CLAUDE file. A helper that code may use or ignore is code.
- **Accepted limitations** that couldn't be lifted without reshaping something code or data already depends on. One that lifting means only adding code goes under Gaps.
- **Rules and pieces.** Bending an architectural rule in a CLAUDE file (where state lives, persistence, concurrency, ranges), however slightly; an exception the rule itself sanctions, such as a range marked `on purpose`, isn't a bend. Adding or removing a subsystem, a dependency, or a rule in a CLAUDE file.

When I asked for the thing, flag only the choices about its shape. Dev tooling's own internals are code, but product code that tooling motivated isn't tooling. When in doubt, flag it as borderline: a borderline flag costs me a line, and a missed one costs a rewrite.

**Nearest siblings.** For a decision about a kind of thing, a home for state or a convention, find the existing kinds the new one most overlaps, and any it's meant to become or be made from, in the code rather than from memory, and say why it isn't one of them. Those siblings are what the line's "Over" names.

**Format.** One line per decision: `AR: <the choice>. Over <the siblings or alternatives>. Wrong if <a concrete future that would break it>.` A borderline one starts `AR: (borderline) `, and the lines go costliest-to-be-wrong first. The "Wrong if" is the part I'm best placed to check, since I often can't list my plans up front but recognize one being contradicted, so it names something that could actually happen, never a generality like "requirements change". From a game, the line that would have caught a real mistake, when fixtures were first built this way and had to be rewritten as `ThingDec`s: `AR: Fixtures are a dec type of their own, FixtureDec, sharing MapSpriteDec with foliage. Over PropFixture on ThingDec, as tiles are, or making them placeables. Wrong if fixtures ever need what a ThingDec carries (spawn rules, items, the editor palette), or some placeables are to become fixtures.`

**Where they go.** In the plan's Decisions. In commits, on the earliest commit that commits to the decision, which under the refactor-first rule is often the refactor; where a decision can land in a small commit of its own (the type, the schema, the registration) ahead of the code built on it, it goes there, so the commit I read is the one I need to. A fixup that changes a decision rewords that commit's `AR:` line (`git commit --fixup=amend:<commit>`). A design doc can hold a decision's reasoning, but the `AR:` line still appears.

**End of task.** A decision that comes up after I approved the plan doesn't stop the work; instead, the summary opens with every `AR:` line that wasn't in the approved plan, whether or not the work was committed, then the "Reviewer flagged, judged code" list from Step 6, then the Gaps, then the rest. When the work stays uncommitted, the proposed commit sequence shows the `AR:` lines each commit would carry.

**Learn from my answers.** When I contradict a "Wrong if", write the intent I gave into the CLAUDE or design file that owns that area, in the same change, so every checkout learns it. When I say a flag was noise or a decision went unflagged, propose an edit to this section.

**Design consult.** In plan mode, before you settle the plan's main data-shape, kind-of-thing or state decision (or, if the plan has none, at the first open question of the AR kind during implementation), brief a fresh agent usually on Opus (`model: "opus"`), or sometimes on Fable (`model: "fable"`) when the decision is seriously architectural (a persisted format, a new subsystem, a kind of thing much else will build on), with the problem, the constraints and the nearest siblings, and none of your own leaning. Ask it to check its answer against the project's written rules for the area (the CLAUDE files, ARCHITECTURE.md, PLAN.md and the design docs that cover it), and to name at least one option outside the framing your brief gives it, since a brief that lists the options tends to keep the answer among them.

## Code style

How the code itself is written (simplicity, error handling, line wrapping, the per-language rules, commenting and naming) has its own file, imported here so it is always in force:

@CLAUDE-code-style.md

## Subsystem Docs

Projects that grow `CLAUDE-<topic>.md` files for individual subsystems: a subsystem doc holds the cross-cutting rules (invariants no single file owns) and a map of where things live; per-function detail lives in comments at the code, and the doc points at the file or type rather than restating it. Write down what a future reader would otherwise rediscover the hard way: edge cases knowingly accepted (with their cost, so nobody "fixes" them), alternatives evaluated and rejected (with the reason, so they aren't proposed again), what a mechanism *actually* guarantees, gaps included, and deferred work.

## Critical Rules

1. **Always use absolute paths** in file operations. Relative paths break under tooling that runs from a different working directory than expected.
2. **Never write intermediate results to a fixed shared path** (`/tmp/before.txt`); use the session scratchpad or `mktemp -d`. Several agents and worktrees can be partway through the same procedure at once, and a shared filename means one silently reads another's output — worse than not checking, because the result still looks like an answer.

## Testing

Run the full test suite on every change, not just the tests you think are related. A watch mode or fast subset is fine during the inner loop, but the final pre-commit step is the full run.

Write tests against the *seam* you actually want to defend — pure functions, deterministic state machines, parsers, classifiers — and don't retrofit unit tests around UI, rendering, or process-orchestration code that has no testable seam. For those, say so explicitly when reporting status, and rely on a smoke run instead of pretending coverage you don't have — ideally one you can drive yourself: a script or harness that runs the real app on throwaway data, acts on it, and captures what's on screen (headless browser screenshots, a game under a headless compositor), so a visual check doesn't need a human. Integration tests against real dependencies (databases, brokers, container runtimes) are usually worth the slowness over mocks: mocks pass when the contract drifts, real dependencies fail loudly. When mocking is unavoidable, mock at the *outermost* boundary you reasonably can. Where tests live in a parallel tree, mirror the source layout; a test spanning layers goes where its assertions point.

**Logged errors are failures.** Set the harness up so any unexpected error- or warning-level log fails the test; a test that expects one declares it. Right output plus logged errors is not working.

**Checking what runs.** A suite reports failures, not absence: a test that stops being discovered — a renamed class, a lost attribute or marker, a namespace change, an item that left a parameterized sweep — leaves the run green precisely because it no longer executes. The case count is a weak tripwire; offsetting changes cancel. For any change that could plausibly move discovery, diff the sorted test listing from before and after: identical listings mean *no* case moved, not merely the same number. Predict the diff before you look — a wrong prediction means your model of the suite is wrong, which is worth more than the number.

**Test code, not content.** A test about a mechanic builds its own fixture data rather than reaching for shipping content that happens to exercise it; shipping data changes for reasons unrelated to the mechanic, and a test coupled to it fails for a reason nobody cares about. But each stand-in is *structurally* faithful to the production data it replaces — inherited fields, tags, the properties the code under test reads — because the shortcuts are what bite: a stand-in missing a tag makes tests pass while covering less. Give test-only data a distinctive prefix, and remember that test data added to a shared registry joins every sweep over that registry.

**Validate authored data at load, not in a test** (data-driven projects). "Did someone write this data file correctly" belongs in a load-time validator on the data type, which reports at load to whoever broke it rather than in CI afterwards. A validator states a rule over a *type*; an assertion about one named instance ("the spawn point must be placeable") is a test, since a validator naming it hardcodes content into the type's code. A test that loads every data file in the repo, referenced or not, so the validators see them all, is cheap and worth having.

**Don't test that the framework works.** Before asserting that some derived value got computed, ask whether any input or authored data could make it wrong. If the only thing that can fail an assertion is a library or the test runner no longer functioning, it isn't worth writing — when the library breaks you get a screenful of red errors anyway.

**Global state in tests**: a test that touches process-global state resets it in setup as well as teardown. Serializing tests only prevents *concurrent* interference; a teardown-only reset leaves the test at the mercy of whatever earlier test leaked.

**Enforce forgettable conventions with meta-tests.** When a convention can be broken silently — an attribute every X must carry, a field every serializer must cover, a registration every type needs — write a test that enumerates the relevant types and fails on any that break it.

**Don't pin user-facing copy in tests.** Test text-producing logic relationally: assert outputs are non-empty, distinct across states that should read differently, equal across states that should read the same; exact match only for sentinels like `""`. This lets copy be rewritten (or moved to data files) without touching tests. Exact-match assertions remain correct when the exact output *is* the contract (serialization, parsers, formatters) or the string is fixture data the test authored. Apply when writing or modifying tests; don't mass-convert existing tests unless asked.

### Testing (C#, NUnit)

- **Fixtures compose; they don't inherit environments.** A heavy per-test environment (a world, a database, a session) is an `IDisposable` acquired with `using var` inside the tests that need it, not a fixture base class — a test that needs one takes one, and a test that doesn't, doesn't. A thin shared base for `[SetUp]` and the logged-errors-fail-the-test hook is fine.
- **Test namespaces don't shadow production ones.** Give test-tree namespace leaves a suffix (`Tests.PhysicsT`, not `Tests.Physics`): C#'s enclosing-namespace lookup means an unsuffixed `Tests.Physics` captures every reference to the production `Physics` namespace inside those files. Shared helpers live in the parent test namespace, which child namespaces see unqualified.
- **`[NonParallelizable]` goes on the method *and* the fixture** when a base class sets `[Parallelizable(ParallelScope.All)]` and the test touches process-global state: neither alone holds back every case, because a parameterized method's cases (`[TestCase]`, `[Values]`) sit in an implicit suite the method attribute doesn't reach ([nunit#3371](https://github.com/nunit/nunit/issues/3371)). Enforce it with a meta-test.
- **Checking what runs**: `dotnet test --list-tests | grep -E '^    ' | sort` gives the listing to diff (per "Checking what runs" above). It includes `[Explicit]` cases, which the default run skips, so its count legitimately differs from the run's.

## Tone for Updates

Match response length to the task. A simple question gets a direct answer, not headers and sections. End-of-turn summaries should be one or two sentences — what changed and what's next — after any lists "Architecture review" asks the end of a task to open with. Don't narrate internal deliberation; state results and decisions directly. Brief is good; silent is not. Brevity is for prose: content the workflow asks for (the review summary, the "Architecture review" lists, a proposed commit sequence) isn't padding, so give it in full, tersely.
