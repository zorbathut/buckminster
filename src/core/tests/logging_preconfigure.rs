//! An integration test deliberately: it runs as its own process, which is the whole point -- the logging CONFIGURED flag is process-sticky, so "not configured yet" is assertable only in a process where no engine was ever created. In-crate unit tests and the C# suites can't test this (their processes configure logging early and forever).

#[test]
fn log_before_configure_is_a_loud_error() {
    let category = b"cs";
    let message = b"too early";
    let file = b"";
    let code = unsafe {
        buckminster_core::logging::buckminster_log(
            3,
            category.as_ptr(),
            category.len(),
            message.as_ptr(),
            message.len(),
            file.as_ptr(),
            file.len(),
            0,
        )
    };
    // FfiCode::InvalidArgument = 3 (the enum lives in the crate-private ffi module; the raw code is the FFI contract anyway).
    assert_eq!(code, 3);
}

#[test]
fn category_clear_before_configure_is_a_loud_error() {
    let code = unsafe { buckminster_core::logging::buckminster_log_category_levels_clear() };
    assert_eq!(code, 3);
}

#[test]
fn category_override_before_configure_is_a_loud_error() {
    let category = b"early";
    let code = unsafe {
        buckminster_core::logging::buckminster_log_category_level_set(
            category.as_ptr(),
            category.len(),
            1,
        )
    };
    assert_eq!(code, 3);
}
