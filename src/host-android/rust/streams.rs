//! The process's output streams, sent to Android's log: an app's own lead nowhere. Both languages write to them (C# through HostConsole), and so do the crates and libraries that report a failure on standard error, so whoever reads the log gets the two apart, by tag, and whole.
//!
//! The log is a shared ring that drops what it has no room for and cuts a long message short. So each message starts with its number in its stream, then `|`, or `+` when the line goes on in the next, for the reader to tell when it lacks one (tools/lib/androidapp.py).

use std::ffi::{CStr, CString, c_int};
use std::io::{BufRead, BufReader, PipeReader};
use std::os::fd::{AsRawFd, RawFd};
use std::sync::mpsc::{Receiver, RecvTimeoutError, Sender, channel};
use std::time::Duration;

use buckminster_core::lock::Mutex;
use buckminster_core::lock_class;

const TAG_OUT: &str = "buckminster-out";
const TAG_ERR: &str = "buckminster-err";
/// This module's own, for what it can't say on the streams.
const TAG: &CStr = c"buckminster";
/// How long the end waits for what was written: more than the log takes, and only a program of the game's that still holds the streams needs more.
const PATIENCE: Duration = Duration::from_secs(1);
/// Less than the log's own limit, which counts the tag too (LOGGER_ENTRY_MAX_PAYLOAD, 4068).
const CHUNK: usize = 3900;

lock_class! { LOCK_FORWARDERS }

// Until `end`: disconnects once the streams' threads, each reading until nothing holds its stream open any more, are through.
static FORWARDERS: Mutex<Option<Receiver<()>>> = Mutex::new(&LOCK_FORWARDERS, None);

/// Sends the streams to the log from here on.
pub(crate) fn begin() -> std::io::Result<()> {
    let (through, forwarders) = channel();
    forward(
        libc::STDOUT_FILENO,
        TAG_OUT,
        ndk_sys::android_LogPriority::ANDROID_LOG_INFO.0 as c_int,
        through.clone(),
    )?;
    forward(
        libc::STDERR_FILENO,
        TAG_ERR,
        ndk_sys::android_LogPriority::ANDROID_LOG_WARN.0 as c_int,
        through,
    )?;
    *FORWARDERS.lock().expect("nothing panics while holding it") = Some(forwarders);
    Ok(())
}

/// Waits until all that was written so far is in the log, after which what is written goes nowhere: for the end of the process, which would take what the threads hadn't got to with it.
pub(crate) fn end() -> std::io::Result<()> {
    let nowhere = std::fs::OpenOptions::new().write(true).open("/dev/null")?;
    redirect(nowhere.as_raw_fd(), libc::STDOUT_FILENO)?;
    redirect(nowhere.as_raw_fd(), libc::STDERR_FILENO)?;
    let forwarders = FORWARDERS
        .lock()
        .expect("nothing panics while holding it")
        .take();
    if let Some(forwarders) = forwarders
        && forwarders.recv_timeout(PATIENCE) == Err(RecvTimeoutError::Timeout)
    {
        let message = c"the app's output streams are still held open as it ends, so the last of its output may be missing";
        // SAFETY: both are NUL-terminated.
        unsafe {
            ndk_sys::__android_log_write(
                ndk_sys::android_LogPriority::ANDROID_LOG_ERROR.0 as c_int,
                TAG.as_ptr(),
                message.as_ptr(),
            );
        }
    }
    Ok(())
}

fn redirect(from: RawFd, to: RawFd) -> std::io::Result<()> {
    // SAFETY: both are open: `from` is the caller's, and `to` one of the process's streams.
    if unsafe { libc::dup2(from, to) } < 0 {
        return Err(std::io::Error::last_os_error());
    }
    Ok(())
}

// `through` drops with the thread, which sends nothing.
fn forward(
    stream: RawFd,
    tag: &'static str,
    priority: c_int,
    through: Sender<()>,
) -> std::io::Result<()> {
    let (reader, writer) = std::io::pipe()?;
    redirect(writer.as_raw_fd(), stream)?;
    std::thread::Builder::new()
        .name(tag.to_string())
        .spawn(move || {
            let _through = through;
            copy(reader, tag, priority);
        })?;
    Ok(())
}

fn copy(reader: PipeReader, tag: &str, priority: c_int) {
    let tag = CString::new(tag).expect("the tags hold no NUL");
    let mut number = 0u64;
    for line in BufReader::new(reader).split(b'\n') {
        let Ok(line) = line else {
            return;
        };
        for message in crate::logline::messages(&line, &mut number, CHUNK) {
            let message = CString::new(message).expect("logline leaves no NUL in");
            // SAFETY: both are NUL-terminated and outlive the call.
            unsafe { ndk_sys::__android_log_write(priority, tag.as_ptr(), message.as_ptr()) };
        }
    }
}
