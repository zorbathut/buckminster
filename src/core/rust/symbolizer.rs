//! Why a native trace came back empty, for a test whose trace assertion failed: a fresh capture, unpruned, and on Windows what its symbolizer, dbghelp, knows about this process. dbghelp's state is process-wide and std initializes it once, ignoring a failed init, after which every frame is `<unknown>` and the trace prunes to nothing (`logging::prune_trace` stops there). The fresh capture tells that apart from a pruning cause: still `<unknown>` means the symbolizer's state, named frames mean the empty trace had another cause.
//!
//! The dbghelp half never loads or initializes dbghelp, and holds std's own dbghelp lock while it asks, since dbghelp is single-threaded. That lock is a private detail of std's vendored backtrace (library/backtrace/src/dbghelp.rs, `mutex_name`): check it still matches when the toolchain moves.

use std::fmt::Write;

/// The report: a fresh capture, unpruned, and on Windows dbghelp's state.
pub(crate) fn report() -> String {
    let mut out = String::new();
    #[cfg(all(windows, target_env = "msvc"))]
    dbghelp::report(&mut out);
    // After dbghelp's state, since symbolizing may load what it lacked.
    let trace = std::backtrace::Backtrace::force_capture();
    push_line(
        &mut out,
        format_args!("a fresh capture, unpruned ({:?}):", trace.status()),
    );
    for line in trace.to_string().lines().take(24) {
        push_line(&mut out, format_args!("  {line}"));
    }
    out
}

fn push_line(out: &mut String, line: std::fmt::Arguments) {
    out.write_fmt(line)
        .expect("writing to a String never fails");
    out.push('\n');
}

#[cfg(all(windows, target_env = "msvc"))]
mod dbghelp {
    use super::push_line;
    use std::ffi::{CStr, c_void};

    type Handle = *mut c_void;
    type Bool = i32;
    type EnumLoaded = unsafe extern "system" fn(*const u16, u64, u32, *mut c_void) -> Bool;
    type EnumKnown = unsafe extern "system" fn(*const u16, u64, *mut c_void) -> Bool;

    const WAIT_OBJECT_0: u32 = 0;
    const WAIT_ABANDONED: u32 = 0x80;

    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn GetModuleHandleW(name: *const u16) -> Handle;
        fn GetModuleFileNameW(module: Handle, buf: *mut u16, size: u32) -> u32;
        fn GetProcAddress(module: Handle, name: *const u8) -> *mut c_void;
        fn GetCurrentProcess() -> Handle;
        fn GetCurrentProcessId() -> u32;
        fn GetLastError() -> u32;
        fn SetLastError(code: u32);
        fn CreateMutexA(attributes: *mut c_void, owner: Bool, name: *const u8) -> Handle;
        fn WaitForSingleObjectEx(handle: Handle, milliseconds: u32, alertable: Bool) -> u32;
        fn ReleaseMutex(handle: Handle) -> Bool;
        fn CloseHandle(handle: Handle) -> Bool;
    }

    // IMAGEHLP_MODULEW64, as dbghelp.h lays it out (3264 bytes on x64).
    #[repr(C)]
    struct ModuleInfo {
        size: u32,
        base: u64,
        image_size: u32,
        time_date_stamp: u32,
        checksum: u32,
        symbol_count: u32,
        symbol_type: u32,
        module_name: [u16; 32],
        image_name: [u16; 256],
        loaded_image_name: [u16; 256],
        loaded_pdb_name: [u16; 256],
        cv_signature: u32,
        cv_data: [u16; 780],
        pdb_signature: u32,
        pdb_signature70: [u8; 16],
        pdb_age: u32,
        pdb_unmatched: Bool,
        dbg_unmatched: Bool,
        line_numbers: Bool,
        global_symbols: Bool,
        type_info: Bool,
        source_indexed: Bool,
        publics: Bool,
        machine_type: u32,
        reserved: u32,
    }

    fn wide(text: &str) -> Vec<u16> {
        text.encode_utf16().chain(std::iter::once(0)).collect()
    }

    fn narrow(buf: &[u16]) -> String {
        let end = buf.iter().position(|&unit| unit == 0).unwrap_or(buf.len());
        String::from_utf16_lossy(&buf[..end])
    }

    /// SYM_TYPE's names, from dbghelp.h.
    fn symbol_type_name(value: u32) -> &'static str {
        match value {
            0 => "none",
            1 => "COFF",
            2 => "CodeView",
            3 => "PDB",
            4 => "exports only",
            5 => "deferred",
            6 => "SYM",
            7 => "DIA",
            8 => "virtual",
            _ => "unknown to this report",
        }
    }

    unsafe fn name_of(name: *const u16) -> String {
        let mut length = 0;
        while unsafe { *name.add(length) } != 0 {
            length += 1;
        }
        String::from_utf16_lossy(unsafe { std::slice::from_raw_parts(name, length) })
    }

    unsafe extern "system" fn collect_loaded(
        name: *const u16,
        base: u64,
        _size: u32,
        list: *mut c_void,
    ) -> Bool {
        unsafe { (*list.cast::<Vec<(u64, String)>>()).push((base, name_of(name))) };
        1
    }

    unsafe extern "system" fn collect_known(
        name: *const u16,
        base: u64,
        list: *mut c_void,
    ) -> Bool {
        unsafe { (*list.cast::<Vec<(u64, String)>>()).push((base, name_of(name))) };
        1
    }

    /// A dbghelp export as the function type `F`, its signature in dbghelp.h, or None when this dbghelp lacks it.
    unsafe fn export<F: Copy>(dbghelp: Handle, name: &CStr) -> Option<F> {
        const { assert!(std::mem::size_of::<F>() == std::mem::size_of::<*mut c_void>()) };
        let address = unsafe { GetProcAddress(dbghelp, name.as_ptr().cast()) };
        (!address.is_null())
            .then(|| unsafe { std::mem::transmute_copy::<*mut c_void, F>(&address) })
    }

    pub(super) fn report(out: &mut String) {
        let dbghelp = unsafe { GetModuleHandleW(wide("dbghelp.dll").as_ptr()) };
        if dbghelp.is_null() {
            // The caller's trace was symbolized already, so std tried: its LoadLibraryA failed, and std then names no frame at all.
            push_line(
                out,
                format_args!(
                    "dbghelp.dll isn't loaded, so std's attempt to load it failed and it named no frame"
                ),
            );
            return;
        }
        let mut path = [0u16; 512];
        let length = unsafe { GetModuleFileNameW(dbghelp, path.as_mut_ptr(), path.len() as u32) };
        push_line(
            out,
            format_args!(
                "dbghelp: {}",
                if length == 0 {
                    format!("(its path is unavailable: error {})", unsafe {
                        GetLastError()
                    })
                } else {
                    narrow(&path)
                }
            ),
        );
        let name = format!("Local\\RustBacktraceMutex{:08X}\0", unsafe {
            GetCurrentProcessId()
        });
        let lock = unsafe { CreateMutexA(std::ptr::null_mut(), 0, name.as_ptr()) };
        if lock.is_null() {
            push_line(
                out,
                format_args!(
                    "std's dbghelp lock wouldn't open (error {}), so dbghelp wasn't asked",
                    unsafe { GetLastError() }
                ),
            );
            return;
        }
        match unsafe { WaitForSingleObjectEx(lock, u32::MAX, 0) } {
            WAIT_OBJECT_0 => {
                unsafe { query(dbghelp, out) };
                unsafe { ReleaseMutex(lock) };
            }
            WAIT_ABANDONED => {
                push_line(
                    out,
                    format_args!(
                        "std's dbghelp lock was abandoned by a thread that died holding it"
                    ),
                );
                unsafe { query(dbghelp, out) };
                unsafe { ReleaseMutex(lock) };
            }
            other => push_line(
                out,
                format_args!(
                    "waiting on std's dbghelp lock failed ({other:#x}, error {}), so dbghelp wasn't asked",
                    unsafe { GetLastError() }
                ),
            ),
        }
        unsafe { CloseHandle(lock) };
    }

    unsafe fn query(dbghelp: Handle, out: &mut String) {
        let process = unsafe { GetCurrentProcess() };
        match unsafe { export::<unsafe extern "system" fn() -> u32>(dbghelp, c"SymGetOptions") } {
            Some(get_options) => push_line(
                out,
                format_args!("options: {:#x}", unsafe { get_options() }),
            ),
            None => push_line(out, format_args!("SymGetOptions: not exported")),
        }
        match unsafe {
            export::<unsafe extern "system" fn(Handle, u64, *mut ModuleInfo) -> Bool>(
                dbghelp,
                c"SymGetModuleInfoW64",
            )
        } {
            Some(module_info) => {
                // SAFETY: all-zero is a valid ModuleInfo, every field a plain integer or an array of them.
                let mut info: ModuleInfo = unsafe { std::mem::zeroed() };
                info.size = std::mem::size_of::<ModuleInfo>() as u32;
                unsafe { SetLastError(0) };
                let found = unsafe {
                    module_info(
                        process,
                        report as fn(&mut String) as usize as u64,
                        &mut info,
                    )
                };
                if found == 0 {
                    // Error 6 (invalid handle) means dbghelp has no session for this process: its init failed. Error 126 (module not found) means a session whose module list lacks this module.
                    push_line(
                        out,
                        format_args!("this module: unknown to dbghelp (error {})", unsafe {
                            GetLastError()
                        }),
                    );
                } else {
                    push_line(
                        out,
                        format_args!(
                            "this module: {} at {:#x}, symbols {} ({} of them), pdb {}, pdb unmatched {}, the image names its pdb as {}",
                            narrow(&info.loaded_image_name),
                            info.base,
                            symbol_type_name(info.symbol_type),
                            info.symbol_count,
                            narrow(&info.loaded_pdb_name),
                            info.pdb_unmatched,
                            narrow(&info.cv_data)
                        ),
                    );
                }
            }
            None => push_line(out, format_args!("SymGetModuleInfoW64: not exported")),
        }
        let mut loaded: Vec<(u64, String)> = Vec::new();
        match unsafe {
            export::<unsafe extern "system" fn(Handle, EnumLoaded, *mut c_void) -> Bool>(
                dbghelp,
                c"EnumerateLoadedModulesW64",
            )
        } {
            Some(enumerate) => {
                unsafe { SetLastError(0) };
                if unsafe { enumerate(process, collect_loaded, (&raw mut loaded).cast()) } == 0 {
                    push_line(
                        out,
                        format_args!("listing the loaded modules failed (error {})", unsafe {
                            GetLastError()
                        }),
                    );
                }
            }
            None => push_line(out, format_args!("EnumerateLoadedModulesW64: not exported")),
        }
        let mut known: Vec<(u64, String)> = Vec::new();
        match unsafe {
            export::<unsafe extern "system" fn(Handle, EnumKnown, *mut c_void) -> Bool>(
                dbghelp,
                c"SymEnumerateModulesW64",
            )
        } {
            Some(enumerate) => {
                unsafe { SetLastError(0) };
                if unsafe { enumerate(process, collect_known, (&raw mut known).cast()) } == 0 {
                    push_line(
                        out,
                        format_args!(
                            "listing dbghelp's modules failed (error {}; 6 means it has no session for this process)",
                            unsafe { GetLastError() }
                        ),
                    );
                } else {
                    let missing: Vec<&str> = loaded
                        .iter()
                        .filter(|(base, _)| !known.iter().any(|(known_base, _)| known_base == base))
                        .map(|(_, name)| name.as_str())
                        .collect();
                    push_line(
                        out,
                        format_args!(
                            "modules: {} loaded, {} known to dbghelp; loaded but unknown to it: {}",
                            loaded.len(),
                            known.len(),
                            if missing.is_empty() {
                                "none".to_string()
                            } else {
                                missing.join(", ")
                            }
                        ),
                    );
                }
            }
            None => push_line(out, format_args!("SymEnumerateModulesW64: not exported")),
        }
        match unsafe {
            export::<unsafe extern "system" fn(Handle, *mut u16, u32) -> Bool>(
                dbghelp,
                c"SymGetSearchPathW",
            )
        } {
            Some(search_path) => {
                let mut buf = vec![0u16; 4096];
                unsafe { SetLastError(0) };
                if unsafe { search_path(process, buf.as_mut_ptr(), buf.len() as u32) } == 0 {
                    push_line(
                        out,
                        format_args!("reading the search path failed (error {})", unsafe {
                            GetLastError()
                        }),
                    );
                } else {
                    push_line(out, format_args!("search path: {}", narrow(&buf)));
                }
            }
            None => push_line(out, format_args!("SymGetSearchPathW: not exported")),
        }
    }
}

#[cfg(test)]
mod tests {
    #[buckminster_test_support::test]
    fn the_report_carries_a_symbolized_capture_and_on_windows_finds_this_module() {
        // A symbolized trace first, as the caller's was, so std has set its symbolizer up.
        drop(std::backtrace::Backtrace::force_capture().to_string());
        let report = super::report();
        if cfg!(target_os = "emscripten") {
            // No native capture on wasm, and the report says so.
            assert!(report.contains("(Unsupported)"), "{report}");
            return;
        }
        // A real symbol in the fresh capture: the report would name a failing symbolizer by its absence.
        assert!(report.contains("symbolizer::tests"), "{report}");
        if cfg!(all(windows, target_env = "msvc")) {
            // Not that every loaded module is known: dbghelp's list is the snapshot std's init took, so modules loaded since (symsrv, among others) are missing from it in a healthy process.
            assert!(report.contains("symbols PDB"), "{report}");
            assert!(report.contains("modules: "), "{report}");
        }
    }
}
