"""`./tool.bat serve <project-dir> [port] [--release] [--aot] [--threads]` -- build the engine, generate the Buckminster project in <project-dir> (the directory holding its project.xml, relative to where you ran the tool), publish its web executable as the web build variant the flags name (tools/lib/webvariant.py), and serve the page until Ctrl+C. Static files only: the page needs no server side (docs/wasm-toolchain.md "Deployment shape"), though a threaded page must be served cross-origin isolated."""

import functools
import http.server
import os
import sys

from lib import buildguard
from lib import buildtargets
from lib import projectgen
from lib import shadergen
from lib import toolchains
from lib import util
from lib import wasmnative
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


_USAGE = "usage: ./tool.bat serve <project-dir> [port] [--release] [--aot] [--threads]"


def run(args: list[str]) -> None:
    flags = [arg for arg in args if arg.startswith("--")]
    args = [arg for arg in args if not arg.startswith("--")]
    if not args or len(args) > 2 or (len(args) == 2 and not args[1].isdigit()):
        print(_USAGE)
        sys.exit(1)
    try:
        variant = webvariant.from_flags(flags)
    except webvariant.VariantError as error:
        print(f"Error: {error}\n{_USAGE}")
        sys.exit(1)
    invocation_dir = os.environ.get("BUCKMINSTER_INVOCATION_DIR")
    if invocation_dir is None:
        raise RuntimeError("BUCKMINSTER_INVOCATION_DIR is not set -- run this via ./tool.bat serve, which records the directory it was invoked from")
    project_dir = os.path.abspath(os.path.join(invocation_dir, args[0]))
    port = int(args[1]) if len(args) == 2 else 8000
    tc = toolchains.ensure_toolchains(NEEDS)
    # The whole engine build: the web executable links the wasm staticlib and the web WebGPU provider, which a desktop run doesn't need, plus whatever the variant links beyond them.
    with buildguard.guard(tc.cargo):
        # Inside the guard, so the children see its token (buildguard.ENV_TOKEN).
        env = toolchains.tool_env(tc)
        util.run(["scons", "build", *buildtargets.executable_targets(variant, buildtargets.BuildKind.DEV)], cwd=util.repo_root(), env=env)
        buildguard.record_project(project_dir)
        try:
            layout = projectgen.build(project_dir, util.repo_root(), tc.dotnet, shadergen.ShaderTools(cargo=tc.cargo, dxc=tc.dxc, engine_root=util.repo_root()))
            page = wasmnative.publish(tc.dotnet, layout.web_project, projectgen.web_publish_dir(layout, variant), util.repo_root(), variant, wasmnative.dev_flavour(variant))
        except (projectgen.ProjectError, projectgen.ProjectBuildError, shadergen.ShaderError, wasmnative.PublishError) as error:
            print(f"Error: {error}")
            sys.exit(1)
    handler = functools.partial(_HandlerIsolated if variant.isolated else _Handler, directory=page)
    try:
        server = http.server.ThreadingHTTPServer(("127.0.0.1", port), handler)
    except OSError as error:
        print(f"Error: cannot serve on port {port} ({error}); pass a free one: ./tool.bat serve <project-dir> <port>")
        sys.exit(1)
    print(f"Serving {page} ({variant.name} web build) at http://127.0.0.1:{port}/ -- Ctrl+C stops it. Open it in a browser with WebGPU and exnref wasm exceptions (Chrome or Edge 137+).")
    # Ctrl+C is the normal way to stop a server, not a failure to report.
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    run(sys.argv[1:])
