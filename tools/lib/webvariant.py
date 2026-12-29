"""Web build variants: which way a wasm executable (the test host, a project's page) is built and published. One value, validated once; everything that differs between variants (MSBuild configuration and properties, intermediate dirs, the native archives linked, serving headers, Node support, the extra build targets) derives from it, so the tools that build, publish, serve and test a variant can't disagree about one.

The default is today's web build: Debug, interpreted, single-threaded. AOT needs release (the WebAssembly SDK refuses AOT in Debug), and threads need AOT (the interpreter runs all but one thread of concurrent managed work many times slower). docs/wasm-toolchain.md "Web build variants" has the rest."""

import dataclasses
import os

from lib import cargodirs


class VariantError(Exception):
    """A combination of web build flags that can't be built; the message names the flag that's missing."""


@dataclasses.dataclass(frozen=True)
class WebVariant:
    release: bool
    aot: bool
    threads: bool

    def __post_init__(self) -> None:
        if self.aot and not self.release:
            raise VariantError("--aot needs --release: the .NET WebAssembly SDK only AOT-compiles release builds")
        if self.threads and not self.aot:
            raise VariantError("--threads needs --aot: interpreted managed code runs many times slower on every thread but one")

    @property
    def name(self) -> str:
        """The variant's name in directory names and matrix rows: debug, release, release-aot, release-aot-threads."""
        if not self.release:
            return "debug"
        return "-".join(["release"] + (["aot"] if self.aot else []) + (["threads"] if self.threads else []))

    @property
    def flags(self) -> list[str]:
        """The command-line flags that name it (from_flags' inverse)."""
        return [flag for flag, on in zip(FLAGS, (self.release, self.aot, self.threads)) if on]

    @property
    def is_default(self) -> bool:
        """Today's web build, which keeps the SDK's own intermediate layout (obj/Debug) in a raw build, so the build's own wasm link and its m2n check are unaffected by variants."""
        return self == DEFAULT

    @property
    def configuration(self) -> str:
        return "Release" if self.release else "Debug"

    def msbuild_properties(self) -> list[str]:
        """The publish's -p arguments, beside its configuration: src/WasmLink.props derives the SDK settings from these two switches, and src/WasmVariant.props the variant's directories from them and the configuration. The default variant passes none, so a raw publish of it is exactly the build's."""
        if self.is_default:
            return []
        return [f"-p:BuckminsterWebAot={str(self.aot).lower()}", f"-p:BuckminsterWebThreads={str(self.threads).lower()}"]

    def obj_root(self, project_dir: str) -> str:
        """Where a raw build of this variant keeps its intermediates under a wasm executable's project dir: the SDK's obj/<Configuration> for the default, obj/web-<name> for the others, named there by src/WasmVariant.props from the same settings. The tool's publishes build in lanes instead (wasmnative.publish_obj_root)."""
        if self.is_default:
            return os.path.join(project_dir, "obj", self.configuration)
        return os.path.join(project_dir, "obj", f"web-{self.name}")

    @property
    def isolated(self) -> bool:
        """Whether its pages must be served cross-origin isolated (ISOLATION_HEADERS), which shared wasm memory requires."""
        return self.threads

    @property
    def runs_on_node(self) -> bool:
        """Whether Node can run it: the threaded .NET runtime refuses non-browser hosts outright."""
        return not self.threads

    @property
    def native_targets(self) -> list[str]:
        """The scons targets of the native code a dev publish of this variant links (buildtargets.executable_targets): the wasm archive, in the release profile for a release variant, and the web WebGPU provider, both built for shared memory in a threaded variant. native_dir is where that archive lands."""
        if self.threads:
            return ["build-rust-wasm-threads-release", "build-emdawnwebgpu-threads"]
        if self.release:
            return ["build-rust-wasm-release", "build-emdawnwebgpu"]
        return ["build-rust-wasm", "build-emdawnwebgpu"]

    def native_dir(self, repo_root: str) -> str:
        """Where native_targets' archive and its license notices land, which a dev publish links (wasmnative.dev_flavour)."""
        if self.threads:
            return cargodirs.threads_wasm_dir(repo_root)
        if self.release:
            return cargodirs.release_wasm_dir(repo_root)
        return cargodirs.dev_wasm_dir(repo_root)

    @property
    def export_provider_targets(self) -> list[str]:
        """The scons targets an export of this variant links beside its own archive, which the export builds itself for its project's packages (buildtargets.export_native_web): the web WebGPU provider, built for shared memory in a threaded variant."""
        if self.threads:
            return ["build-emdawnwebgpu-threads"]
        return ["build-emdawnwebgpu"]


DEFAULT = WebVariant(release=False, aot=False, threads=False)


def _buildable() -> tuple[WebVariant, ...]:
    variants: list[WebVariant] = []
    for release in (False, True):
        for aot in (False, True):
            for threads in (False, True):
                try:
                    variants.append(WebVariant(release=release, aot=aot, threads=threads))
                except VariantError:
                    # Unbuildable combinations are what this enumeration leaves out.
                    continue
    return tuple(variants)


# Every buildable variant, the default first.
ALL = _buildable()

# What makes a page cross-origin isolated, which a variant's pages need when WebVariant.isolated says so: whatever serves them sends these.
ISOLATION_HEADERS = (("Cross-Origin-Opener-Policy", "same-origin"), ("Cross-Origin-Embedder-Policy", "require-corp"))

FLAGS = ("--release", "--aot", "--threads")


def from_flags(flags: list[str]) -> WebVariant:
    """The variant named by command-line flags (any of FLAGS, each at most once). Raises VariantError on an unknown, repeated or unbuildable combination."""
    unknown = [flag for flag in flags if flag not in FLAGS]
    if unknown:
        raise VariantError(f"unknown web build flag(s): {' '.join(unknown)} (known: {' '.join(FLAGS)})")
    repeated = sorted({flag for flag in flags if flags.count(flag) > 1})
    if repeated:
        raise VariantError(f"web build flag(s) given twice: {' '.join(repeated)}")
    return WebVariant(release="--release" in flags, aot="--aot" in flags, threads="--threads" in flags)
