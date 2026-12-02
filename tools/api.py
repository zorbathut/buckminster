"""`./tool.bat api` -- regenerate the public-API dump under docs/api, one markdown file per module; `--check` is the CI staleness gate."""

import os
import sys

from lib import apigen
from lib import toolchains
from lib import util


def run(args: list[str]) -> None:
    check = args == ["--check"]
    if args and not check:
        print(f"api takes no arguments except --check (got: {' '.join(args)})")
        sys.exit(1)
    tc = toolchains.ensure_toolchains()
    root = util.repo_root()
    src = os.path.join(root, "src")
    env = dict(os.environ)
    env["BUCKMINSTER_CARGO"] = tc.cargo
    env["BUCKMINSTER_DOTNET"] = tc.dotnet
    env["BUCKMINSTER_DXC"] = tc.dxc
    # The dumped C# assemblies need the native library and Generated/ bindings. A cold run can auto-heal stale webgpu bindings, which is no gate hazard: CI's check step hard-errors on that staleness first.
    util.run(["scons", "build-rust", "build-codegen"], cwd=root, env=env)
    # Absolute because the cargo run has cwd=src and the dotnet run has cwd=root.
    rust_json = os.path.join(src, "target", "api-rust.json")
    cs_json = os.path.join(src, "target", "api-cs.json")
    util.run([tc.cargo, "run", "-p", "buckminster-api-dump", "--", rust_json], cwd=src)
    dump_csproj = os.path.join(src, "api-dump", "cs", "Buckminster.ApiDump.csproj")
    util.run([tc.dotnet, "build", dump_csproj], cwd=root)
    util.run([tc.dotnet, "run", "--project", dump_csproj, "--no-build", "--", cs_json], cwd=root)
    sys.exit(apigen.generate(rust_json, cs_json, root, check=check))


if __name__ == "__main__":
    run(sys.argv[1:])
