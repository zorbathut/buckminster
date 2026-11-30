//! The attribute end to end: the guard it opens is the one the body's `log` names, and it outlives the body's own locals.

#[buckminster_test_support::test]
#[should_panic(expected = "unexpected record")]
fn an_undeclared_warn_fails_the_test() {
    log::warn!("probe undeclared");
}

#[buckminster_test_support::test]
fn a_declared_error_passes() {
    log.expect(log::Level::Error, |record| record.target == module_path!());
    log::error!("probe declared");
}

struct LogsOnDrop;

impl Drop for LogsOnDrop {
    fn drop(&mut self) {
        log::warn!("probe from a local's drop");
    }
}

#[buckminster_test_support::test]
#[should_panic(expected = "probe from a local's drop")]
fn a_locals_drop_logs_under_the_guard() {
    let _local = LogsOnDrop;
}

// The body's panic would satisfy `expected` on its own; the undeclared record must still fail the test, by replacing that panic.
#[buckminster_test_support::test]
#[should_panic(expected = "unexpected record")]
fn a_should_panic_test_still_fails_on_an_undeclared_record() {
    log::error!("probe undeclared before the panic");
    panic!("probe the test's own expected panic");
}

#[buckminster_test_support::test]
#[should_panic(expected = "probe the test's own expected panic")]
fn a_clean_should_panic_test_keeps_its_payload() {
    panic!("probe the test's own expected panic");
}

#[buckminster_test_support::test]
fn inner_attributes_stay_inside_the_body() {
    #![allow(clippy::eq_op)]
    assert_eq!(1, 1);
}
