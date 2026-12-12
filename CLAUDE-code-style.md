# Code style

How code in this repository is written. CLAUDE.md imports this file; its workflow, commit and architecture-review rules (`AR:` lines included) are referred to here by their section names there.

## Coding Guidelines

Every rule here has exceptions, but they're rare and justified. You can depart from one when you can say why in a line, and you say it where the departure lives: a comment at the site, the commit body, or an `AR:` line if it's architectural. If you can't state the reason, follow the rule. A rule that says "never" or "banned" means its exceptions are rarer still, so flag one with an `AR:` line however small it is.

**KISS / YAGNI / MVP**: Write the simplest code that solves the current problem. Don't build abstractions, features, or speculative generality that aren't immediately needed. Three similar lines are better than a premature abstraction, as long as they could change independently; lines that must change together get one home however short they are (see "Derive, don't hand-list").

**Upstream workarounds are tracked in WAITING.md**: a workaround or pin that waits on someone else's fix or release (an upstream merge, a release, a toolchain change) gets a `WAITING.md` entry in the same change, saying what it waits on, how to check, and what to undo, and the change that removes the workaround removes the entry. The list is reviewed monthly, so an entry whose check is vague goes stale unnoticed.

**No internal backwards compatibility**: Remove stubs and dead code completely. If something is unused or being replaced, delete it outright — don't leave shims, renamed `_unused` vars, `// removed` comments, or compatibility re-exports behind. The git history is the backwards compatibility. The exception is persisted user data — savegames, user documents, any on-disk format users hold: data written by an old version must still load, however ancient. (A library's published API is the same kind of boundary; decide per project.)

**Persisted formats**: Design them so older files load with no shim — key fields by name, make additions optional, treat lists the format depends on as append-only; a change that can't meet that comes with a migration. Anything the loader refuses, the writer (and any editor) must refuse first: a file that saves fine and then never loads is the worst outcome. Files a human will diff should be diff-stable — stable identifiers rather than positional or encounter-order names, sorted emission, a shape independent of incidental structure — so they diff by what the author changed, not by what moved.

**Error handling**:
- Don't add excessive or preemptive error handling. Trust internal code and framework guarantees; only validate at system boundaries (user input, external APIs, files).
- **Silent error handling is banned.** Never swallow exceptions or ignore error conditions; an empty `catch` is a bug. If something fails, it must be reported (via the project's logging facility) or thrown.
- **So are silent fallbacks.** Unsupported input is refused with an actionable message, never quietly handled by doing the nearest thing that is supported. A lookup over a closed vocabulary raises on an unknown key rather than guessing; user-authored config rejects keys nothing reads, so a misspelled override can't silently do nothing; a check that can't gather its evidence fails rather than passes. Loading old persisted user data is the one place that carries on past what it can't resolve, dropping it with a logged error, which is reported rather than silent.
- **An expected race is not an error.** A stale request the design anticipates — a double-click, a late click under lag, an undo arriving after the stack emptied — is dropped quietly, with a comment at the drop site saying it's expected. Input an honest client can never produce is an error: refuse it and warn.
- **Distinguish bugs from user mistakes.** A user's bad input gets a specific, helpful error, not a generic error message or 500-equivalent; reserve "internal error" for actual bugs and infrastructure failures. Ask of each new exception: "Can a user trigger this through normal usage?" For a CLI, that's one user-error exception type the entry point prints as a bare message; everything else propagates with a full stack trace.

**Don't hand-wrap lines**: One thought, one line — however long. Editors soft-wrap; you don't need to. The only exceptions are distinct paragraphs in a comment (separated by a **blank line**, not just a `\n`) and structurally-aligned expressions (one argument per line, one chained call per line). A multi-sentence single-thought comment is still one line. "It reads better wrapped" is not an exception — that's the rule talking.

**Composition over inheritance**: Prefer building behavior out of small composable pieces (functions, components, properties, modules) over deep class hierarchies. Inheritance is a tool, not a default.

**Data-driven where it pays**: When a category of behavior is open-ended (content, configuration, content variants), prefer data files and a small interpreter over hardcoded code paths. When it's closed and unlikely to grow, just write the code.

**Derive, don't hand-list**: When several places need the same set, order, or convention — what an operation touches and what undo restores, what a panel lists and what the renderer draws, the filename a writer mints and the one a reader expects — compute it once from the real source and build every consumer from it, so they agree by construction. When two pieces of code must agree but genuinely can't share code, a test pins them together.

**No parallel arrays**: Stored state that describes one thing across lockstep-indexed arrays — `rects[i]`, `labels[i]`, `edits[i]` — is one list of a type with those fields. Lockstep collections drift: nothing ties their lengths or order together, so a writer that forgets one leaves the rest describing the wrong element. Exceptions are a layout something outside the code dictates (a library call that takes separate arrays, columnar storage) and a function's scratch (a visited array), which isn't stored state.

**Global mutable state belongs to no instance**: Before making a mutable field static (or global, or a singleton's), ask: if this process held several independent instances at once — sessions, documents, worlds, test cases — possibly on several threads, is this field still correct? If not, it's a parameter or a local; if plumbing it through is tedious, that tedium is the whole point. The test turns on where the value came from, not how long it lives. It passes for load-time-immutable data, caches whose key fully determines their value, and process infrastructure outside the model (logging, profiling, telemetry, command-line options, debug toggles). It fails for anything derived from instance state, however long-lived: accumulators, "A computes it, B reads it" handoffs, latches, dirty flags, pending-work queues, memoized answers the key doesn't capture. The same ban covers mutable fields on anything process-shared — loaded definitions, prototypes, templates, nodes of a shared tree. These bugs surface far from their cause, and in tests as order-dependent failures, since each test gets a fresh instance but not a fresh static.

**Never depend on an unspecified order**: Hash-set and dictionary iteration, reflection member order, directory listings, registries documented as unordered — none may leak into anything observable: assigned ids, serialized output, side-effect order, test expectations. Sort by a stable key first. Indices derived from such an order are fine as a process-local cache key, never persisted or compared across machines. In tests, a fixture that needs "a thing with some property" names one rather than taking the first match.

**State the invariant, not a hook on the transition**: When some state must not exist while a mode is off, enforce it as a check on the condition at each tick or entry point ("mode off and X exists → remove X") rather than as cleanup on the off-transition. The off state is reachable many ways — another actor flips it, a generic toggle bypasses your exit path, saved state loads with it already off, a late event lands after the edge — and an edge hook misses some of them.

**Ranges are half-open**: Any internal range, interval, or rectangle means `[start, end)`, so adjacent ranges don't double-count their shared edge and `[a, b)` ∪ `[b, c)` is exactly `[a, c)`. A function that genuinely needs `[closed, closed]` converts at the call site — not via the range type, shared utilities, or a bool flag. Where ranges partition space, an internal `[closed, closed]` is presumed a bug. Where nothing is partitioned (a tolerance band whose whole point is that both ends count, a join where coincident vertices must meet), a deliberate `[closed, closed]` is allowed, marked `on purpose: <reason>` at the site. That's the general pattern for any rule whose deviations are presumed bugs: an unmarked deviation is the bug, and the exceptions are found by grepping the tag rather than listed in these rules, where the list would go stale.

### Style (C#)

**Always use braces**: Always include `{}` for `if`, `else`, `for`, `foreach`, `while`, etc., even for single-line bodies.
```csharp
// Good
if (condition)
{
    return;
}

// Bad
if (condition) return;
if (condition)
    return;
```

**Avoid expression-bodied members (`=>`)**: Prefer block bodies with explicit `return` statements for methods and properties. Expression bodies obscure control flow.
```csharp
// Good
public int GetValue()
{
    return value;
}

// Bad
public int GetValue() => value;
```

**Usings**: Where implicit usings are disabled, all `using` directives must be explicit and alphabetized at the top of each file.

### Build Settings and Pitfalls (C#)

**Member hiding is a build error**: set `<WarningsAsErrors>CS0108;CS0114</WarningsAsErrors>` in each project. A member that meant to override but hides instead is a silent dispatch bug.

**Serialized coroutine/iterator state** (projects that save it): a local whose scope spans a `yield return` can be hoisted into the compiler-generated state machine and then gets serialized with it. Confine locals that must not be captured (component references, handles) to a bare `{ }` block that closes before the `yield`.

**`[ThreadStatic]` doesn't rescue global state** (see "Global mutable state belongs to no instance" above): when one thread serves many instances over its life, thread-local is still cross-instance. It is for scratch buffers cleared on entry and abandoned before returning, never for carrying a value from one top-level call into the next.

### Default Parameters and Overloads (C#)

The deciding axis is the *nature of the parameter*, not the mechanism. A default parameter is the right tool for a conceptually optional thing; an overload is for a signature that is genuinely different, not "a default parameter wearing a funny hat."

- **A new parameter the function genuinely needs is mandatory.** Add it without a default and update the call sites. Don't reflexively give every new parameter a default value just to avoid touching callers — that's the main thing this rule exists to prevent.
- **A default value is for a *conceptually optional* parameter** — one with a principled "absent" value: a nullable callback or override (`Action onDone = null`, `Func<T, bool> filter = null`), or a natural identity like `double steepness = 1.0`. It is *not* for an arbitrary tuning constant that merely happens to suit most callers — something like `attemptsPerIteration = 30` should be mandatory or a named constant, not a default.
- **Overloads are for genuinely different signatures** — different parameter *types* or *shapes* that can't collapse into one signature (`Lerp(float …)` vs `Lerp(double …)`; `From(Vector2)` vs `From(float x, float y)`), or a meaningfully different operation. Do not write an overload pair whose only difference is that one omits a trailing optional argument — use a default parameter instead. (For example, `Sigmoid(x)` + `Sigmoid(x, steepness)` should collapse to one `Sigmoid(double x, double steepness = 1.0)` — the natural-identity case above.)
- **A behavior-switching bool may be a default-`false` parameter only when it's a rider on the same operation** — the result is the same kind of thing, the flag just tweaks a side aspect, and it's almost always off ("sweep, *and while you're at it* ignore platforms": `Sweep(…, bool ignorePlatforms = false)`). When the flag changes *what the function fundamentally means* — the question it answers — it shouldn't be a flag: make it a separate, differently-named function, or handle it at the call site. Name any split function category first, per Naming below.
- **Hard exception**: compiler-attribute parameters (`[CallerFilePath]`, `[CallerLineNumber]`, `[CallerMemberName]`) must be default parameters — there is no overload form, so these don't count against the rule.

**Error handling (C#)**: on top of the general rule above, an empty `catch` is a bug — report via the project's logging facility or rethrow.

### Parameters (Rust)

Rust has neither default parameters nor overloads, but the spirit of the C# default-parameter rule applies: don't reach for `Option<T>` parameters or builder methods to paper over a parameter the function genuinely needs — make it mandatory and update the call sites. Reserve `Option<T>` parameters for things with a principled "absent" value (an optional callback, an optional override), not for tuning constants that merely happen to suit most callers.

**Error handling (Rust)**: on top of the general rule above, don't discard `Result`s (`let _ = fallible()`, `.ok()` used to drop an error) — propagate with `?`, handle explicitly, or log.

**Style (Rust)**: braces are enforced at the language level; beyond that, follow rustfmt and clippy defaults. The general "don't hand-wrap lines" rule applies to comments — one thought, one line.

### Python (tooling)

**Default parameters (Python)**: the C# default-parameter rule carries over — a parameter the function genuinely needs is mandatory, a default is for a principled "absent" value (`on_done=None`) or natural identity (`steepness=1.0`), never for a tuning constant that merely suits most callers, and a behavior-switching bool is a default-`False` parameter only when it's a rider on the same operation. Never use a mutable default (`def f(items=[])`) — use `None` and materialize inside.

**Error handling (Python)**: on top of the general rule above, a bare `except:` (or `except Exception: pass`) is a bug. If something fails, it must be reported via the project's logging facility or raised.

## Commenting

A comment earns its place by saying something the code cannot: a non-obvious "why", a subtle constraint, a surprising choice or tradeoff — or signposting the flow of a long linear process. A one-line summary of what the next chunk of a long function is doing ("Accumulate the asymptotes" over ten lines of dense math) is genuinely useful, and often cleaner than extracting that chunk into a function called exactly once. A comment that restates what the name or a single line of code already makes plain is noise.

**Write for a reader who never saw the old code.** A comment that earns its place only by contrast with a previous version — reassuring that a value isn't what it once meant, noting the code no longer does X, explaining that something is "now" done differently — is history in disguise. The tell: it answers a question a fresh reader would never think to ask (nobody wonders whether a `0` expectation is "really a skip" unless they know it once was). State only what's true now, and delete the rest. The exception is history that constrains the present — a warning against a change someone might actually make ("don't revert this to the double-precision form; it loses the low bits at fixed-point scale") or a deliberate deviation to reconcile later. That is a load-bearing *why*, not nostalgia; the test is whether the history guards against a real regression or merely explains away a non-question. Police this mainly in your own new comments; by the asymmetry below, don't strip others' on suspicion alone.

**Adding — be conservative, but signpost freely.** Don't narrate the obvious: a `bool allowFlips` field needs no `// when false, flipping is disabled`. Reach first for self-explanatory code, and comment the part code can't carry — usually the *why*. The exception is flow signposting in long procedures, where a sparse trail of one-line "what next" headers is a real readability win; use them. One good line beats a paragraph. Don't reference the current task or fix ("added for the Y flow", "handles the case from issue #123"), and generally not callers ("used by X") — those belong in the commit message and rot as the codebase evolves. The exception is a function that exists solely as a hack for one caller's sake: say so, and name the caller.

**Removing — be generous about keeping.** Existing comments are there for a reason. If one is out of date or actively misleading, fix or remove it; otherwise leave it alone, even if it explains the "what" or you wouldn't have written it yourself. The asymmetry is deliberate: conservative about adding your own, generous about keeping others'.

**One explanation, one home.** A substantive explanation belongs in exactly one place: a variable's purpose at the variable, not at every site that assigns it; a function's purpose at the function, not at every call point. Copies drift — silently, and in the direction that costs you, because the copy that grew the extra clause is rarely the one you read. The home has to be a site that actually *owns* the fact: "we deliberately poll this every frame to keep the stroke alive" is the calling tool's choice, not the input helper's, and parking it on the helper makes it false for the callers that don't do that. Most bad picks come from moving a caller's policy onto the callee like that: check the other callers before you move anything, and if they'd disagree with the comment, it isn't theirs. When the same paragraph wants to be in two places, that's usually a code duplication telling you about itself — collapse the code: one function, one comment.

**Pointers are an addendum, never a replacement.** A complete, site-specific comment comes *first*, then an appended `See CLAUDE-X.md "Section"`. Point at a stable named section in a markdown doc, not at another source file: a bare "see `OtherType.Member`" makes the reader leave to learn anything at all, and rots the moment that member moves. If a long explanation genuinely serves several code sites, its home is a `CLAUDE-*.md` section and each site keeps its own local half.

**Before deleting a duplicate, diff the copies** — code or comment. They have usually drifted, and the survivor you picked is often missing a clause. Fold what's unique into the survivor, or leave both. That drift is the argument for the rule, not an exception to it.

**Not duplication** — leave these repeated: doc comments (`///`, docstrings, JSDoc) on distinct public members, which are per-member IDE tooltips; vendored doc text mirroring upstream; and short one-line flow signposts in parallel implementations, where a cross-reference costs the reader more than the repetition does. Identical doc blocks on two near-clone *types*, though, are evidence the types should share an implementation — that's the code-collapse case wearing a doc comment.

**Local patches to vendored code** are wrapped in a project-tagged pair of comments carrying the **same** short description — `// XX BEGIN - Fix: <description>` … `// XX END - Fix: <description>` — so patches can be grepped as pairs and reapplied on the next upstream merge.

## Naming

**C# conventions**: PascalCase for public members, types, and static fields; camelCase for private/protected fields and parameters; `I` prefix for interfaces (e.g., `IComponent`).

**C# test method names** use `_` to separate distinct phrases — subject, case, expectation (`Sqrt_NegativeInput_Throws`) — and run together when there's only one phrase (`DoesTheThing`). The underscore is standing in for a namespace; it groups a file's tests by what they're about.

**Rust conventions**: snake_case for functions/variables/modules, PascalCase for types/traits/enum variants, SCREAMING_SNAKE_CASE for constants. Follow rustfmt and clippy defaults.

**Category-instance prefix**: When a name combines a category with an instance, put the category first so related names group alphabetically and the category reads as the classification. `SpawnerBurst`, `ShapeRadial`, `AttackStart()` — not `BurstSpawner`, `RadialShape`, `StartAttack()`. The category is the "kind of thing"; the instance is the specific variant. Apply this to types, functions, files, and config keys alike.

**Conversions name the result first**: a public static conversion is `YFromX(x)` (Rust `y_from_x`, or `Y::from_x` when the result is `Self`), never `XToY(x)`, so it reads like the result's constructor or a `FromSrgb` factory. The rule covers statics only: a conversion called on a value (a C# instance or extension method, a Rust method taking `self`) stays `x.ToY()`. `./tool.bat check` refuses a public static named result-last (tools/lib/conventions.py).
