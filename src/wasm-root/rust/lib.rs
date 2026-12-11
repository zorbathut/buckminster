//! The wasm executor root, which build-rust-wasm builds the staticlib from: a staticlib built from core can never carry the exports of crates that depend on core. The underscore uses keep dependencies linked (see host-desktop's lib.rs).

use buckminster_core as _;
use buckminster_format_png_read as _;
use buckminster_general as _;
use buckminster_host_web as _;
use buckminster_input as _;
use buckminster_rll as _;
use buckminster_text as _;
use buckminster_windowing as _;
