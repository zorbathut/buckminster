"""Serves a project's web build, published as a web variant, until Ctrl+C.

It builds what the project's web executable needs, generates the Buckminster project in <project-dir>, publishes its web executable as the web build variant the flags name (tools/lib/webvariant.py), and serves the page until Ctrl+C. Static files only: the page needs no server side (docs/wasm-toolchain.md "Deployment shape"), though a threaded page must be served cross-origin isolated."""

import functools
import http.server
import os
import sys

from lib import buildguard
from lib import buildtargets
from lib import cli
from lib import projectgen
from lib import shadergen
from lib import toolchains
from lib import util
from lib import wasmnative
from lib import webthreads
from lib import webvariant

# What this command resolves before it starts (toolchains.ensure_toolchains); `./tool.bat provision --resolve serve` reads it too.
NEEDS = toolchains.BUILD
# How much of this command holds the tree against killed builds (tools/lib/buildguard.py): the build and publish, not the serving.
BUILD_GUARD = buildguard.Scope.PHASES


class _Handler(http.server.SimpleHTTPRequestHandler):
    # Never cached: a rebuilt page must not run against a stale cached runtime.
    def end_headers(self) -> None:
        self.send_header("Cache-Control", "no-store")
        super().end_headers()


class _HandlerIsolated(_Handler):
    def end_headers(self) -> None:
        for name, value in webvariant.ISOLATION_HEADERS:
            self.send_header(name, value)
        super().end_headers()


def _port(text: str) -> int:
    if not text.isdigit():
        raise cli.UsageError(f"<port> is a number, not '{text}'")
    return int(text)


PROJECT_DIR = cli.Positional("project-dir", "the directory holding the project's project.xml, relative to where you ran the tool", cli.text)
_DEFAULT_PORT = 8000
PORT = cli.OptionalPositional("port", f"the port to serve on ({_DEFAULT_PORT} without it)", _port)
FLAGS = tuple(cli.Flag(flag, "picks the web variant, together with the other flags (the variants are listed above)") for flag in webvariant.FLAGS)
_VARIANTS = "; ".join(f"{variant.name}: {' '.join(variant.flags + ([webthreads.ALLOW.name] if variant.threads else [])) or 'no flags'}" for variant in webvariant.ALL)
CLI = cli.Command(doc=f"{__doc__}\n\nThe web variants, and the flags that pick each: {_VARIANTS}.", arguments=(PROJECT_DIR, PORT, *FLAGS, webthreads.ALLOW), installs=True)


def run(arguments: cli.Arguments) -> None:
    try:
        variant = webvariant.from_flags([flag.name for flag in FLAGS if arguments[flag]])
    except webvariant.VariantError as error:
        raise cli.UsageError(str(error)) from error
    try:
        webthreads.check(variant, "a web build with --threads isn't safe yet", "Serve it without --threads", allowed=arguments[webthreads.ALLOW])
    except webthreads.ThreadsError as error:
        print(f"Error: {error}")
        sys.exit(1)
    invocation_dir = os.environ.get("BUCKMINSTER_INVOCATION_DIR")
    if invocation_dir is None:
        raise RuntimeError("BUCKMINSTER_INVOCATION_DIR is not set -- run this via ./tool.bat serve, which records the directory it was invoked from")
    project_dir = os.path.abspath(os.path.join(invocation_dir, arguments[PROJECT_DIR]))
    given_port = arguments[PORT]
    port = _DEFAULT_PORT if given_port is None else given_port
    tc = toolchains.ensure_toolchains(NEEDS)
    # What the variant's web executable needs from scons (buildtargets.executable_targets); the publish then builds the assemblies it references, in its own lane, as an export's does.
    with buildguard.guard(tc.cargo):
        # Inside the guard, so the children see its token (buildguard.ENV_TOKEN).
        env = toolchains.tool_env(tc)
        util.run(["scons", *buildtargets.executable_targets(variant, buildtargets.BuildKind.DEV)], cwd=util.repo_root(), env=env)
        buildguard.record_project(project_dir)
        try:
            layout = projectgen.prepare(project_dir, util.repo_root(), shadergen.ShaderTools(cargo=tc.cargo, dxc=tc.dxc, engine_root=util.repo_root()))
            page = wasmnative.publish(tc.dotnet, layout.web_project, projectgen.web_publish_dir(layout, variant), util.repo_root(), variant, wasmnative.dev_flavour(variant), game=layout.notices)
        except (projectgen.ProjectError, shadergen.ShaderError, wasmnative.PublishError) as error:
            print(f"Error: {error}")
            sys.exit(1)
    handler = functools.partial(_HandlerIsolated if variant.isolated else _Handler, directory=page)
    try:
        server = http.server.ThreadingHTTPServer(("127.0.0.1", port), handler)
    except OSError as error:
        print(f"Error: cannot serve on port {port} ({error}); pass a free one: ./tool.bat serve <project-dir> <port>")
        sys.exit(1)
    print(f"Serving {page} ({variant.name} web build) at http://127.0.0.1:{port}/ -- Ctrl+C stops it. Open it in a browser with WebGPU and exnref wasm exceptions (Chrome or Edge 137+).")
    if variant.threads:
        # Again, since the build's output has scrolled the first one away, and this is where someone looks when the page crashes.
        print(webthreads.warning(variant))
    # Ctrl+C is the normal way to stop a server, not a failure to report.
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    cli.main(CLI, run)
