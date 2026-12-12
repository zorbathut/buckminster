//! Rust test support: the strict test logger. Every Rust test in the workspace runs under `#[buckminster_test_support::test]`, which opens a [`LogStrict`] guard; a Warn or Error record the test didn't declare with [`LogStrict::expect`] fails it. A check rule in `./tool.bat check` (tools/lib/conventions.py) bans a bare `#[test]`.
//!
//! Records go through the `log` facade to one process-wide test logger, never through the engine pipeline: test binaries never call `buckminster_core::logging::configure`, which needs a whole engine cycle per process while libtest runs tests on parallel threads. A test that reaches `configure` panics at its `set_logger`.
//!
//! Attribution is per thread: a record belongs to the guard open on the thread that emitted it. A Warn or Error from a thread with no guard is an orphan: it is echoed to stderr at once and fails the next guard to drop, on any thread.

#![expect(
    clippy::disallowed_types,
    reason = "buckminster-test-support doesn't depend on buckminster-core, whose locks the ban points at"
)]

use std::cell::RefCell;
use std::marker::PhantomData;
use std::panic::Location;
use std::sync::{Mutex, Once, PoisonError};

pub use buckminster_test_macros::test;

/// An owned copy of a Warn or Error record.
#[derive(Clone, Debug)]
pub struct Record {
    pub level: log::Level,
    pub target: String,
    pub message: String,
}

impl std::fmt::Display for Record {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(
            formatter,
            "[{}] {} {}",
            self.level, self.target, self.message
        )
    }
}

struct Expectation {
    level: log::Level,
    matches: Box<dyn Fn(&Record) -> bool>,
    declared_at: &'static Location<'static>,
}

/// The strict log guard for one test thread; see the crate docs. Dropping it checks the thread's records against the declared expectations and panics on any mismatch. Dropped mid-unwind, it prints them instead, so the original failure stays the one reported; the attribute avoids that case by checking after the body's unwind is caught.
pub struct LogStrict {
    expectations: RefCell<Vec<Expectation>>,
    // Attribution is per thread, so the guard must not move off the thread that opened it.
    _thread_bound: PhantomData<*const ()>,
}

thread_local! {
    // Some while a guard is open on this thread: the Warn and Error records it owns, in emission order.
    static CAPTURED: RefCell<Option<Vec<Record>>> = const { RefCell::new(None) };
}

static INSTALL: Once = Once::new();
static LOGGER: LoggerStrict = LoggerStrict;
static ORPHANS: Mutex<Vec<Record>> = Mutex::new(Vec::new());

struct LoggerStrict;

impl log::Log for LoggerStrict {
    fn enabled(&self, metadata: &log::Metadata) -> bool {
        metadata.level() <= log::Level::Warn
    }

    fn log(&self, record: &log::Record) {
        if record.level() > log::Level::Warn {
            return;
        }
        let owned = Record {
            level: record.level(),
            target: record.target().to_string(),
            message: record.args().to_string(),
        };
        // try_with/try_borrow_mut: a record emitted during thread-local teardown, or from inside a Display impl this same logger is formatting, has no reachable guard and is reported as an orphan rather than panicking inside log().
        let unclaimed = CAPTURED
            .try_with(|captured| match captured.try_borrow_mut() {
                Ok(mut slot) => match slot.as_mut() {
                    Some(records) => {
                        records.push(owned.clone());
                        false
                    }
                    None => true,
                },
                Err(_) => true,
            })
            .unwrap_or(true);
        if unclaimed {
            eprintln!(
                "[buckminster-test-support] orphan record (no log guard on the emitting thread; it fails the next guard to drop): {owned}"
            );
            ORPHANS
                .lock()
                .unwrap_or_else(PoisonError::into_inner)
                .push(owned);
        }
    }

    fn flush(&self) {}
}

/// Opens the strict log guard on this thread, installing the test logger on first use. `#[buckminster_test_support::test]` calls this; tests don't. Panics if a guard is already open on this thread.
pub fn log_strict() -> LogStrict {
    INSTALL.call_once(|| {
        log::set_logger(&LOGGER).expect("a logger was already installed in this test process; buckminster-test-support's strict test logger must be the only one (did a test reach buckminster_core::logging::configure?)");
        log::set_max_level(log::LevelFilter::Warn);
    });
    CAPTURED.with(|captured| {
        let mut slot = captured.borrow_mut();
        assert!(
            slot.is_none(),
            "a log guard is already open on this thread; one test holds one guard"
        );
        *slot = Some(Vec::new());
    });
    LogStrict {
        expectations: RefCell::new(Vec::new()),
        _thread_bound: PhantomData,
    }
}

impl LogStrict {
    /// Declares that this test emits one Warn or Error record at `level` that `matches` accepts. At drop, each record consumes the first declared expectation it satisfies, in emission order; one expectation absorbs one record. Prefer matching on the target, and use the message only where the target is ambiguous.
    #[track_caller]
    pub fn expect(&self, level: log::Level, matches: impl Fn(&Record) -> bool + 'static) {
        assert!(
            level <= log::Level::Warn,
            "expect takes Warn or Error; records below Warn never fail a test, so there is nothing to declare"
        );
        self.expectations.borrow_mut().push(Expectation {
            level,
            matches: Box::new(matches),
            declared_at: Location::caller(),
        });
    }

    /// The Warn and Error records this guard has captured so far, in emission order.
    pub fn records(&self) -> Vec<Record> {
        CAPTURED.with(|captured| captured.borrow().clone().unwrap_or_default())
    }
}

impl Drop for LogStrict {
    fn drop(&mut self) {
        let records = CAPTURED
            .with(|captured| captured.borrow_mut().take())
            .unwrap_or_default();
        let expectations = std::mem::take(&mut *self.expectations.borrow_mut());
        if std::thread::panicking() {
            // Only a guard opened by hand drops mid-unwind (the attribute checks after catch_unwind). Matchers are user code, and a panic from one here would abort the process, so the records are printed as evidence; orphans stay queued for the next guard that can fail.
            if !records.is_empty() {
                eprintln!("{}", describe(&records, &[], &[]));
            }
            return;
        }
        let orphans = std::mem::take(&mut *ORPHANS.lock().unwrap_or_else(PoisonError::into_inner));
        let mut met = vec![false; expectations.len()];
        let mut unexpected = Vec::new();
        for record in records {
            let slot = (0..expectations.len()).find(|&index| {
                !met[index]
                    && expectations[index].level == record.level
                    && (expectations[index].matches)(&record)
            });
            match slot {
                Some(index) => met[index] = true,
                None => unexpected.push(record),
            }
        }
        let unmet: Vec<&Expectation> = expectations
            .iter()
            .zip(met)
            .filter(|(_, met)| !met)
            .map(|(expectation, _)| expectation)
            .collect();
        if !unexpected.is_empty() || !orphans.is_empty() || !unmet.is_empty() {
            panic!("{}", describe(&unexpected, &orphans, &unmet));
        }
    }
}

fn describe(unexpected: &[Record], orphans: &[Record], unmet: &[&Expectation]) -> String {
    let mut lines = Vec::new();
    for record in unexpected {
        lines.push(format!("unexpected record (declare it with log.expect if the test emits it deliberately): {record}"));
    }
    for record in orphans {
        lines.push(format!("orphan record, emitted from a thread with no log guard and possibly by another test: {record}"));
    }
    for expectation in unmet {
        lines.push(format!(
            "unmet expectation: no {} record matched the expectation declared at {}",
            expectation.level, expectation.declared_at
        ));
    }
    format!("the strict test log guard failed:\n{}", lines.join("\n"))
}

#[cfg(test)]
mod tests {
    use super::log_strict;

    // Bare #[test] on purpose (allowlisted in tools/lib/conventions.py): these tests open and drop guards by hand to exercise the guard itself.

    #[test]
    #[should_panic(expected = "unexpected record")]
    fn an_unexpected_warn_fails_at_drop() {
        let _log = log_strict();
        log::warn!("probe unexpected warn");
    }

    #[test]
    #[should_panic(expected = "unmet expectation")]
    fn an_unmet_expectation_fails_at_drop() {
        let log = log_strict();
        log.expect(log::Level::Error, |record| {
            record.message == "probe never emitted"
        });
    }

    #[test]
    fn a_met_expectation_passes_and_info_never_counts() {
        let log = log_strict();
        log.expect(log::Level::Error, |record| record.message == "probe met");
        log::info!("probe info");
        log::error!("probe met");
    }

    #[test]
    #[should_panic(expected = "unexpected record")]
    fn one_expectation_absorbs_one_record() {
        let log = log_strict();
        log.expect(log::Level::Warn, |record| record.message == "probe twice");
        log::warn!("probe twice");
        log::warn!("probe twice");
    }

    #[test]
    #[should_panic(expected = "unmet expectation")]
    fn an_expectation_matches_its_level_only() {
        let log = log_strict();
        log.expect(log::Level::Warn, |record| record.message == "probe level");
        log::error!("probe level");
    }

    #[test]
    #[should_panic(expected = "expect takes Warn or Error")]
    fn expect_below_warn_is_refused() {
        let log = log_strict();
        log.expect(log::Level::Info, |_| true);
    }

    // The guard sees the test already unwinding: it must print instead of panicking again, which would abort the process rather than report the original failure.
    #[test]
    #[should_panic(expected = "probe original failure")]
    fn an_already_panicking_test_keeps_its_own_failure() {
        let _log = log_strict();
        log::error!("probe record during a failing test");
        panic!("probe original failure");
    }

    #[test]
    fn records_lists_this_guards_warns_and_errors_in_order() {
        let log = log_strict();
        log.expect(log::Level::Warn, |record| record.message == "probe first");
        log.expect(log::Level::Error, |record| record.message == "probe second");
        log::warn!("probe first");
        log::debug!("probe debug");
        log::error!("probe second");
        let seen: Vec<(log::Level, String)> = log
            .records()
            .into_iter()
            .map(|record| (record.level, record.message))
            .collect();
        assert_eq!(
            seen,
            vec![
                (log::Level::Warn, "probe first".to_string()),
                (log::Level::Error, "probe second".to_string())
            ]
        );
    }

    #[test]
    #[should_panic(expected = "already open on this thread")]
    fn a_second_guard_on_one_thread_is_refused() {
        let _first = log_strict();
        let _second = log_strict();
    }
}
