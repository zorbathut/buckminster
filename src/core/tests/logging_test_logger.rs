//! A binary of its own: reaching configure installs the engine's panic hook process-wide. Rust tests log through buckminster-test-support's strict logger, so the engine pipeline's logger install must refuse loudly, naming the conflict.

use buckminster_core::logging::{LogLevelFilter, configure};

#[buckminster_test_support::test]
#[should_panic(expected = "buckminster-test-support's strict test logger")]
fn configure_under_the_test_logger_names_the_conflict() {
    configure(
        LogLevelFilter::Trace,
        LogLevelFilter::Off,
        LogLevelFilter::Off,
        16,
    )
    .expect("configure validates its arguments before installing");
}
