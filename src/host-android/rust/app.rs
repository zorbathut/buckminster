//! The app's native side, across its two threads. Android's UI thread runs the activities, and reports what happens to them; the engine's thread, which `run` takes over, sleeps between display refreshes, takes the reports in the order they came, and runs the frames.
//!
//! The UI thread waits for the engine's where Android needs an answer before its callback returns: when the window goes (`window_taken`), and when the app leaves the screen (`hidden`). The engine's thread never waits for the UI thread, or each could be waiting for the other.

use std::cell::{Cell, RefCell};
use std::ffi::c_void;
use std::sync::mpsc::{Receiver, RecvTimeoutError, channel};
use std::time::Duration;

use buckminster_core::ffi::{FfiCode, FfiError, guard};
use buckminster_core::handle::Demesne;
use buckminster_core::lock::Mutex;
use buckminster_core::lock_class;
use buckminster_core::rid::Rid;
use buckminster_rll::handle::Surface;
use buckminster_rll::surface::{SurfaceSource, render_wait_idle};
use buckminster_rll::windowsurfaces::WindowSurfaces;
use buckminster_windowing::handle::Window;
use buckminster_windowing::phone::Layout;

use crate::activities::{Activities, Run};
use crate::inputs::{Buttons, Key};
use crate::native::{Looper, NativeWindow, at_next_refresh};
pub(crate) use crate::report::Report;
use crate::streams;

type PhoneApp = buckminster_windowing::phone::PhoneApp<Key, i32, i32>;

/// How long Android's UI thread waits for the engine before it says so, and as the app leaves the screen, before it goes on without it: well within the ten seconds Android gives an app to stop.
const PATIENCE: Duration = Duration::from_secs(4);

struct Shared {
    reports: Vec<(u64, Report)>,
    // The newest window Android gave, and the activity it is in.
    window: Option<(u64, NativeWindow)>,
    run: Run,
    // The activity whose window the game's surfaces draw in.
    drawing_in: Option<u64>,
    // The engine's thread's, while it runs the app.
    looper: Option<Looper>,
    // From the frame that starts the engine until the engine is ready, a game's load included, any of which may take seconds.
    starting: bool,
}

lock_class! { LOCK_SHARED }

static SHARED: Mutex<Shared> = Mutex::new(
    &LOCK_SHARED,
    Shared {
        reports: Vec::new(),
        window: None,
        run: Run::new(),
        drawing_in: None,
        looper: None,
        starting: false,
    },
);

fn with_shared<R>(body: impl FnOnce(&mut Shared) -> R) -> R {
    body(&mut SHARED.lock().expect("nothing panics while holding it"))
}

// --- The UI thread's side ---

pub(crate) fn report(activity: u64, report: Report) {
    with_shared(|shared| shared.push(activity, report));
}

impl Shared {
    fn push(&mut self, activity: u64, report: Report) {
        if self.run.ended() {
            // Dropped, and with it the sender of one that waits, which ends the wait.
            return;
        }
        self.reports.push((activity, report));
        // None before `run`, which looks for reports before it first sleeps.
        if let Some(looper) = &self.looper {
            looper.wake();
        }
    }
}

/// The app was launched again, into this activity.
pub(crate) fn launched(activity: u64) {
    with_shared(|shared| {
        let launch = shared.run.launched();
        shared.push(activity, Report::Launched(launch));
    });
}

/// The activity has a window to draw in, whose layout it reported first.
pub(crate) fn window_given(activity: u64, env: u64, surface: u64) -> Result<(), FfiError> {
    // SAFETY: the export's contract (lib.rs): this thread's JNI environment, and a Surface's handle that the caller keeps alive until this returns.
    let window = unsafe { NativeWindow::from_surface(env as *mut c_void, surface as *mut c_void) };
    let Some(window) = window else {
        return Err(FfiError::new(
            FfiCode::External,
            "android window given: Android's surface has no window",
        ));
    };
    with_shared(|shared| {
        // An older activity's may come after the newer has its own, which would lose it.
        if shared.window.as_ref().is_none_or(|(of, _)| *of <= activity) {
            shared.window = Some((activity, window));
            shared.push(activity, Report::WindowGiven);
        }
    });
    Ok(())
}

/// Android takes the activity's window back as this returns, so it waits until nothing draws there, however long: drawing in a window that is gone is worse than an app that hangs. At once when nothing does, as before the game made its surface.
pub(crate) fn window_taken(activity: u64) {
    let waiting = with_shared(|shared| {
        if matches!(&shared.window, Some((of, _)) if *of == activity) {
            shared.window = None;
        }
        (shared.drawing_in == Some(activity)).then(|| {
            let (done, waiting) = channel();
            shared.push(activity, Report::WindowTaken(done));
            waiting
        })
    });
    let Some(waiting) = waiting else {
        return;
    };
    if !waited(&waiting) {
        log::error!(
            "android window: Android is taking the window back, and the game has drawn in it for {PATIENCE:?} since; the app hangs until it stops"
        );
        // An error means the run ended, which let go of it too.
        let _ended = waiting.recv();
    }
}

/// The activity left the screen, after which Android may end the process without a word. Waits until the game heard so, which is when it saves, but only so long.
pub(crate) fn hidden(activity: u64) {
    let waiting = with_shared(|shared| {
        let (done, waiting) = channel();
        shared.push(activity, Report::Hidden(done));
        // The game hears of it once it is up, and has nothing to save before.
        (!shared.starting).then_some(waiting)
    });
    if let Some(waiting) = waiting
        && !waited(&waiting)
    {
        log::error!(
            "android app: the game took more than {PATIENCE:?} to suspend, so Android goes on without it, and may end it before what it is saving is written"
        );
    }
}

/// Whether the run was over before it could go on in this activity, or after a launch into it.
pub(crate) fn run_missed(activity: u64) -> bool {
    with_shared(|shared| shared.run.missed(activity))
}

/// The process will have no run, so nothing its activities report is waited for.
pub(crate) fn run_refused() {
    with_shared(|shared| {
        shared.run.refused();
        shared.reports.clear();
    });
}

// Whether the engine's thread answered in time, or is gone.
fn waited(waiting: &Receiver<()>) -> bool {
    !matches!(
        waiting.recv_timeout(PATIENCE),
        Err(RecvTimeoutError::Timeout)
    )
}

// --- The process's output streams ---

pub(crate) fn streams_begin() -> Result<(), FfiError> {
    streams::begin().map_err(|error| streams_failed("begin", &error))
}

pub(crate) fn streams_end() -> Result<(), FfiError> {
    streams::end().map_err(|error| streams_failed("end", &error))
}

fn streams_failed(what: &str, error: &std::io::Error) -> FfiError {
    FfiError::new(
        FfiCode::External,
        format!("android streams {what}: {error}"),
    )
}

// --- The engine's thread's side ---

struct App {
    activities: Activities,
    phone: PhoneApp,
    buttons: Buttons,
    // Whether the engine is up, which the first frame brings about.
    started: bool,
    // The app has no window to wait for.
    headless: bool,
    // The newest launch there was no frame since (Run::answered).
    launch: Option<u64>,
}

thread_local! {
    static APP: RefCell<Option<App>> = const { RefCell::new(None) };
    static SURFACES: WindowSurfaces = const { WindowSurfaces::new("android app") };
    static REFRESH: Cell<Refresh> = const { Cell::new(Refresh::Unasked) };
}

// The display's next refresh, which a frame waits for.
#[derive(Clone, Copy, PartialEq)]
enum Refresh {
    Unasked,
    Asked,
    Came,
}

fn with_app<R>(body: impl FnOnce(&mut App) -> R) -> R {
    APP.with_borrow_mut(|app| {
        body(
            app.as_mut()
                .expect("only what run calls, on its thread, gets here"),
        )
    })
}

// For the exports the game's calls reach, which may come from another thread.
fn with_app_of<R>(call: &str, body: impl FnOnce(&mut App) -> R) -> Result<R, FfiError> {
    APP.with_borrow_mut(|app| match app {
        Some(app) => Ok(body(app)),
        None => Err(FfiError::new(
            FfiCode::InvalidArgument,
            format!("{call}: the app runs on another thread, or not at all"),
        )),
    })
}

pub(crate) fn run(headless: bool) -> Result<(), FfiError> {
    let looper = Looper::of_this_thread();
    let refused = with_shared(|shared| {
        let refused = shared.run.ended() || shared.looper.is_some();
        if !refused {
            shared.looper = Some(looper);
        }
        refused
    });
    if refused {
        return Err(FfiError::new(
            FfiCode::InvalidArgument,
            "android app run: the process has had its run",
        ));
    }
    APP.set(Some(App {
        activities: Activities::default(),
        phone: PhoneApp::new("host-android::windows"),
        buttons: Buttons::default(),
        started: false,
        headless,
        launch: None,
    }));
    while turn() {
        Looper::sleep();
    }
    with_shared(|shared| {
        shared.run.over();
        shared.looper = None;
        shared.drawing_in = None;
        // Those who wait for an answer stop as their reports go.
        shared.reports.clear();
    });
    APP.set(None);
    Ok(())
}

unsafe extern "C" fn refreshed(_time: i64, _data: *mut c_void) {
    REFRESH.set(Refresh::Came);
}

// Once until it comes, however many reports wake the thread meanwhile.
fn refresh_ask() {
    if REFRESH.get() != Refresh::Asked {
        REFRESH.set(Refresh::Asked);
        at_next_refresh(refreshed);
    }
}

// Whatever woke the thread: the reports that came, then a frame, if the display refreshed since the last. False ends the run.
fn turn() -> bool {
    for (activity, report) in with_shared(|shared| std::mem::take(&mut shared.reports)) {
        if !take(activity, report) {
            return false;
        }
    }
    let (due, started, ending) = with_app(|app| {
        let startable =
            app.headless || with_shared(|shared| shared.window_of(&app.activities).is_some());
        (
            app.activities.frame_due(app.started, startable),
            app.started,
            app.activities.ending(),
        )
    });
    if ending && !started {
        return false;
    }
    if !due {
        return true;
    }
    // The last one needs no refresh, which a screen that is off never gives.
    if REFRESH.get() != Refresh::Came && !ending {
        refresh_ask();
        return true;
    }
    let more = frame();
    if more {
        // Not by the first, which starts the engine, or is put off.
        if started && let Some(launch) = with_app(|app| app.launch.take()) {
            with_shared(|shared| shared.run.answered(launch));
        }
        refresh_ask();
    }
    more
}

// Guards itself. No borrow is held, since a frame calls the exports below.
fn frame() -> bool {
    if with_app(|app| app.started) {
        return buckminster_core::frames::run();
    }
    // Reports that came since the last were taken go first: they may say that the app is off the screen again, whose sender nobody would tell to not wait for the start.
    if !with_shared(|shared| {
        shared.starting = shared.reports.is_empty();
        shared.starting
    }) {
        return true;
    }
    let more = buckminster_core::frames::run();
    with_app(|app| app.started = true);
    more
}

/// The engine is ready, so what the activity reports from here on is waited for.
pub(crate) fn ready() {
    with_shared(|shared| shared.starting = false);
}

impl Shared {
    // The window of the activity the run is in.
    fn window_of(&self, activities: &Activities) -> Option<NativeWindow> {
        match &self.window {
            Some((activity, window)) if activities.is_current(*activity) => Some(window.clone()),
            _ => None,
        }
    }
}

// Runs one report's part, which has nobody to hand a failure to.
fn entry(name: &str, body: impl FnOnce()) {
    let code = guard(|| {
        body();
        Ok(())
    });
    if code != FfiCode::Ok as i32 {
        eprintln!(
            "android app: {name} failed with FFI code {code} (a panic, reported above, or a log sink that threw while delivering its records)"
        );
    }
}

// Takes one report. False ends the run. A report that is answered is, however it went, as its sender drops.
fn take(activity: u64, report: Report) -> bool {
    match report {
        Report::Attached => {
            // The older one's window is still there, and Android soon takes it; the app is hidden until the new one shows.
            let was_shown = with_app(|app| app.activities.attach(activity));
            let more = !was_shown || suspend_app();
            with_app(|app| app.phone.active(false));
            if more {
                with_shared(|shared| shared.run.went_on_in(activity));
            }
            return more;
        }
        Report::Detached { for_good } => {
            with_app(|app| app.activities.detach(activity, for_good));
        }
        Report::Launched(launch) => with_app(|app| app.launch = Some(launch)),
        Report::Shown => {
            if with_app(|app| app.activities.show(activity, true)) {
                with_app(|app| app.phone.resume());
                entry("showing the app", window_return);
            }
        }
        Report::Hidden(_done) => {
            if with_app(|app| app.activities.show(activity, false)) {
                return suspend_app();
            }
        }
        Report::WindowGiven => {
            if with_app(|app| app.activities.is_current(activity) && app.activities.shown()) {
                entry("drawing in the app's window", window_return);
            }
        }
        Report::WindowTaken(_done) => {
            // An older activity's was let go as the newer came.
            if with_app(|app| app.activities.is_current(activity)) {
                entry("letting go of the app's window", window_release);
            }
        }
        Report::LaidOut(layout) => told(activity, |phone| phone.laid_out(layout)),
        Report::Focused(focused) => told(activity, |phone| phone.active(focused)),
        Report::Touched {
            phase,
            cancelled,
            touch,
        } => {
            told(activity, |phone| {
                phone.touched(phase, cancelled, vec![touch]);
            });
        }
        Report::Key(key) => told(activity, |phone| phone.key(key)),
        Report::Moused {
            over,
            x,
            y,
            buttons,
            modifiers,
        } => {
            // Whether or not the window is told, so a button that went down before it had the mouse isn't one that went down since.
            let changed = with_app(|app| app.buttons.changed(buttons));
            told(activity, |phone| {
                phone.mouse_moved(over, x, y, modifiers);
                for (button, name, pressed) in changed {
                    phone.mouse_button(button, name, pressed, modifiers);
                }
            });
        }
        Report::Wheeled {
            delta_x,
            delta_y,
            modifiers,
        } => told(activity, |phone| {
            phone.mouse_wheel(delta_x, delta_y, modifiers);
        }),
        Report::BackRequested => told(activity, PhoneApp::back_requested),
    }
    true
}

fn told(activity: u64, body: impl FnOnce(&mut PhoneApp)) {
    with_app(|app| {
        if app.activities.is_current(activity) {
            body(&mut app.phone);
        }
    });
}

// The app is off the screen. The window goes first, since a slow save would else hold up Android's taking it. Then one frame, for the game to hear of it in, and the GPU's work is done with.
fn suspend_app() -> bool {
    entry("letting go of the app's window", window_release);
    // No engine to tell, now or once it is up.
    if !with_app(|app| app.started) {
        return true;
    }
    with_app(|app| app.phone.suspend());
    let more = buckminster_core::frames::run();
    entry("waiting for the GPU", render_wait_idle);
    more
}

// The game's surfaces let go of the window, and draw again in the next one (window_return).
fn window_release() {
    if with_shared(|shared| shared.drawing_in).is_none() {
        return;
    }
    SURFACES.with(WindowSurfaces::window_release);
    with_shared(|shared| shared.drawing_in = None);
}

fn window_return() {
    if SURFACES.with(WindowSurfaces::is_empty) || with_shared(|shared| shared.drawing_in).is_some()
    {
        return;
    }
    let Some(window) = window_to_draw_in() else {
        return;
    };
    SURFACES.with(|surfaces| surfaces.window_return(|| SurfaceSource::window(window.clone())));
}

// The window of the run's activity, which Android then can't take back without asking (window_taken). None while it has none.
fn window_to_draw_in() -> Option<NativeWindow> {
    with_app(|app| {
        with_shared(|shared| {
            let window = shared.window_of(&app.activities)?;
            shared.drawing_in = app.activities.current();
            Some(window)
        })
    })
}

pub(crate) fn ending() -> Result<bool, FfiError> {
    with_app_of("android app ending", |app| app.activities.ending())
}

pub(crate) fn suspend() -> Result<(), FfiError> {
    with_app_of("android app suspend", |app| app.phone.suspend())
}

pub(crate) fn events_poll(buf: &mut [u8]) -> Result<(u32, u32), FfiError> {
    with_app_of("android events poll", |app| app.phone.poll(buf))
}

pub(crate) fn window_create() -> Result<(Rid<Window>, Layout), FfiError> {
    const CALL: &str = "android window create";
    with_app_of(CALL, |app| app.phone.window_open(CALL))?
}

pub(crate) fn window_destroy(window: Rid<Window>) -> Result<(), FfiError> {
    const CALL: &str = "android window destroy";
    with_app_of(CALL, |app| {
        app.phone.window_close(window, CALL)?;
        SURFACES.with(WindowSurfaces::forget);
        Ok(())
    })?
}

pub(crate) fn window_check(window: Rid<Window>, call: &str) -> Result<(), FfiError> {
    with_app_of(call, |app| app.phone.window_check(window, call))?
}

pub(crate) fn window_render_surface_create(
    window: Rid<Window>,
    demesne: Rid<Demesne>,
) -> Result<Rid<Surface>, FfiError> {
    window_check(window, "android window render surface create")?;
    // Android may have taken the window back meanwhile, or the app be off the screen; the surface gets the next one (window_return).
    let shown = with_app(|app| app.activities.shown());
    let source = match shown.then(window_to_draw_in).flatten() {
        Some(native) => match SurfaceSource::window(native) {
            Some(source) => Some(source),
            // Reported by the RLL.
            None => return Ok(Rid::NULL),
        },
        None => None,
    };
    SURFACES.with(|surfaces| surfaces.create(demesne, source))
}
