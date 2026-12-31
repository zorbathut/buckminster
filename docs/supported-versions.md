# Supported versions

The oldest system a game runs on, for each platform listed: what the minimum is, why it is that, and what keeps it from going lower. A game's own code and libraries can need something newer.

## Linux

**The minimum: glibc 2.28 (August 2018).** Linux is defined by what a game needs of the system rather than by distributions, since they all ship the same few libraries under versions of their own. A program runs only on a glibc at least as new as every version its files name, and the loader checks that before it loads the file.

- **Why 2.28:** it is the oldest that everything we ship allows, so a higher one would only shut players out. Ubuntu 20.04, Debian 10, Red Hat 8, SteamOS and the Steam Linux Runtimes 3 and 4 all have it or newer.
- **What keeps it from going lower,** softest first:
  - **2.28, from wgpu-native's released library,** which exports ship as it comes. It uses one function of 2.28, `statx`, and only where there is one, but it was linked so that the loader refuses it on anything older. Building wgpu-native ourselves would lift this.
  - **The glibc we link against,** which is one that conda-forge packages: 2.28, and before it 2.17.
  - **2.27, from .NET 11, a hard limit:** its runtime calls functions that came with 2.27 (`memfd_create`, `expf`, `powf`) and can't do without. Going below means building .NET ourselves.

  So lifting the first gains one release, 2.27, and nothing without building .NET gains more. An update of either can raise its limit; `objdump -T <file>` lists what a file needs, with a `w` before what it can do without.
- **How it is kept:** the engine's library would need the glibc of whatever machine exports the game, so an export links it against a pinned glibc 2.28 instead (`tools/lib/linuxlibraries.py`, where the number is). The export then reads every native file it made, and refuses one of the engine's, .NET's or wgpu-native's that needs more; of a library the game brings itself, it only says so.

**What else a game needs of the system:**

- **libicu**, which .NET uses for languages. Without it a game ends as it starts, with .NET's message naming it in the terminal. Desktop systems usually have it, and so do the Steam Linux Runtimes; it isn't shipped, since that would add about 30 MB to every game.
- **libstdc++ and libgcc**, of GCC 6 (2016) or newer, for .NET.
- **libudev**, for a game whose packages include `gamepad`.
- **A Vulkan driver**, and **X11 or Wayland**.
