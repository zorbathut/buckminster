//! The app's UIKit side: the application and scene delegates, the view the game draws in, and the display link its frames run from, all on the main thread.
//!
//! UIKit calls back synchronously from inside calls into it, so nothing here holds a borrow of APP across one, nor across a frame or a call into the RLL. Each method UIKit calls that does more than answer a constant or build a configuration runs under ffi::guard: a panic must not unwind into Objective-C, and the log records it left are delivered before it returns.

use std::cell::RefCell;
use std::ptr::NonNull;

use buckminster_core::ffi::{FfiCode, FfiError, guard};
use buckminster_core::handle::Demesne;
use buckminster_core::rid::Rid;
use buckminster_input::TouchPhase;
use buckminster_rll::surface::{
    SurfaceSource, render_surface_create, render_surface_window_release,
    render_surface_window_return, render_wait_idle,
};
use buckminster_windowing::handle::Window;
use buckminster_windowing::phone::{Layout, PhoneApp, Touch};
use objc2::rc::Retained;
use objc2::runtime::{NSObject, NSObjectProtocol};
use objc2::{ClassType, MainThreadMarker, MainThreadOnly, define_class, msg_send, sel};
use objc2_foundation::{NSRunLoop, NSRunLoopCommonModes, NSSet, NSString};
use objc2_quartz_core::CADisplayLink;
use objc2_ui_kit::{
    UIApplication, UIApplicationDelegate, UIEvent, UIResponder, UIScene, UISceneConfiguration,
    UISceneConnectionOptions, UISceneDelegate, UISceneSession, UITouch, UIView, UIViewController,
    UIWindow, UIWindowScene, UIWindowSceneDelegate,
};

use crate::layout::{PointInsets, layout_from_points};

struct App {
    // The connected scene's; a scene that connects again brings its own.
    shown: Option<Shown>,
    // Made when the app is first shown, once a process, whatever scenes come and go. Paused while the app isn't shown, since UIKit goes on firing it for a while after.
    frames: Option<Retained<CADisplayLink>>,
    // Made at the first use, which is on the main thread like every other.
    phone: Option<PhoneApp<usize>>,
    // What the game presents to the window through: what the host tells when the window's view goes. One the game destroyed stays until then.
    surfaces: Vec<(Rid<Demesne>, Rid<buckminster_rll::handle::Surface>)>,
    // The window's, for the next scene too.
    title: Option<String>,
    // Whether the engine is up, which the first frame brings about.
    started: bool,
}

#[derive(Clone)]
struct Shown {
    // Keeps the view on the screen.
    window: Retained<UIWindow>,
    view: Retained<GameView>,
    // What render surfaces present to, made at the first: a sublayer of the view's own that follows its size and scale.
    layer: Option<raw_window_metal::Layer>,
}

thread_local! {
    static APP: RefCell<App> = const { RefCell::new(App { shown: None, frames: None, phone: None, surfaces: Vec::new(), title: None, started: false }) };
}

fn main_thread(call: &str) -> Result<MainThreadMarker, FfiError> {
    MainThreadMarker::new().ok_or_else(|| {
        FfiError::new(
            FfiCode::InvalidArgument,
            format!("{call}: UIKit runs on the process's main thread, and this isn't it"),
        )
    })
}

pub(crate) fn run() -> Result<(), FfiError> {
    let main_thread = main_thread("ios app run")?;
    UIApplication::main(
        None,
        Some(&NSString::from_class(AppDelegate::class())),
        main_thread,
    )
}

fn with_phone<R>(body: impl FnOnce(&mut PhoneApp<usize>) -> R) -> R {
    APP.with_borrow_mut(|app| {
        body(
            app.phone
                .get_or_insert_with(|| PhoneApp::new("host-ios::windows")),
        )
    })
}

fn shown() -> Option<Shown> {
    APP.with_borrow(|app| app.shown.clone())
}

pub(crate) fn window_create() -> Result<(Rid<Window>, Layout), FfiError> {
    const CALL: &str = "ios window create";
    main_thread(CALL)?;
    // What it shows now, which a frame may come ahead of UIKit's own report of.
    if let Some(shown) = shown() {
        let layout = view_layout(&shown.view);
        with_phone(|phone| phone.laid_out(layout));
    }
    with_phone(|phone| phone.window_open(CALL))
}

pub(crate) fn window_destroy(window: Rid<Window>) -> Result<(), FfiError> {
    const CALL: &str = "ios window destroy";
    main_thread(CALL)?;
    with_phone(|phone| phone.window_close(window, CALL))?;
    APP.with_borrow_mut(|app| {
        app.surfaces.clear();
        app.title = None;
    });
    Ok(())
}

pub(crate) fn window_set_title(window: Rid<Window>, title: &str) -> Result<(), FfiError> {
    const CALL: &str = "ios window set title";
    main_thread(CALL)?;
    with_phone(|phone| phone.window_check(window, CALL))?;
    APP.with_borrow_mut(|app| app.title = Some(title.to_string()));
    apply_title();
    Ok(())
}

// The app switcher's name for the app's screen, where it shows one.
fn apply_title() {
    let title = APP.with_borrow(|app| app.title.clone());
    if let Some(title) = title
        && let Some(scene) = shown().and_then(|shown| shown.window.windowScene())
    {
        scene.setTitle(Some(&NSString::from_str(&title)));
    }
}

pub(crate) fn window_render_surface_create(
    window: Rid<Window>,
    demesne: Rid<Demesne>,
) -> Result<Rid<buckminster_rll::handle::Surface>, FfiError> {
    const CALL: &str = "ios window render surface create";
    main_thread(CALL)?;
    with_phone(|phone| phone.window_check(window, CALL))?;
    // iOS may have taken the app's screen back meanwhile; the surface gets the next one's layer (scene_connected).
    let source = layer().map_or_else(SurfaceSource::windowless, SurfaceSource::layer);
    let surface = render_surface_create(demesne, source)?;
    if !surface.is_null() {
        APP.with_borrow_mut(|app| app.surfaces.push((demesne, surface)));
    }
    Ok(surface)
}

// The shown view's Metal layer.
fn layer() -> Option<raw_window_metal::Layer> {
    let shown = shown()?;
    if let Some(layer) = shown.layer {
        return Some(layer);
    }
    // SAFETY: the view is alive in `shown`, and only the main thread reaches one.
    let layer =
        unsafe { raw_window_metal::Layer::from_ui_view(NonNull::from(&*shown.view).cast()) };
    APP.with_borrow_mut(|app| {
        if let Some(shown) = &mut app.shown {
            shown.layer = Some(layer.clone());
        }
    });
    Some(layer)
}

pub(crate) fn suspend() -> Result<(), FfiError> {
    main_thread("ios app suspend")?;
    with_phone(PhoneApp::suspend);
    Ok(())
}

pub(crate) fn events_poll(buf: &mut [u8]) -> Result<(u32, u32), FfiError> {
    main_thread("ios events poll")?;
    Ok(with_phone(|phone| phone.poll(buf)))
}

// Runs one callback of UIKit's, which has nobody to hand a failure to.
fn entry(name: &str, body: impl FnOnce()) {
    let code = guard(|| {
        body();
        Ok(())
    });
    if code != FfiCode::Ok as i32 {
        eprintln!(
            "ios app: {name} failed with FFI code {code} (a panic, reported above, or a log sink that threw while delivering its records)"
        );
    }
}

fn scene_connected(scene: &UIScene, main_thread: MainThreadMarker) {
    let Some(scene) = scene.downcast_ref::<UIWindowScene>() else {
        log::error!("ios app: a scene connected that holds no windows; ignoring it");
        return;
    };
    let window = UIWindow::initWithWindowScene(UIWindow::alloc(main_thread), scene);
    let view: Retained<GameView> = unsafe { msg_send![GameView::alloc(main_thread), init] };
    view.setMultipleTouchEnabled(true);
    // A view that draws nothing of its own through UIKit has one pixel per point until told otherwise. The screen's own, so a frame's pixels are the display's even on the phones that show UIKit's at another size.
    view.setContentScaleFactor(scene.screen().nativeScale());
    let controller: Retained<GameViewController> =
        unsafe { msg_send![GameViewController::alloc(main_thread), init] };
    controller.setView(Some(&view));
    window.setRootViewController(Some(&controller));
    window.makeKeyAndVisible();
    // One still there lost its place to this one, whether or not UIKit says so later.
    release_view();
    // The old one is dropped outside the borrow, since releasing it calls UIKit.
    let previous = APP.with_borrow_mut(|app| {
        app.shown.replace(Shown {
            window,
            view,
            layer: None,
        })
    });
    drop(previous);
    apply_title();
    if let Some(layer) = layer() {
        each_surface("draw on the app's new screen", |demesne, surface| {
            render_surface_window_return(demesne, surface, SurfaceSource::layer(layer.clone()))
        });
    }
}

// The game's surfaces let go of the shown view, and draw again in the next one (scene_connected).
fn release_view() {
    if APP.with_borrow(|app| app.shown.is_none()) {
        return;
    }
    each_surface("let go of the app's screen", render_surface_window_release);
}

// Tells each of the game's surfaces, forgetting those the game has destroyed, for which `tell` returns false.
fn each_surface(
    what: &str,
    tell: impl Fn(Rid<Demesne>, Rid<buckminster_rll::handle::Surface>) -> Result<bool, FfiError>,
) {
    let mut surfaces = APP.with_borrow_mut(|app| std::mem::take(&mut app.surfaces));
    surfaces.retain(|&(demesne, surface)| match tell(demesne, surface) {
        Ok(alive) => alive,
        Err(error) => {
            log::error!(
                "ios app: render surface {:#x} can't {what}: {}",
                surface.raw(),
                error.message
            );
            true
        }
    });
    APP.with_borrow_mut(|app| app.surfaces = surfaces);
}

// iOS takes a hidden app's scene back when it wants the memory, and connects another when the app returns. The game keeps its window all the while.
fn scene_disconnected(scene: &UIScene) {
    let current = shown().and_then(|shown| shown.window.windowScene());
    // Not the shown one's: another replaced it already.
    if !current.is_some_and(|current| std::ptr::eq::<UIScene>(&**current, scene)) {
        return;
    }
    release_view();
    let previous = APP.with_borrow_mut(|app| app.shown.take());
    drop(previous);
}

fn scene_shown(delegate: &SceneDelegate) {
    if APP.with_borrow(|app| app.frames.is_some()) {
        with_phone(PhoneApp::resume);
        set_paused(false);
        return;
    }
    let link = unsafe { CADisplayLink::displayLinkWithTarget_selector(delegate, sel!(frame:)) };
    unsafe { link.addToRunLoop_forMode(&NSRunLoop::mainRunLoop(), NSRunLoopCommonModes) };
    APP.with_borrow_mut(|app| app.frames = Some(link));
}

fn set_paused(paused: bool) {
    let link = APP.with_borrow(|app| app.frames.clone());
    if let Some(link) = link {
        link.setPaused(paused);
    }
}

unsafe extern "C" {
    fn _exit(code: std::ffi::c_int) -> !;
}

// Guards itself. Once the frames stop, the engine has shut down or failed, having said which, and an exit code reaches nobody.
fn frame() {
    if !buckminster_core::frames::run() {
        // At once, with nothing torn down: UIKit is up the stack, and exit() would release its objects under it. The streams have nothing left to flush (core's console_write).
        unsafe { _exit(0) };
    }
}

// iOS stops the app soon after this returns, and ends one that uses the GPU meanwhile, so the engine is suspended and the GPU idle by then.
fn scene_hidden() {
    let mut started = false;
    entry("hiding the app", || {
        set_paused(true);
        with_phone(PhoneApp::suspend);
        started = APP.with_borrow(|app| app.started);
    });
    // Before the first frame there is no engine to tell, and running one would only start it in the background.
    if !started {
        return;
    }
    // Outside the entry, since a frame guards itself.
    frame();
    entry("waiting for the GPU", render_wait_idle);
}

define_class!(
    #[unsafe(super(UIResponder, NSObject))]
    #[thread_kind = MainThreadOnly]
    #[name = "BuckminsterAppDelegate"]
    struct AppDelegate;

    unsafe impl NSObjectProtocol for AppDelegate {}

    unsafe impl UIApplicationDelegate for AppDelegate {
        #[unsafe(method_id(application:configurationForConnectingSceneSession:options:))]
        fn configuration(
            &self,
            _application: &UIApplication,
            session: &UISceneSession,
            _options: &UISceneConnectionOptions,
        ) -> Retained<UISceneConfiguration> {
            let configuration = UISceneConfiguration::configurationWithName_sessionRole(
                None,
                &session.role(),
                self.mtm(),
            );
            unsafe { configuration.setDelegateClass(Some(SceneDelegate::class())) };
            configuration
        }
    }
);

define_class!(
    #[unsafe(super(UIResponder, NSObject))]
    #[thread_kind = MainThreadOnly]
    #[name = "BuckminsterSceneDelegate"]
    struct SceneDelegate;

    impl SceneDelegate {
        #[unsafe(method(frame:))]
        fn frame(&self, _link: &CADisplayLink) {
            frame();
            APP.with_borrow_mut(|app| app.started = true);
        }
    }

    unsafe impl NSObjectProtocol for SceneDelegate {}

    unsafe impl UISceneDelegate for SceneDelegate {
        #[unsafe(method(scene:willConnectToSession:options:))]
        fn connected(
            &self,
            scene: &UIScene,
            _session: &UISceneSession,
            _options: &UISceneConnectionOptions,
        ) {
            entry("connecting a scene", || {
                scene_connected(scene, self.mtm())
            });
        }

        #[unsafe(method(sceneWillEnterForeground:))]
        fn shown(&self, _scene: &UIScene) {
            entry("showing the app", || scene_shown(self));
        }

        #[unsafe(method(sceneDidBecomeActive:))]
        fn activated(&self, _scene: &UIScene) {
            entry("activating the app", || {
                with_phone(|phone| phone.active(true))
            });
        }

        #[unsafe(method(sceneWillResignActive:))]
        fn deactivating(&self, _scene: &UIScene) {
            entry("deactivating the app", || {
                with_phone(|phone| phone.active(false))
            });
        }

        #[unsafe(method(sceneDidEnterBackground:))]
        fn hidden(&self, _scene: &UIScene) {
            scene_hidden();
        }

        #[unsafe(method(sceneDidDisconnect:))]
        fn disconnected(&self, scene: &UIScene) {
            entry("disconnecting a scene", || scene_disconnected(scene));
        }
    }

    unsafe impl UIWindowSceneDelegate for SceneDelegate {}
);

define_class!(
    // A game has the whole screen: the system's own bars only where the player asks for them.
    #[unsafe(super(UIViewController, UIResponder, NSObject))]
    #[thread_kind = MainThreadOnly]
    #[name = "BuckminsterViewController"]
    struct GameViewController;

    impl GameViewController {
        #[unsafe(method(prefersStatusBarHidden))]
        fn status_bar_hidden(&self) -> bool {
            true
        }

        #[unsafe(method(prefersHomeIndicatorAutoHidden))]
        fn home_indicator_hidden(&self) -> bool {
            true
        }
    }
);

define_class!(
    #[unsafe(super(UIView, UIResponder, NSObject))]
    #[thread_kind = MainThreadOnly]
    #[name = "BuckminsterView"]
    struct GameView;

    impl GameView {
        #[unsafe(method(layoutSubviews))]
        fn laid_out(&self) {
            unsafe { msg_send![super(self), layoutSubviews] }
            entry("laying the app out", || {
                let layout = view_layout(self);
                with_phone(|phone| phone.laid_out(layout));
            });
        }

        // Can change with no new layout, as when the system's bars come and go.
        #[unsafe(method(safeAreaInsetsDidChange))]
        fn safe_area_changed(&self) {
            unsafe { msg_send![super(self), safeAreaInsetsDidChange] }
            self.setNeedsLayout();
        }

        #[unsafe(method(touchesBegan:withEvent:))]
        fn touches_began(&self, touches: &NSSet<UITouch>, _event: Option<&UIEvent>) {
            touched(self, touches, TouchPhase::Down, false);
        }

        #[unsafe(method(touchesMoved:withEvent:))]
        fn touches_moved(&self, touches: &NSSet<UITouch>, _event: Option<&UIEvent>) {
            touched(self, touches, TouchPhase::Move, false);
        }

        #[unsafe(method(touchesEnded:withEvent:))]
        fn touches_ended(&self, touches: &NSSet<UITouch>, _event: Option<&UIEvent>) {
            touched(self, touches, TouchPhase::Up, false);
        }

        #[unsafe(method(touchesCancelled:withEvent:))]
        fn touches_cancelled(&self, touches: &NSSet<UITouch>, _event: Option<&UIEvent>) {
            touched(self, touches, TouchPhase::Up, true);
        }
    }
);

fn view_layout(view: &GameView) -> Layout {
    let size = view.bounds().size;
    let insets = view.safeAreaInsets();
    let safe_area = PointInsets {
        left: insets.left,
        top: insets.top,
        right: insets.right,
        bottom: insets.bottom,
    };
    layout_from_points(
        size.width,
        size.height,
        safe_area,
        view.contentScaleFactor(),
    )
}

fn touched(view: &GameView, touches: &NSSet<UITouch>, phase: TouchPhase, cancelled: bool) {
    entry("a touch", || {
        let scale = view.contentScaleFactor();
        let touches = touches
            .iter()
            .map(|touch| {
                let at = touch.locationInView(Some(view));
                Touch {
                    // UIKit keeps one object per finger from its landing to its lift.
                    id: std::ptr::from_ref(&*touch) as usize,
                    x: (at.x * scale) as f32,
                    y: (at.y * scale) as f32,
                }
            })
            .collect();
        with_phone(|phone| phone.touched(phase, cancelled, touches));
    });
}
