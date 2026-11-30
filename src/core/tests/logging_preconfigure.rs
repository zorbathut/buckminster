//! Deliberately an integration test, so it runs in its own process where no engine was ever created: the before-the-first-init case of the liveness gate. The between-cycles case is covered by the C# log pipeline tests.

#[buckminster_test_support::test]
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
    // FfiCode::InvalidArgument = 3 (compared raw: the integer is the FFI contract).
    assert_eq!(code, 3);
}

#[buckminster_test_support::test]
fn category_clear_before_configure_is_a_loud_error() {
    let code = buckminster_core::logging::buckminster_log_category_levels_clear();
    assert_eq!(code, 3);
}

#[buckminster_test_support::test]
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
