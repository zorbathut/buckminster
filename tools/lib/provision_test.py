"""Unit tests for the provisioning machinery: the install root and its worktree link, the user-wide opt-in, the prompts, the artifact installer, and the system-prerequisite pass."""

import io
import os
import pathlib
import re
import shutil
import stat
import subprocess
import sys
import tarfile
import tempfile
import unittest
import zipfile
from collections.abc import Callable
from unittest import mock

from lib import provision
from lib import toolchains
from lib import util


def _session(repo: str, interactive: bool = False, assume_yes: bool = False, answers: list[str] | None = None, runs: list[list[str]] | None = None, run_code: int = 0) -> provision.Session:
    pending = list(answers or [])
    asked: Callable[[str], str] = lambda prompt: pending.pop(0)

    def run(command: list[str]) -> int:
        if runs is not None:
            runs.append(command)
        return run_code

    return provision.Session(repo, interactive=interactive, assume_yes=assume_yes, ask=asked, run=run)


class _TempCache(unittest.TestCase):
    """Points the user cache at a temp dir, so the marker and the user-wide root are the test's own."""

    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory()
        self.home = self._temp.name
        # Patched as a function: macOS's root (~/Library/Caches) reads no environment variable, so patching XDG_CACHE_HOME wouldn't keep the tests off the user's real opt-in marker.
        patcher = mock.patch.object(provision, "user_cache_root", return_value=os.path.join(self.home, "cache", "buckminster"))
        patcher.start()
        self.addCleanup(patcher.stop)
        # A run under a git hook or `git rebase -x` inherits GIT_DIR and friends, which would aim the git commands here (and main_checkout's) at the enclosing repository: a `git init` there flips it to bare.
        for variable in [name for name in os.environ if name.startswith("GIT_")]:
            del os.environ[variable]
        self.addCleanup(self._temp.cleanup)
        # A plain directory, no git: its own main checkout.
        self.repo = os.path.join(self.home, "repo")
        os.makedirs(self.repo)
        # An install-scope override in the developer's environment would otherwise decide what the stored preference should.
        environment = mock.patch.dict(os.environ)
        environment.start()
        self.addCleanup(environment.stop)
        os.environ.pop(provision.SCOPE_ENV, None)
        # Prompts print; keep the test output to the runner's.
        quiet = mock.patch("sys.stdout", new_callable=io.StringIO)
        quiet.start()
        self.addCleanup(quiet.stop)


class InstallRoot(_TempCache):
    def test_a_tree_without_git_is_its_own_main_checkout(self) -> None:
        self.assertEqual(provision.local_root(self.repo), os.path.join(self.repo, provision.LOCAL_DIRNAME))

    def test_a_worktree_links_its_tools_to_the_main_checkouts(self) -> None:
        git = ["git", "-c", "user.name=t", "-c", "user.email=t@t", "-c", "init.defaultBranch=main"]
        subprocess.run(git + ["init", "-q", self.repo], check=True)
        subprocess.run(git + ["-C", self.repo, "commit", "-q", "--allow-empty", "-m", "x"], check=True)
        worktree = os.path.join(self.home, "worktree")
        subprocess.run(git + ["-C", self.repo, "worktree", "add", "-q", "--detach", worktree], check=True)
        self.assertEqual(os.path.realpath(provision.main_checkout(worktree)), os.path.realpath(self.repo))
        provision.ensure_worktree_link(worktree)
        link = os.path.join(worktree, provision.LOCAL_DIRNAME)
        self.assertEqual(os.path.realpath(link), os.path.realpath(os.path.join(self.repo, provision.LOCAL_DIRNAME)))
        # Idempotent: the invariant is checked every run.
        provision.ensure_worktree_link(worktree)

    def test_a_worktree_with_its_own_tools_dir_is_refused(self) -> None:
        git = ["git", "-c", "user.name=t", "-c", "user.email=t@t", "-c", "init.defaultBranch=main"]
        subprocess.run(git + ["init", "-q", self.repo], check=True)
        subprocess.run(git + ["-C", self.repo, "commit", "-q", "--allow-empty", "-m", "x"], check=True)
        worktree = os.path.join(self.home, "worktree")
        subprocess.run(git + ["-C", self.repo, "worktree", "add", "-q", "--detach", worktree], check=True)
        os.makedirs(os.path.join(worktree, provision.LOCAL_DIRNAME))
        with self.assertRaises(provision.Abort):
            provision.ensure_worktree_link(worktree)


class Locking(_TempCache):
    def test_the_lock_is_reentrant_within_a_session_and_keyed_by_real_path(self) -> None:
        session = _session(self.repo)
        root = provision.local_root(self.repo)
        os.makedirs(root)
        alias = os.path.join(self.home, "alias")
        provision.link_dir(alias, root)
        # An install inside an install (the wasm workload right after its SDK) takes the same root's lock again; without re-entrancy this hangs.
        with session.lock(root):
            with session.lock(alias):
                with session.lock(root):
                    pass
        # Released: a fresh session can take it.
        with _session(self.repo).lock(root):
            pass


class YesEnvironment(_TempCache):
    def test_only_1_means_yes_and_anything_else_is_refused(self) -> None:
        with mock.patch.dict(os.environ, {provision.YES_ENV: "1"}):
            self.assertTrue(provision.Session.from_environment(self.repo).assume_yes)
        with mock.patch.dict(os.environ, {provision.YES_ENV: "true"}):
            with self.assertRaises(provision.Abort):
                provision.Session.from_environment(self.repo)


class InstallScope(_TempCache):
    def _marker(self) -> str:
        return os.path.join(provision.user_cache_root(), "provision-user-wide")

    def test_storing_keeps_the_older_tools_marker_present_exactly_when_installs_go_user_wide(self) -> None:
        self.assertIsNone(provision.stored_scope())
        for scope in [provision.Scope.USER, provision.Scope.LOCAL, provision.Scope.SYSTEM, provision.Scope.LOCAL]:
            provision.store_scope(scope)
            self.assertEqual(provision.stored_scope(), scope)
            self.assertEqual(os.path.exists(self._marker()), scope is not provision.Scope.LOCAL)

    def test_a_marker_an_older_tool_left_reads_as_user(self) -> None:
        os.makedirs(provision.user_cache_root())
        open(self._marker(), "w").close()
        self.assertEqual(provision.stored_scope(), provision.Scope.USER)

    def test_a_stored_value_that_isnt_a_scope_is_refused(self) -> None:
        os.makedirs(provision.user_cache_root())
        with open(provision.scope_file(), "w") as handle:
            handle.write("user-wide\n")
        with self.assertRaises(provision.Abort):
            provision.stored_scope()

    def test_a_stored_preference_answers_without_asking(self) -> None:
        provision.store_scope(provision.Scope.SYSTEM)
        self.assertEqual(_session(self.repo, interactive=True, answers=[]).preference(), provision.Scope.SYSTEM)

    def test_the_override_wins_over_the_stored_preference_and_is_never_stored(self) -> None:
        provision.store_scope(provision.Scope.LOCAL)
        os.environ[provision.SCOPE_ENV] = "user"
        self.assertEqual(_session(self.repo, interactive=True, answers=[]).preference(), provision.Scope.USER)
        self.assertEqual(provision.stored_scope(), provision.Scope.LOCAL)
        os.environ[provision.SCOPE_ENV] = "user-wide"
        with self.assertRaises(provision.Abort):
            _session(self.repo).preference()

    def test_an_interactive_run_asks_once_and_stores_every_answer(self) -> None:
        for answer, scope in [("s", provision.Scope.SYSTEM), ("user", provision.Scope.USER), ("", provision.Scope.LOCAL)]:
            for stored in [provision.scope_file(), self._marker()]:
                if os.path.exists(stored):
                    os.remove(stored)
            session = _session(self.repo, interactive=True, answers=["x", answer])
            self.assertEqual(session.preference(), scope)
            self.assertEqual(session.preference(), scope)
            self.assertEqual(provision.stored_scope(), scope)

    def test_without_a_terminal_installs_go_local_unasked_and_unstored(self) -> None:
        self.assertEqual(_session(self.repo, interactive=False, answers=[]).preference(), provision.Scope.LOCAL)
        self.assertEqual(_session(self.repo, interactive=True, assume_yes=True, answers=[]).preference(), provision.Scope.LOCAL)
        self.assertIsNone(provision.stored_scope())

    def test_the_install_root_is_local_only_under_a_local_preference(self) -> None:
        for scope, root in [(provision.Scope.LOCAL, provision.local_root(self.repo)), (provision.Scope.USER, provision.user_cache_root()), (provision.Scope.SYSTEM, provision.user_cache_root())]:
            provision.store_scope(scope)
            self.assertEqual(_session(self.repo).install_root(), root)

    def test_the_bootstrap_reads_the_override_then_the_stored_preference_then_local(self) -> None:
        self.assertEqual(provision.bootstrap_scope(), provision.Scope.LOCAL)
        provision.store_scope(provision.Scope.USER)
        self.assertEqual(provision.bootstrap_scope(), provision.Scope.USER)
        os.environ[provision.SCOPE_ENV] = "system"
        self.assertEqual(provision.bootstrap_scope(), provision.Scope.SYSTEM)


def _route(scope: provision.Scope, found: str | None, installed: list[provision.Scope]) -> provision.Route:
    def install(session: provision.Session) -> str:
        installed.append(scope)
        return f"installed-{scope.value}"

    return provision.Route(scope, lambda: found, install)


class Routes(_TempCache):
    def test_the_first_route_to_find_it_wins_and_nothing_installs(self) -> None:
        installed: list[provision.Scope] = []
        routes = [_route(provision.Scope.SYSTEM, None, installed), _route(provision.Scope.LOCAL, "local-copy", installed), _route(provision.Scope.USER, "user-copy", installed)]
        self.assertEqual(provision.resolve(_session(self.repo), "test-item", routes), "local-copy")
        self.assertEqual(installed, [])

    def test_it_installs_at_the_preferred_scope_when_the_item_can(self) -> None:
        for scope in provision.Scope:
            provision.store_scope(scope)
            installed: list[provision.Scope] = []
            provision.resolve(_session(self.repo), "test-item", [_route(other, None, installed) for other in provision.Scope])
            self.assertEqual(installed, [scope])

    def test_else_at_the_nearest_scope_the_item_can_and_the_more_local_of_two_as_near(self) -> None:
        cases = [
            (provision.Scope.SYSTEM, [provision.Scope.LOCAL, provision.Scope.USER], provision.Scope.USER),
            (provision.Scope.LOCAL, [provision.Scope.USER, provision.Scope.SYSTEM], provision.Scope.USER),
            (provision.Scope.LOCAL, [provision.Scope.SYSTEM], provision.Scope.SYSTEM),
            (provision.Scope.USER, [provision.Scope.SYSTEM, provision.Scope.LOCAL], provision.Scope.LOCAL),
        ]
        for preference, scopes, expected in cases:
            route = provision.nearest_route([_route(scope, None, []) for scope in scopes], preference)
            self.assertIsNotNone(route)
            assert route is not None
            self.assertIs(route.scope, expected)

    def test_a_route_that_can_only_find_is_passed_over_for_installing(self) -> None:
        installed: list[provision.Scope] = []
        provision.store_scope(provision.Scope.SYSTEM)
        routes = [provision.Route(provision.Scope.SYSTEM, lambda: None, None), _route(provision.Scope.LOCAL, None, installed)]
        provision.resolve(_session(self.repo), "test-item", routes)
        self.assertEqual(installed, [provision.Scope.LOCAL])
        with self.assertRaises(provision.Abort):
            provision.resolve(_session(self.repo), "test-item", routes[:1])

    def test_a_system_install_under_another_preference_says_there_is_no_alternative(self) -> None:
        prompts: dict[provision.Scope, str] = {}
        for scope in [provision.Scope.LOCAL, provision.Scope.SYSTEM]:
            provision.store_scope(scope)
            runner = _InstallingRunner()
            out = io.StringIO()
            with mock.patch("sys.stdout", out):
                provision.require(provision.Session(self.repo, interactive=True, assume_yes=False, ask=lambda prompt: "i", run=runner.run), [runner.prerequisite("pkg")], "pacman")
            prompts[scope] = out.getvalue()
        # The same prompt, with the reason added.
        self.assertTrue(prompts[provision.Scope.LOCAL].startswith(prompts[provision.Scope.SYSTEM].rstrip("\n").rsplit("\n", 1)[0]))
        self.assertGreater(len(prompts[provision.Scope.LOCAL]), len(prompts[provision.Scope.SYSTEM]))


def _missing(name: str, packages: dict[str, tuple[str, ...]], installed: list[bool]) -> provision.Prerequisite:
    """A prerequisite that is absent until its install command runs (`installed[0]` flips)."""
    return provision.Prerequisite(name=name, purpose="testing", present=lambda: installed[0], packages=packages, manual=f"[manual {name}]")


class _InstallingRunner:
    """A fake package manager: running a prerequisite's install command makes that prerequisite present."""

    def __init__(self) -> None:
        self.commands: list[list[str]] = []
        self._installed: set[str] = set()

    def prerequisite(self, name: str) -> provision.Prerequisite:
        return provision.Prerequisite(name=name, purpose="testing", present=lambda: name in self._installed, packages={"pacman": (name,)})

    def run(self, command: list[str]) -> int:
        self.commands.append(command)
        self._installed.add(command[-1])
        return 0


class SystemPrerequisites(_TempCache):
    def test_install_commands_come_from_the_package_table(self) -> None:
        prerequisite = _missing("x", {"pacman": ("a", "b"), "apt-get": ("c",), "dnf": ("d",)}, [False])
        with mock.patch("os.geteuid", return_value=1000, create=True):
            self.assertEqual(provision.install_command(prerequisite, "pacman"), ["sudo", "pacman", "-S", "--needed", "--noconfirm", "a", "b"])
            self.assertEqual(provision.install_command(prerequisite, "apt-get"), ["sudo", "apt-get", "install", "-y", "--no-install-recommends", "c"])
            self.assertEqual(provision.install_command(prerequisite, "dnf"), ["sudo", "dnf", "install", "-y", "d"])
        with mock.patch("os.geteuid", return_value=0, create=True):
            self.assertEqual(provision.install_command(prerequisite, "apt-get"), ["apt-get", "install", "-y", "--no-install-recommends", "c"])
        self.assertIsNone(provision.install_command(prerequisite, "zypper"))
        self.assertIsNone(provision.install_command(prerequisite, None))

    def test_homebrew_installs_without_sudo(self) -> None:
        prerequisite = _missing("x", {"brew": ("a", "b")}, [False])
        with mock.patch("os.geteuid", return_value=1000, create=True):
            self.assertEqual(provision.install_command(prerequisite, "brew"), ["brew", "install", "a", "b"])

    def test_install_all_latches_for_the_run(self) -> None:
        runner = _InstallingRunner()
        answers = ["l"]
        session = provision.Session(self.repo, interactive=True, assume_yes=False, ask=lambda prompt: answers.pop(0), run=runner.run)
        provision.require(session, [runner.prerequisite("one"), runner.prerequisite("two")], "pacman")
        # One answer covered both installs.
        self.assertEqual(answers, [])
        self.assertEqual(len(runner.commands), 2)

    def test_abort_stops_the_run(self) -> None:
        session = _session(self.repo, interactive=True, answers=["a"])
        with self.assertRaises(provision.Abort):
            provision.require(session, [_missing("one", {"pacman": ("one",)}, [False])], "pacman")

    def test_without_a_terminal_it_fails_with_the_command_as_instructions(self) -> None:
        runs: list[list[str]] = []
        session = _session(self.repo, interactive=False, runs=runs)
        with self.assertRaises(provision.Abort) as caught:
            provision.require(session, [_missing("one", {"apt-get": ("pkg-one",)}, [False])], "apt-get")
        self.assertIn("apt-get install -y --no-install-recommends pkg-one", str(caught.exception))
        self.assertEqual(runs, [])

    def test_the_yes_env_installs_without_asking(self) -> None:
        runner = _InstallingRunner()

        def ask(prompt: str) -> str:
            raise AssertionError(f"asked {prompt!r} despite assume_yes")

        session = provision.Session(self.repo, interactive=False, assume_yes=True, ask=ask, run=runner.run)
        provision.require(session, [runner.prerequisite("one")], "pacman")
        self.assertEqual(len(runner.commands), 1)

    def test_an_install_that_leaves_it_missing_fails(self) -> None:
        session = _session(self.repo, assume_yes=True)
        with self.assertRaises(provision.Abort):
            provision.require(session, [_missing("one", {"dnf": ("pkg",)}, [False])], "dnf")

    def test_no_way_to_install_fails_with_the_manual_text_and_never_guesses(self) -> None:
        runs: list[list[str]] = []
        session = _session(self.repo, assume_yes=True, runs=runs)
        with self.assertRaises(provision.Abort) as caught:
            provision.require(session, [_missing("one", {"pacman": ("pkg",)}, [False])], "zypper")
        self.assertIn("[manual one]", str(caught.exception))
        self.assertEqual(runs, [])

    def test_present_prerequisites_are_left_alone(self) -> None:
        runs: list[list[str]] = []
        provision.require(_session(self.repo, runs=runs), [_missing("one", {"pacman": ("pkg",)}, [True])], "pacman")
        self.assertEqual(runs, [])


def _zip_with_executable(path: str, probe: str) -> None:
    with zipfile.ZipFile(path, "w") as bundle:
        info = zipfile.ZipInfo(probe)
        info.external_attr = (stat.S_IFREG | 0o755) << 16
        bundle.writestr(info, "#!/bin/sh\n")


class Artifacts(_TempCache):
    def _artifact(self, archive: str, probe: str, digest: str | None = None, finish: Callable[[str], None] | None = None) -> provision.Artifact:
        asset = provision.Asset(url=pathlib.Path(archive).as_uri(), probe=probe, finish=finish)
        return provision.Artifact(name="thing", version="1.0", assets={provision.platform_key(): asset}, unsupported="[unsupported]", sha256=None if digest is None else (lambda _: digest))

    def test_installs_locally_keeping_the_executable_bit(self) -> None:
        archive = os.path.join(self.home, "thing.zip")
        _zip_with_executable(archive, "thing-1.0/bin/thing")
        dest = provision.resolve_artifact(_session(self.repo), self._artifact(archive, os.path.join("thing-1.0", "bin", "thing")))
        self.assertEqual(dest, os.path.join(provision.local_root(self.repo), "thing", "1.0"))
        self.assertTrue(os.access(os.path.join(dest, "thing-1.0", "bin", "thing"), os.X_OK))
        # Nothing left staged beside it.
        self.assertEqual(os.listdir(os.path.dirname(dest)), ["1.0"])

    def test_an_existing_user_wide_install_is_used_rather_than_installing(self) -> None:
        existing = os.path.join(provision.user_cache_root(), "thing", "1.0", "probe")
        os.makedirs(os.path.dirname(existing))
        open(existing, "w").close()
        artifact = self._artifact(os.path.join(self.home, "absent.zip"), "probe")
        self.assertEqual(provision.resolve_artifact(_session(self.repo), artifact), os.path.dirname(existing))

    def test_a_user_wide_opt_in_installs_into_the_user_cache(self) -> None:
        provision.store_scope(provision.Scope.USER)
        archive = os.path.join(self.home, "thing.zip")
        _zip_with_executable(archive, "probe")
        dest = provision.resolve_artifact(_session(self.repo), self._artifact(archive, "probe"))
        self.assertEqual(dest, os.path.join(provision.user_cache_root(), "thing", "1.0"))

    def test_a_finish_step_changes_the_install_before_it_is_in_place(self) -> None:
        archive = os.path.join(self.home, "thing.zip")
        _zip_with_executable(archive, "probe")

        def finish(staged: str) -> None:
            self.assertFalse(os.path.exists(os.path.join(os.path.dirname(staged), "1.0")))
            open(os.path.join(staged, "finished"), "w").close()

        dest = provision.resolve_artifact(_session(self.repo), self._artifact(archive, "probe", finish=finish))
        self.assertTrue(os.path.exists(os.path.join(dest, "finished")))

    def test_a_failing_finish_step_leaves_nothing_installed(self) -> None:
        archive = os.path.join(self.home, "thing.zip")
        _zip_with_executable(archive, "probe")

        def finish(staged: str) -> None:
            raise provision.Abort("no")

        with self.assertRaises(provision.Abort):
            provision.resolve_artifact(_session(self.repo), self._artifact(archive, "probe", finish=finish))
        self.assertEqual(os.listdir(os.path.join(provision.local_root(self.repo), "thing")), [])

    def test_a_checksum_mismatch_is_refused_and_cleaned_up(self) -> None:
        archive = os.path.join(self.home, "thing.zip")
        _zip_with_executable(archive, "probe")
        with self.assertRaises(provision.Abort):
            provision.resolve_artifact(_session(self.repo), self._artifact(archive, "probe", digest="0" * 64))
        self.assertEqual(os.listdir(os.path.join(provision.local_root(self.repo), "thing")), [])

    def test_a_matching_checksum_installs(self) -> None:
        archive = os.path.join(self.home, "thing.zip")
        _zip_with_executable(archive, "probe")
        provision.resolve_artifact(_session(self.repo), self._artifact(archive, "probe", digest=provision.sha256_of(archive)))

    def _tagged_repository(self, marker: str) -> str:
        """A git repository whose tag 1.0 holds `marker`, and whose later commit doesn't, so a build of the tag can tell."""
        repository = os.path.join(self.home, "upstream")
        os.makedirs(repository)
        git = ["git", "-c", "user.name=t", "-c", "user.email=t@t", "-c", "init.defaultBranch=main"]
        subprocess.run([*git, "init", "-q"], cwd=repository, check=True)
        with open(os.path.join(repository, "marker"), "w", encoding="utf-8") as handle:
            handle.write(marker)
        subprocess.run([*git, "add", "marker"], cwd=repository, check=True)
        subprocess.run([*git, "commit", "-q", "-m", "tagged"], cwd=repository, check=True)
        subprocess.run([*git, "tag", "1.0"], cwd=repository, check=True)
        with open(os.path.join(repository, "marker"), "w", encoding="utf-8") as handle:
            handle.write("after the tag")
        subprocess.run([*git, "commit", "-q", "-a", "-m", "later"], cwd=repository, check=True)
        return pathlib.Path(repository).as_uri()

    def _source_build(self, repository: str, script: str) -> provision.Artifact:
        build = provision.SourceBuild(repository=repository, commands=lambda source, tree: [[sys.executable, "-c", script, tree]], tools=(), keep=("bin",), probe=os.path.join("bin", "thing"))
        return provision.Artifact(name="thing", version="1.0", assets={provision.platform_key(): build}, unsupported="[unsupported]")

    def test_a_source_build_builds_the_tag_and_keeps_only_what_it_names(self) -> None:
        # The build copies the checkout's marker to bin/thing, and leaves scratch beside it that the install must not keep.
        script = "import os, sys; os.makedirs(os.path.join(sys.argv[1], 'bin')); os.makedirs(os.path.join(sys.argv[1], 'scratch')); open(os.path.join(sys.argv[1], 'bin', 'thing'), 'w').write(open('marker').read())"
        dest = provision.resolve_artifact(_session(self.repo), self._source_build(self._tagged_repository("at the tag"), script))
        self.assertEqual(dest, os.path.join(provision.local_root(self.repo), "thing", "1.0"))
        with open(os.path.join(dest, "bin", "thing"), encoding="utf-8") as handle:
            self.assertEqual(handle.read(), "at the tag")
        self.assertEqual(os.listdir(dest), ["bin"])
        # The checkout and the build dir are gone with the staging.
        self.assertEqual(os.listdir(os.path.dirname(dest)), ["1.0"])

    @unittest.skipIf(sys.platform == "win32", "the fake tool is a shell script")
    def test_a_source_build_runs_a_tool_the_machine_lacks_from_its_download_and_one_it_has_from_path(self) -> None:
        archive = os.path.join(self.home, "test-tool.zip")
        with zipfile.ZipFile(archive, "w") as bundle:
            info = zipfile.ZipInfo("sub/buckminster-test-tool")
            info.external_attr = 0o755 << 16
            bundle.writestr(info, '#!/bin/sh\nmkdir -p "$1/bin" && echo downloaded > "$1/bin/thing"\n')
        tool = provision.Artifact(name="test-tool", version="1.0", assets={provision.platform_key(): provision.Asset(url=pathlib.Path(archive).as_uri(), probe=os.path.join("sub", "buckminster-test-tool"))}, unsupported="[unsupported]")
        build = provision.SourceBuild(repository=self._tagged_repository("x"), commands=lambda source, tree: [["buckminster-test-tool", tree]], tools=(provision.BuildTool("buckminster-test-tool", tool),), keep=("bin",), probe=os.path.join("bin", "thing"))
        artifact = provision.Artifact(name="thing", version="1.0", assets={provision.platform_key(): build}, unsupported="[unsupported]")
        thing = os.path.join(provision.resolve_artifact(_session(self.repo), artifact), "bin", "thing")
        with open(thing, encoding="utf-8") as handle:
            self.assertEqual(handle.read(), "downloaded\n")
        # Its own copy, once the machine has one.
        path = os.path.join(self.home, "path")
        os.makedirs(path)
        own = os.path.join(path, "buckminster-test-tool")
        with open(own, "w", encoding="utf-8") as handle:
            handle.write('#!/bin/sh\nmkdir -p "$1/bin" && echo own > "$1/bin/thing"\n')
        os.chmod(own, 0o755)
        shutil.rmtree(provision.local_root(self.repo))
        with mock.patch.dict(os.environ, {"PATH": os.pathsep.join([path, os.environ["PATH"]])}):
            provision.resolve_artifact(_session(self.repo), artifact)
        with open(thing, encoding="utf-8") as handle:
            self.assertEqual(handle.read(), "own\n")
        self.assertFalse(os.path.exists(os.path.join(provision.local_root(self.repo), "test-tool")))

    def test_a_failed_source_build_is_refused_and_cleaned_up(self) -> None:
        with self.assertRaises(provision.Abort):
            provision.resolve_artifact(_session(self.repo), self._source_build(self._tagged_repository("x"), "import sys; sys.exit(3)"))
        self.assertEqual(os.listdir(os.path.join(provision.local_root(self.repo), "thing")), [])

    def test_a_source_build_that_made_nothing_it_should_keep_is_refused(self) -> None:
        with self.assertRaisesRegex(provision.Abort, "bin"):
            provision.resolve_artifact(_session(self.repo), self._source_build(self._tagged_repository("x"), "pass"))
        self.assertEqual(os.listdir(os.path.join(provision.local_root(self.repo), "thing")), [])

    def test_a_source_build_without_its_probe_is_refused(self) -> None:
        script = "import os, sys; os.makedirs(os.path.join(sys.argv[1], 'bin'))"
        with self.assertRaises(provision.Abort):
            provision.resolve_artifact(_session(self.repo), self._source_build(self._tagged_repository("x"), script))
        self.assertEqual(os.listdir(os.path.join(provision.local_root(self.repo), "thing")), [])

    def _installer(self, script: str) -> provision.Artifact:
        """An Artifact whose installer is a Python script given the dir to install into, run as the program it would be: POSIX only, for its shebang."""
        program = os.path.join(self.home, "setup")
        with open(program, "w", encoding="utf-8") as handle:
            handle.write(f"#!{sys.executable}\nimport os, sys\ninto = sys.argv[2]\n{script}\n")
        installer = provision.Installer(url=pathlib.Path(program).as_uri(), arguments=lambda into: ["--root", into], keep=(os.path.join("Bin", "layer.json"),), probe=os.path.join("Bin", "layer.json"))
        return provision.Artifact(name="thing", version="1.0", assets={provision.platform_key(): installer}, unsupported="[unsupported]")

    @unittest.skipIf(sys.platform == "win32", "the fake installer runs through its shebang")
    def test_an_installer_installs_and_the_install_keeps_only_what_it_names(self) -> None:
        script = "os.makedirs(os.path.join(into, 'Bin')); os.makedirs(os.path.join(into, 'Tools')); open(os.path.join(into, 'Bin', 'layer.json'), 'w').write('kept')"
        dest = provision.resolve_artifact(_session(self.repo), self._installer(script))
        with open(os.path.join(dest, "Bin", "layer.json"), encoding="utf-8") as handle:
            self.assertEqual(handle.read(), "kept")
        self.assertEqual(os.listdir(dest), ["Bin"])
        self.assertEqual(os.listdir(os.path.dirname(dest)), ["1.0"])

    @unittest.skipIf(sys.platform == "win32", "the fake installer runs through its shebang")
    def test_a_failed_installer_or_one_missing_a_kept_file_is_refused_and_cleaned_up(self) -> None:
        for script in ("sys.exit(3)", "os.makedirs(os.path.join(into, 'Bin'))"):
            with self.assertRaises(provision.Abort):
                provision.resolve_artifact(_session(self.repo), self._installer(script))
            self.assertEqual(os.listdir(os.path.join(provision.local_root(self.repo), "thing")), [])

    def test_an_incomplete_install_is_replaced(self) -> None:
        dest = os.path.join(provision.local_root(self.repo), "thing", "1.0")
        os.makedirs(os.path.join(dest, "leftover"))
        archive = os.path.join(self.home, "thing.zip")
        _zip_with_executable(archive, "probe")
        self.assertEqual(provision.resolve_artifact(_session(self.repo), self._artifact(archive, "probe")), dest)
        self.assertEqual(sorted(os.listdir(dest)), ["probe"])

    @unittest.skipUnless(sys.platform.startswith("linux"), "zip symlink entries become real symlinks on POSIX")
    def test_zip_symlinks_stay_symlinks(self) -> None:
        archive = os.path.join(self.home, "links.zip")
        with zipfile.ZipFile(archive, "w") as bundle:
            bundle.writestr("pkg/Versions/A/lib", "data")
            link = zipfile.ZipInfo("pkg/Versions/Current")
            link.external_attr = (stat.S_IFLNK | 0o777) << 16
            bundle.writestr(link, "A")
        into = os.path.join(self.home, "out")
        provision.extract(archive, into)
        current = os.path.join(into, "pkg", "Versions", "Current")
        self.assertTrue(os.path.islink(current))
        self.assertEqual(os.readlink(current), "A")

    def test_an_asset_keeping_members_unpacks_only_those(self) -> None:
        archive = os.path.join(self.home, "sdk.tar.gz")
        source = os.path.join(self.home, "sdk-source")
        for member in ("sdk/lib/layer.so", "sdk/share/layer.json", "sdk/bin/tool"):
            os.makedirs(os.path.dirname(os.path.join(source, member)), exist_ok=True)
            with open(os.path.join(source, member), "w", encoding="utf-8") as handle:
                handle.write(member)
        with tarfile.open(archive, "w:gz") as bundle:
            bundle.add(os.path.join(source, "sdk"), arcname="sdk")
        asset = provision.Asset(url=pathlib.Path(archive).as_uri(), probe=os.path.join("sdk", "share", "layer.json"), keep=("sdk/share/layer.json", "sdk/lib/layer.so"))
        artifact = provision.Artifact(name="thing", version="1.0", assets={provision.platform_key(): asset}, unsupported="[unsupported]")
        dest = provision.resolve_artifact(_session(self.repo), artifact)
        kept = sorted(os.path.relpath(os.path.join(root, name), dest).replace(os.sep, "/") for root, _, names in os.walk(dest) for name in names)
        self.assertEqual(kept, ["sdk/lib/layer.so", "sdk/share/layer.json"])

    def test_an_archive_missing_a_kept_member_is_refused(self) -> None:
        archive = os.path.join(self.home, "thing.zip")
        _zip_with_executable(archive, "probe")
        asset = provision.Asset(url=pathlib.Path(archive).as_uri(), probe="probe", keep=("probe", "absent"))
        artifact = provision.Artifact(name="thing", version="1.0", assets={provision.platform_key(): asset}, unsupported="[unsupported]")
        with self.assertRaises(provision.Abort):
            provision.resolve_artifact(_session(self.repo), artifact)
        self.assertEqual(os.listdir(os.path.join(provision.local_root(self.repo), "thing")), [])

    def test_an_archive_missing_its_probe_is_refused(self) -> None:
        archive = os.path.join(self.home, "thing.zip")
        _zip_with_executable(archive, "elsewhere")
        with self.assertRaises(provision.Abort):
            provision.resolve_artifact(_session(self.repo), self._artifact(archive, "probe"))


def _conda_package(path: str, members: dict[str, bytes | None], prefix: str) -> None:
    """A conda package of `members`, a None one as a symlink: a zip holding its metadata and, under `prefix`, a zstd-compressed tarball."""
    tarball = io.BytesIO()
    with tarfile.open(fileobj=tarball, mode="w") as bundle:
        for name, contents in members.items():
            info = tarfile.TarInfo(name)
            if contents is None:
                info.type, info.linkname = tarfile.SYMTYPE, "elsewhere"
            else:
                info.size = len(contents)
            bundle.addfile(info, None if contents is None else io.BytesIO(contents))
    with zipfile.ZipFile(path, "w") as package:
        package.writestr("metadata.json", "{}")
        package.writestr(f"{prefix}test-package-1.0-0.tar.zst", provision.zstd_module().compress(tarball.getvalue()))


class CondaPackages(_TempCache):
    def setUp(self) -> None:
        super().setUp()
        self.package = os.path.join(self.home, "test-package-1.0-0.conda")
        self.into = os.path.join(self.home, "into")
        os.makedirs(self.into)

    def test_only_the_wanted_files_are_unpacked(self) -> None:
        _conda_package(self.package, {"Library/bin/layer.json": b"kept", "Library/bin/layer.pdb": b"left"}, prefix="pkg-")
        # Python 3.10.11, the last 3.10 with a Windows installer, has no data filter; newer ones have it hidden here.
        if hasattr(tarfile, "data_filter"):
            self.addCleanup(setattr, tarfile, "data_filter", tarfile.data_filter)
            del tarfile.data_filter
        provision.extract(self.package, self.into, ("Library/bin/layer.json",))
        self.assertEqual([name for _, _, files in os.walk(self.into) for name in files], ["layer.json"])
        with open(os.path.join(self.into, "Library", "bin", "layer.json"), "rb") as handle:
            self.assertEqual(handle.read(), b"kept")

    def test_a_package_without_its_tarball_is_refused(self) -> None:
        _conda_package(self.package, {"layer.json": b"kept"}, prefix="info-")
        with self.assertRaises(provision.Abort):
            provision.extract(self.package, self.into, ("layer.json",))

    def test_a_wanted_entry_that_is_no_regular_file_is_refused(self) -> None:
        _conda_package(self.package, {"layer.json": None}, prefix="pkg-")
        with self.assertRaises(provision.Abort):
            provision.extract(self.package, self.into, ("layer.json",))

    def test_an_install_missing_a_wanted_file_is_refused(self) -> None:
        _conda_package(self.package, {"layer.json": b"kept"}, prefix="pkg-")
        asset = provision.Asset(url=pathlib.Path(self.package).as_uri(), probe="layer.json", keep=("layer.json", "absent"))
        artifact = provision.Artifact(name="thing", version="1.0", assets={provision.platform_key(): asset}, unsupported="[unsupported]")
        with self.assertRaisesRegex(provision.Abort, "absent"):
            provision.resolve_artifact(_session(self.repo), artifact)


def _sharing_violation() -> PermissionError:
    """The error Windows raises deleting a file another process holds open, made on any platform."""
    error = PermissionError(13, "The process cannot access the file because it is being used by another process")
    error.winerror = 32  # pyright: ignore[reportAttributeAccessIssue]
    return error


class RanProgramRemoval(unittest.TestCase):
    def setUp(self) -> None:
        sleep = mock.patch.object(provision.time, "sleep")
        sleep.start()
        self.addCleanup(sleep.stop)

    def test_a_program_held_open_for_a_moment_is_deleted_once_released(self) -> None:
        with mock.patch.object(provision, "_file_holders", return_value="holder.exe (pid 1)"), mock.patch.object(provision.os, "remove", side_effect=[_sharing_violation(), _sharing_violation(), None]) as remove:
            provision.remove_ran_program("program.exe")
        self.assertEqual(remove.call_count, 3)

    def test_a_program_held_past_the_deadline_is_refused(self) -> None:
        with mock.patch.object(provision, "_RAN_PROGRAM_HOLD_SECONDS", -1.0), mock.patch.object(provision, "_file_holders", return_value="holder.exe (pid 1)"), mock.patch.object(provision.os, "remove", side_effect=_sharing_violation()):
            with self.assertRaises(provision.Abort):
                provision.remove_ran_program("program.exe")

    @unittest.skipUnless(sys.platform == "win32", "only Windows refuses to delete a file held open")
    def test_the_refusal_names_the_process_holding_the_program(self) -> None:
        with tempfile.TemporaryDirectory() as home:
            program = os.path.join(home, "program.exe")
            with open(program, "wb") as held, mock.patch.object(provision, "_RAN_PROGRAM_HOLD_SECONDS", -1.0):
                with self.assertRaises(provision.Abort) as refusal:
                    provision.remove_ran_program(program)
                held.close()
        self.assertIn(f"pid {os.getpid()}", str(refusal.exception))

    def test_any_other_refusal_is_raised_at_once(self) -> None:
        with mock.patch.object(provision.os, "remove", side_effect=PermissionError(13, "Access is denied")) as remove:
            with self.assertRaises(PermissionError):
                provision.remove_ran_program("program.exe")
        self.assertEqual(remove.call_count, 1)


class CondaLockFiles(unittest.TestCase):
    def _lock(self, lines: list[str]) -> str:
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        path = os.path.join(temp.name, "test.lock")
        with open(path, "w", encoding="utf-8") as handle:
            handle.write("\n".join(lines) + "\n")
        return path

    def test_a_lock_lists_each_package_with_its_checksum_skipping_the_header_and_comments(self) -> None:
        path = self._lock(["# test comment", "@EXPLICIT", "", f"https://example.invalid/a-1-0.conda#sha256:{'a' * 64}"])
        self.assertEqual(provision.read_conda_lock(path), [provision.LockedPackage("https://example.invalid/a-1-0.conda", "a" * 64)])

    def test_a_package_without_its_checksum_is_refused(self) -> None:
        for line in ["https://example.invalid/a-1-0.conda", f"https://example.invalid/a-1-0.conda#{'a' * 32}", "https://example.invalid/a-1-0.conda#sha256:abc"]:
            with self.assertRaises(provision.Abort):
                provision.read_conda_lock(self._lock(["@EXPLICIT", line]))


@unittest.skipIf(sys.platform.startswith("win"), "the fake installer is a shell script")
class CondaLocks(_TempCache):
    """A CondaLock install with a fake installer: a script that links by creating the prefix with a marker file, or fails."""

    def _artifact(self, installer_exit: int, finish: Callable[[str], None], package_digest: str | None = None) -> provision.Artifact:
        package = os.path.join(self.home, "test-package-1.0-0.conda")
        with open(package, "wb") as handle:
            handle.write(b"test package")
        lock = os.path.join(self.home, "test.lock")
        with open(lock, "w", encoding="utf-8") as handle:
            handle.write(f"@EXPLICIT\n{pathlib.Path(package).as_uri()}#sha256:{package_digest or provision.sha256_of(package)}\n")
        # The installer, already installed locally: `create ... --prefix <dir> ...` makes <dir> with a marker, then exits as told.
        installer = provision.Artifact(name="test-installer", version="1.0", assets={provision.platform_key(): provision.Asset(url="file:///absent", probe="installer")}, unsupported="[unsupported]")
        script = os.path.join(provision.local_root(self.repo), "test-installer", "1.0", "installer")
        os.makedirs(os.path.dirname(script))
        with open(script, "w", encoding="utf-8") as handle:
            handle.write(f'#!/bin/sh\nwhile [ "$1" != "--prefix" ]; do shift; done\nmkdir -p "$2" && touch "$2/linked"\nexit {installer_exit}\n')
        os.chmod(script, 0o755)
        asset = provision.CondaLock(lock=lock, installer=installer, installer_executable="installer", finish=finish, probe="probe")
        return provision.Artifact(name="test-conda", version="1.0", assets={provision.platform_key(): asset}, unsupported="[unsupported]")

    def _left_beside(self) -> list[str]:
        return sorted(os.listdir(os.path.join(provision.local_root(self.repo), "test-conda")))

    def test_it_links_finishes_the_staged_install_and_renames_it_into_place(self) -> None:
        finished: list[str] = []

        def finish(staged: str) -> None:
            finished.append(staged)
            self.assertTrue(os.path.exists(os.path.join(staged, "linked")))
            open(os.path.join(staged, "probe"), "w").close()

        dest = provision.resolve_artifact(_session(self.repo), self._artifact(0, finish))
        self.assertEqual(dest, os.path.join(provision.local_root(self.repo), "test-conda", "1.0"))
        self.assertTrue(os.path.exists(os.path.join(dest, "probe")))
        self.assertNotEqual(finished, [dest])
        self.assertEqual(self._left_beside(), ["1.0"])

    def test_a_package_whose_checksum_differs_is_refused_and_nothing_stays(self) -> None:
        with self.assertRaises(provision.Abort):
            provision.resolve_artifact(_session(self.repo), self._artifact(0, lambda staged: None, package_digest="0" * 64))
        self.assertEqual(self._left_beside(), [])

    def test_an_installer_failure_is_refused_and_nothing_stays(self) -> None:
        with self.assertRaises(provision.Abort):
            provision.resolve_artifact(_session(self.repo), self._artifact(1, lambda staged: None))
        self.assertEqual(self._left_beside(), [])

    def test_a_finish_that_makes_no_probe_is_refused_and_nothing_stays(self) -> None:
        with self.assertRaises(provision.Abort):
            provision.resolve_artifact(_session(self.repo), self._artifact(0, lambda staged: None))
        self.assertEqual(self._left_beside(), [])


class BuildScriptAgreement(unittest.TestCase):
    """webgpu-sys's build.rs resolves wgpu-native for bare cargo runs and must look where the tool installs it."""

    def test_build_rs_names_the_same_roots(self) -> None:
        with open(os.path.join(util.repo_root(), "src", "webgpu-sys", "build.rs"), "r", encoding="utf-8") as handle:
            source = handle.read()
        local = re.search(r'const LOCAL_DIRNAME: &str = "([^"]+)";', source)
        name = re.search(r'const ARTIFACT_NAME: &str = "([^"]+)";', source)
        simulator = re.search(r'const ARTIFACT_NAME_IOS_SIMULATOR: &str = "([^"]+)";', source)
        assert local is not None and name is not None and simulator is not None
        self.assertEqual(local.group(1), provision.LOCAL_DIRNAME)
        self.assertEqual(name.group(1), toolchains.wgpu_native_artifact().name)
        self.assertEqual(simulator.group(1), toolchains.wgpu_native_ios_simulator_artifact().name)
        # The user cache root's last component; the platform dirs above it mirror user_cache_root's.
        self.assertEqual(os.path.basename(provision.user_cache_root()), "buckminster")
        self.assertIn('root.join("buckminster")', source)


if __name__ == "__main__":
    unittest.main()
