"""The processors an Android app is built for, each by the names it goes by: the emulator's on this machine, and phones'."""

import os
from dataclasses import dataclass

# The oldest Android an app installs on, as its API level: the first with the Back callback src/host-android-app uses, whose csproj says so too.
MINIMUM_API = 33


@dataclass(frozen=True)
class Processor:
    # Rust's.
    triple: str
    # Android's, which names the APK's folder for its native libraries.
    abi: str
    # .NET's.
    runtime_identifier: str

    @property
    def arch(self) -> str:
        """The name wgpu-native's releases and the scons targets give it."""
        return self.triple.split("-", 1)[0]

    @property
    def native_target(self) -> str:
        """The scons target that builds the engine's native half for it."""
        return f"build-rust-android-{self.arch}"

    def cargo_env(self, ndk: str) -> dict[str, str]:
        """What cargo needs beyond `--target` to link for it: the NDK's clang, which finds Android's own libraries by the API level in its name."""
        linker = os.path.join(ndk, "toolchains", "llvm", "prebuilt", "linux-x86_64", "bin", f"{self.triple}{MINIMUM_API}-clang")
        return {f"CARGO_TARGET_{self.triple.upper().replace('-', '_')}_LINKER": linker}


EMULATOR = Processor(triple="x86_64-linux-android", abi="x86_64", runtime_identifier="android-x64")
PHONE = Processor(triple="aarch64-linux-android", abi="arm64-v8a", runtime_identifier="android-arm64")
ALL = (EMULATOR, PHONE)
