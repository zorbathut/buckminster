//! Live windowing smoke test. Needs a display server, so it is #[ignore]d; run manually with `cargo test -p buckminster-host-desktop window_live -- --ignored` (cwd src/).
//!
//! It shares the lib test binary's process, and the platform layer is a per-process singleton (one winit EventLoop, latched to its first thread), so no other test in this binary may touch the platform layer while this one exists.

#[buckminster_test_support::test]
#[ignore = "needs a display server; run manually"]
fn create_pump_destroy_round_trip() {
    let mut window: u64 = 0;
    let mut width: u32 = 0;
    let mut height: u32 = 0;
    let mut scale: f32 = 0.0;
    let title = "buckminster window_live probe";
    let code = unsafe {
        crate::platform::buckminster_window_create(
            title.as_ptr(),
            title.len(),
            320,
            240,
            buckminster_windowing::WindowSizeUnit::Physical as u32,
            &mut window,
            &mut width,
            &mut height,
            &mut scale,
        )
    };
    assert_eq!(
        code, 0,
        "window create failed (is a display server available?)"
    );
    assert_ne!(window, 0);
    assert!(
        scale > 0.0,
        "a created window reports a positive display scale, got {scale}"
    );

    // A few pumps to let the compositor configure the window; poll everything that shows up.
    let mut seen_any = false;
    for _ in 0..20 {
        assert_eq!(crate::platform::buckminster_platform_pump(), 0);
        let mut buf = [0u8; 1024];
        let mut written: u32 = 0;
        let mut remaining: u32 = 0;
        let poll = unsafe {
            crate::platform::buckminster_platform_events_poll(
                buf.as_mut_ptr(),
                buf.len(),
                &mut written,
                &mut remaining,
            )
        };
        assert_eq!(poll, 0);
        // Header is type_id u64 + size u32; every windowing/key payload starts with the window rid.
        let mut cursor = 0;
        while cursor < written as usize {
            let size =
                u32::from_ne_bytes(buf[cursor + 8..cursor + 12].try_into().unwrap()) as usize;
            let target = u64::from_ne_bytes(buf[cursor + 12..cursor + 20].try_into().unwrap());
            assert_eq!(
                target, window,
                "events should attach to the one live window"
            );
            seen_any = true;
            cursor += 12 + size;
        }
        assert_eq!(cursor, written as usize, "poll writes whole records only");
        std::thread::sleep(std::time::Duration::from_millis(10));
    }

    let new_title = "buckminster window_live probe (retitled)";
    assert_eq!(
        unsafe {
            crate::platform::buckminster_window_set_title(
                window,
                new_title.as_ptr(),
                new_title.len(),
            )
        },
        0
    );

    assert_eq!(crate::platform::buckminster_window_destroy(window), 0);
    // A stale handle must fail, never alias.
    assert_ne!(crate::platform::buckminster_window_destroy(window), 0);

    // Wayland often delivers nothing before a present, so report rather than assert.
    println!("window_live: saw events during the probe: {seen_any}");
}
