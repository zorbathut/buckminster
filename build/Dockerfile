# Buckminster's remote test image (build/test-remote.csx, build/README.md). Its build context is the snapshot's .ilmarinen-remote/ overlay alone, so it can't COPY from the repository.
#
# A tree is tested on the image its own copy of this file describes, but by the client's build/worker.py, so every version keeps what the worker relies on: python3 and git on the path, and caches in the workspace only under .ilmarinen-cache/, which the worker leaves alone.
#
# Pinned exactly: a worker never re-pulls a tag it already has, so a floating tag would be whatever each worker pulled first. Ubuntu 24.04 to match CI's runner (.github/workflows/ci.yml), whose system libraries the browsers and the smokes load. The software Vulkan driver under the native goldens isn't the image's: BUCKMINSTER_SOFTWARE_VULKAN=pinned makes the tool install its pinned lavapipe into the workspace's .tools/ (tools/lib/softvulkan.py), as on CI.
FROM ubuntu:24.04@sha256:168a88cc61bdd95c8f871e3903d4e0a525e340c2b28a70dadd6d1503ecc7c391

# Every system prerequisite is baked in, and jobs never install packages: they run as the worker's own uid, unprivileged on some workers, and the tool's provisioning (BUCKMINSTER_PROVISION_YES unset) fails naming any package missing here.
# - What the tool needs before it can provision anything: Python with venv for its bootstrap, git, and what its downloads and the .NET SDK it installs need (ICU, OpenSSL, zlib).
# - The provisioner's own system prerequisites (tools/lib/toolchains.py, tools/lib/windowsmoke.py; a test checks each is listed here): the C toolchain Rust links through, libudev's development files and pkg-config for the gamepad package's gilrs, and the windowed smoke's Xvfb, xdotool, ImageMagick and winit's X11 keyboard library.
# - Chrome's libraries, from the pinned Chrome's deb.deps (toolchains.chrome_deb_packages). A Chrome bump can change them; the provisioning phase then names what's missing.
# - Firefox's libraries beyond those (toolchains._FIREFOX_PACKAGES).
RUN apt-get update \
 && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
    python3 python3-venv git curl ca-certificates xz-utils unzip libicu74 libssl3t64 zlib1g locales \
    build-essential libudev-dev pkg-config \
    xvfb xdotool imagemagick libxkbcommon-x11-0 \
    fonts-liberation libasound2t64 libatk-bridge2.0-0 libatk1.0-0 libatspi2.0-0 libc6 libcairo2 libcups2 libcurl3-gnutls libdbus-1-3 libexpat1 libgbm1 libglib2.0-0 libgtk-3-0 libnspr4 libnss3 libpango-1.0-0 libudev1 libvulkan1 libx11-6 libxcb1 libxcomposite1 libxdamage1 libxext6 libxfixes3 libxkbcommon0 libxrandr2 wget xdg-utils \
    libx11-xcb1 \
 && rm -rf /var/lib/apt/lists/*

# The caches outside the checkout that would otherwise be lost with each job's container: cargo's registry and NuGet's packages, kept in the persistent workspace under an ignored path. HOME stays ilmarinen's ephemeral /tmp, so no per-user state carries between jobs. .tools/, src/target/ and the tool's venv persist already, as ignored paths in the workspace.
# No build server may outlive the step, which would hold its output open.
ENV CARGO_HOME=/workspace/.ilmarinen-cache/cargo \
    NUGET_PACKAGES=/workspace/.ilmarinen-cache/nuget \
    DOTNET_CLI_USE_MSBUILD_SERVER=0 \
    MSBUILDDISABLENODEREUSE=1 \
    UseSharedCompilation=false \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    BUCKMINSTER_SOFTWARE_VULKAN=pinned \
    LANG=C.UTF-8
