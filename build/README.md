# Remote test runs

`build/test_remote.py` runs a `tool.bat` command, by default `test-all`, on an ilmarinen worker against a snapshot of your working tree or of a given commit. It prints the output as a local run would and brings back the run's outputs: failure dumps, and the coverage report of `-- coverage`. Its value is taking the heavy suite off your machine and running many at once: queue one run per commit of a series and wait for them all.

```sh
python3 build/test_remote.py --git <snapshot repository> --ilmarinen <server URL>                     # test-all on the working tree
python3 build/test_remote.py --git ... --ilmarinen ... --commit HEAD~2                              # test-all on a commit, as committed
python3 build/test_remote.py --git ... --ilmarinen ... -- test                                       # another tool.bat command line
```

`--git` and `--ilmarinen` can come from `$BUCKMINSTER_REMOTE_GIT` and `$BUCKMINSTER_REMOTE_ILMARINEN` instead. Neither has a default, since this repository's own remotes are public: the snapshot repository must be a private one, and nothing is ever pushed to `origin`.

Run it with plain `python3`, not through `tool.bat`, and in the background: a run outlasts most foreground timeouts.

**Exit codes:**
- **0:** the command passed.
- **1:** it failed or timed out.
- **2:** what you asked for can't run, so nothing was pushed: a commit that doesn't exist, a command or a `build/Dockerfile` the tested tree doesn't have, or a tree a snapshot can't carry (a shallow clone, a submodule).
- **3:** infrastructure. That covers ilmarinen, the worker's provisioning, this client, and a job an hour past the timeout. It says nothing about your code: run the command locally.
- **130:** interrupted. The job is cancelled.

## Using it

- **What gets tested.** Without `--commit`, the working tree is tested, untracked (but not ignored) files included. The snapshot is taken first, and once the client prints `snapshot taken; the working tree is free to change`, you can edit or check out something else. With `--commit REV`, the commit is tested exactly as committed, and the working tree, index and refs are never touched.
- **Testing a series.** Start one `--commit` run per commit, each in the background. Jobs queue on the server, and the runs proceed in parallel across the workers. A queued job waits however long it takes; the timeout starts only once it runs.
- **Output.** The command's output is printed with worker paths (`/workspace/…`) mapped back to your checkout. The job log and the run's outputs (every `golden-failures/`, `smoke-failures/` and `coverage-report/` directory, with their paths in the checkout) land under `~/.cache/buckminster-test-remote/runs/`, or `--out DIR`. Their location is printed at the end, and runs older than a week are pruned.
- **Cold workers.** A worker's first run builds everything from nothing (toolchains, native, wasm, .NET), which can take most of an hour. Later runs reuse its workspace.
- **Where it ran.** The workers may include your own machine; the client says when a job lands there.

## How it works

1. **Snapshot.** The client writes the tested tree to a temporary index, adds this directory's `test-remote.csx`, `worker.py` and `.dockerignore` and the tested tree's own `build/Dockerfile` under `.ilmarinen-remote/`, and commits it on top of the tested commit. The `tool.bat` command line rides in the commit message. The harness is the client's own, but the image is the tested tree's, whose Dockerfile lists what its provisioner needs. So any commit with a `build/Dockerfile` can be tested, whatever the client's checkout is at; one from before that file existed (a731ece5) is refused, as is a tree that already has `.ilmarinen-remote/`.
2. **Push.** The tested commit is force-pushed to the snapshot repository's `snapshot-base`, which keeps the history referenced there between runs. The snapshot then goes to a throwaway `ilmarinen/<host>/<worktree>/<UTC stamp>-<nonce>` branch. Snapshot branches older than two days, which a run killed too hard to clean up left behind, are swept at each run's start. Two days, not less, because a branch must outlive its job's time in the queue.
3. **Trigger.** The client triggers the pipeline, checking first that the pipeline builds the repository it pushed to. The trigger is never retried. Once the job exists, an unreachable server or a 404 (a redeploy) is waited out for up to an hour.
4. **On the worker,** `test-remote.csx` runs in the persistent workspace `buckminster-test-remote`:
   - It builds the image from `.ilmarinen-remote/` alone, tagged by the Dockerfile's hash, so trees with different Dockerfiles don't retag each other's images. They do share the workspace's caches, which is safe only while every Dockerfile has the same base image, as all have so far: cargo doesn't notice that the system libraries under its outputs changed. Before the base changes, the workspace needs a name per base image, filled in from the tested Dockerfile as the image's tag is.
   - In that image, `worker.py`:
     1. removes stray untracked files, old outputs, and whatever ignored output the tested commit's own build guard reports as uncovered (`buildguard.uncovered_outputs`), which another branch's run built there;
     2. runs `./tool.bat provision --resolve <command>`, which installs every toolchain the command needs, the pinned Rust included, so that a download failing is reported as infrastructure. NuGet's package restore still happens inside the command, so a NuGet outage reads as a failure. A commit from before `--resolve` existed skips this step, so its provisioning failures read as the command's;
     3. runs the command under a 90-minute timeout, killing its whole process group when it runs out;
     4. writes `result.json`, carrying test-all's timing record when the command wrote one (`BUCKMINSTER_TIMING_RECORD`), and the provisioning seconds;
     5. packs the outputs into `out.tar.gz`.
   - The job saves both as artifacts, the verdict first.
   - A failing command is still a successful job; the job's status says only whether the infrastructure worked.
5. **Verdict.** The client follows the log for display only and takes the verdict from `result.json`. It files the timing record into the main checkout's `.timings/` with a sidecar naming the tested commit and the worker (ARCHITECTURE.md "Where test-all's time goes"), or says why there is none.
6. **Cleanup** runs in `finally`, with signals ignored: cancel the job if it's still running, then delete the snapshot branch.

The image (`Dockerfile`) bakes in every system package, and jobs never install any, since they run as the worker's own user, which isn't always root. A package missing from the image fails the provisioning phase, naming it.

Caches persist as ignored paths in the workspace:
- `.tools/`, `src/target/` and the tool's venv;
- cargo's registry and NuGet's packages, under `.ilmarinen-cache/`.

`HOME` stays ilmarinen's ephemeral `/tmp`.

## Registering

The server needs a repository entry for the snapshot repository and a pipeline. Both are registered once, through the server's API:

1. **The snapshot repository:** a private, empty repository you can push to over SSH.
2. **A repository entry:** `POST <server>/api/repositories` with `{"name": "buckminster", "repoUrl": "<HTTPS URL of the snapshot repository>", "gitToken": "<a token that can read it>"}`. Workers clone over HTTPS with the token.
3. **The pipeline:** `POST <server>/api/pipelines` with `{"name": "buckminster_test_remote", "repositoryId": "<id>", "ref": "snapshot-base", "scriptPath": ".ilmarinen-remote/test-remote.csx", "notificationPolicy": 2}`, plus a `"priority"` of your server's choosing. `notificationPolicy` 2 is None, so red runs notify nobody.

`ref` must name an existing branch. Push any commit to `snapshot-base` before registering, or let a first run's base push create it.

## Tests

`build/test_remote_test.py` runs in `./tool.bat check`. It covers:
- the snapshot and its overlay;
- the pushes and the sweep, against a local bare repository;
- the client's run, against a fake server;
- the worker's command line, timeout, cleaning and output packing.

`tools/lib/toolchains_test.py` checks that the image lists every static system prerequisite the provisioner knows.
