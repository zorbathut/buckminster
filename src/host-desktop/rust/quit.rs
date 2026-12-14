//! macOS's Quit (Cmd+Q, the app menu's Quit, the Dock's, a quit Apple Event, logout) as a close request on every window, so a game exits through its close path as it does on the close button or Alt+F4. AppKit asks its application delegate `applicationShouldTerminate:` before terminating, and with no answer exits the process, skipping the engine's teardown; winit's delegate gives none and winit has no hook for it, so one is added to winit's delegate class at runtime, answering Cancel and latching the request for the pump. Cancelling during a logout aborts the logout, the price of having no reply to give later (NSTerminateLater) until the engine can say it has torn down. See WAITING.md "winit: no applicationShouldTerminate hook".

use std::cell::Cell;
use std::ffi::{CStr, c_char};

use objc2::ffi::{NSUInteger, class_addMethod};
use objc2::runtime::{AnyClass, AnyObject, Imp, Sel};
use objc2::sel;

// winit 0.30's application delegate class (platform_impl/macos/app_state.rs), an internal name, so a winit that renames it is caught by the error below.
const DELEGATE_CLASS: &CStr = c"WinitApplicationDelegate";
// NSApplicationTerminateReply's NSTerminateCancel.
const TERMINATE_CANCEL: NSUInteger = 0;
// The method's type encoding: an NSUInteger reply (unsigned long on 64-bit Apple targets), self, _cmd and the sender.
const TYPES: &CStr = c"Q@:@";

thread_local! {
    // Set by the delegate method, on the main thread inside a pump, and taken by the pump after it: AppKit calls the method while the platform's state is borrowed.
    static REQUESTED: Cell<bool> = const { Cell::new(false) };
}

extern "C-unwind" fn should_terminate(
    _this: &AnyObject,
    _cmd: Sel,
    _sender: *mut AnyObject,
) -> NSUInteger {
    REQUESTED.with(|requested| requested.set(true));
    TERMINATE_CANCEL
}

/// Adds the hook to winit's delegate class. Called once, on the main thread, after the event loop (which registers the class) exists. A class that's missing, or already answers the question (a winit that grew its own answer), is logged as an error and left as it is, so Quit then exits the process as AppKit does by default.
pub fn install() {
    let Some(class) = AnyClass::get(DELEGATE_CLASS) else {
        log::error!(
            "macOS Quit hook: winit's application delegate class {DELEGATE_CLASS:?} isn't registered, so Quit exits the process without the engine's teardown"
        );
        return;
    };
    let method =
        should_terminate as extern "C-unwind" fn(&AnyObject, Sel, *mut AnyObject) -> NSUInteger;
    // SAFETY: the class is a registered Objective-C class; the implementation's signature is the one TYPES encodes and AppKit calls the selector with; the type string is NUL-terminated and static.
    let added = unsafe {
        class_addMethod(
            (class as *const AnyClass).cast_mut(),
            sel!(applicationShouldTerminate:),
            std::mem::transmute::<
                extern "C-unwind" fn(&AnyObject, Sel, *mut AnyObject) -> NSUInteger,
                Imp,
            >(method),
            TYPES.as_ptr() as *const c_char,
        )
    };
    if !added.as_bool() {
        log::error!(
            "macOS Quit hook: winit's application delegate already answers applicationShouldTerminate:, so Quit does what winit makes of it rather than asking each window to close"
        );
    }
}

/// Whether Quit was asked for since the last call.
pub fn take_requested() -> bool {
    REQUESTED.with(|requested| requested.replace(false))
}
