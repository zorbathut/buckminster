//! The wasm executor root: the crate build-rust-wasm builds the staticlib from, existing so exporting crates beyond core can ride the wasm archive (input and windowing today, rll at M7) -- a staticlib built FROM core can never carry the exports of crates that depend ON core. No code of its own; the underscore uses are linkage, the same unreferenced-dependency-is-dropped guarantee host-desktop's lib.rs documents.

use buckminster_core as _;
use buckminster_input as _;
use buckminster_windowing as _;
