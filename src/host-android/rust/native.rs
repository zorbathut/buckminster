//! The NDK objects the host holds, each let go when it drops.

use std::ffi::c_void;
use std::ptr::NonNull;

use raw_window_handle::{
    AndroidNdkWindowHandle, DisplayHandle, HandleError, HasDisplayHandle, HasWindowHandle,
    RawWindowHandle, WindowHandle,
};

/// A window Android gave the app to draw in. Android may take the window itself back at any time, which leaves this usable and drawing in it an error.
pub(crate) struct NativeWindow(NonNull<ndk_sys::ANativeWindow>);

// SAFETY: a native window is counted and locked by Android; any thread may use it.
unsafe impl Send for NativeWindow {}

impl NativeWindow {
    /// The window behind an android.view.Surface, or None when it has none any more.
    ///
    /// # Safety
    ///
    /// `env` is the calling thread's JNI environment, and `surface` a Surface's handle valid in it.
    pub(crate) unsafe fn from_surface(
        env: *mut c_void,
        surface: *mut c_void,
    ) -> Option<NativeWindow> {
        // SAFETY: the caller's.
        NonNull::new(unsafe { ndk_sys::ANativeWindow_fromSurface(env.cast(), surface.cast()) })
            .map(NativeWindow)
    }
}

impl Clone for NativeWindow {
    fn clone(&self) -> NativeWindow {
        // SAFETY: held, so alive.
        unsafe { ndk_sys::ANativeWindow_acquire(self.0.as_ptr()) };
        NativeWindow(self.0)
    }
}

impl Drop for NativeWindow {
    fn drop(&mut self) {
        // SAFETY: this holds it once.
        unsafe { ndk_sys::ANativeWindow_release(self.0.as_ptr()) };
    }
}

impl HasWindowHandle for NativeWindow {
    fn window_handle(&self) -> Result<WindowHandle<'_>, HandleError> {
        let handle = AndroidNdkWindowHandle::new(self.0.cast());
        // SAFETY: the window lives as long as this does, which the borrow holds.
        Ok(unsafe { WindowHandle::borrow_raw(RawWindowHandle::AndroidNdk(handle)) })
    }
}

impl HasDisplayHandle for NativeWindow {
    fn display_handle(&self) -> Result<DisplayHandle<'_>, HandleError> {
        Ok(DisplayHandle::android())
    }
}

/// The looper of the thread that made it: what that thread sleeps in, and any other wakes it by.
pub(crate) struct Looper(NonNull<ndk_sys::ALooper>);

// SAFETY: waking a looper is for any thread; only `sleep`, which its own thread calls, isn't.
unsafe impl Send for Looper {}

impl Looper {
    pub(crate) fn of_this_thread() -> Looper {
        // SAFETY: makes this thread's looper, or finds the one it has.
        let looper = NonNull::new(unsafe { ndk_sys::ALooper_prepare(0) })
            .expect("Android gives every thread that asks a looper");
        // SAFETY: just returned, so alive.
        unsafe { ndk_sys::ALooper_acquire(looper.as_ptr()) };
        Looper(looper)
    }

    pub(crate) fn wake(&self) {
        // SAFETY: held, so alive.
        unsafe { ndk_sys::ALooper_wake(self.0.as_ptr()) };
    }

    /// Sleeps until something wakes this thread or a frame it asked for is due.
    pub(crate) fn sleep() {
        // SAFETY: no out parameters.
        unsafe {
            ndk_sys::ALooper_pollOnce(
                -1,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
            )
        };
    }
}

impl Drop for Looper {
    fn drop(&mut self) {
        // SAFETY: this holds it once.
        unsafe { ndk_sys::ALooper_release(self.0.as_ptr()) };
    }
}

/// Has the display's next refresh call `refreshed` from this thread's `Looper::sleep`.
pub(crate) fn at_next_refresh(refreshed: unsafe extern "C" fn(i64, *mut c_void)) {
    // SAFETY: called on a thread with a looper, whose choreographer this is.
    unsafe {
        ndk_sys::AChoreographer_postFrameCallback64(
            ndk_sys::AChoreographer_getInstance(),
            Some(refreshed),
            std::ptr::null_mut(),
        );
    }
}
