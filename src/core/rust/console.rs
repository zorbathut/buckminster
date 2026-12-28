//! What HostConsole writes through.

use std::io::Write;

use crate::ffi::{FfiCode, FfiError, buckminster_export};

/// Writes text to the process's standard output, or its standard error.
#[buckminster_export]
fn console_write(error: bool, text: &[u8]) -> Result<(), FfiError> {
    let written = if error {
        std::io::stderr().write_all(text)
    } else {
        let mut stdout = std::io::stdout().lock();
        stdout.write_all(text).and_then(|()| stdout.flush())
    };
    // Whoever launched the app may have closed its end, as a pipe's reader does, which leaves nowhere to say so and is no reason to fail the game.
    match written {
        Err(failure) if failure.kind() != std::io::ErrorKind::BrokenPipe => Err(FfiError::new(
            FfiCode::External,
            format!("console write: {failure}"),
        )),
        _ => Ok(()),
    }
}
