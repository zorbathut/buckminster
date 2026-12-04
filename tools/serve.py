"""`./tool.bat serve <project-dir> [port]` -- build the engine, generate the Buckminster project in <project-dir> (the directory holding its project.xml, relative to where you ran the tool), publish its web executable, and serve the page until Ctrl+C. Static files only: the page needs no server side (docs/wasm-toolchain.md "Deployment shape")."""

import functools
import http.server
import os
import sys

from lib import projectgen
from lib import shadergen
from lib import toolchains
from lib import util
from lib import wasmnative

# What this command resolves before it starts (toolchains.ensure_toolchains); `./tool.bat provision --resolve serve` reads it too.
NEEDS = toolchains.BUILD


class _Handler(http.server.SimpleHTTPRequestHandler):
    # Never cached: a rebuilt page must not run against a stale cached runtime.
    def end_headers(self) -> None:
        self.send_header("Cache-Control", "no-store")
        super().end_headers()


def run(args: list[str]) -> None:
    if not args or len(args) > 2 or (len(args) == 2 and not args[1].isdigit()):
        print("usage: ./tool.bat serve <project-dir> [port]")
        sys.exit(1)
    invocation_dir = os.environ.get("BUCKMINSTER_INVOCATION_DIR")
    if invocation_dir is None:
        raise RuntimeError("BUCKMINSTER_INVOCATION_DIR is not set -- run this via ./tool.bat serve, which records the directory it was invoked from")
    project_dir = os.path.abspath(os.path.join(invocation_dir, args[0]))
    port = int(args[1]) if len(args) == 2 else 8000
    tc = toolchains.ensure_toolchains(NEEDS)
    env = toolchains.tool_env(tc)
    # The whole engine build: the web executable links the wasm staticlib and the web WebGPU provider, which a desktop run doesn't need.
    util.run(["scons"], cwd=util.repo_root(), env=env)
    try:
        layout = projectgen.build(project_dir, util.repo_root(), tc.dotnet, shadergen.ShaderTools(cargo=tc.cargo, dxc=tc.dxc, engine_root=util.repo_root()))
        page = wasmnative.publish(tc.dotnet, layout.web_project, projectgen.web_publish_dir(layout), util.repo_root())
    except (projectgen.ProjectError, projectgen.ProjectBuildError, shadergen.ShaderError, wasmnative.PublishError) as error:
        print(f"Error: {error}")
        sys.exit(1)
    handler = functools.partial(_Handler, directory=page)
    try:
        server = http.server.ThreadingHTTPServer(("127.0.0.1", port), handler)
    except OSError as error:
        print(f"Error: cannot serve on port {port} ({error}); pass a free one: ./tool.bat serve <project-dir> <port>")
        sys.exit(1)
    print(f"Serving {page} at http://127.0.0.1:{port}/ -- Ctrl+C stops it. Open it in a browser with WebGPU and exnref wasm exceptions (Chrome or Edge 137+).")
    # Ctrl+C is the normal way to stop a server, not a failure to report.
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    run(sys.argv[1:])
