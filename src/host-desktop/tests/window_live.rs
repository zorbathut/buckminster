//! Live windowing smoke test -- needs a real display server, so it is #[ignore]d and never runs in CI or test-all; run manually with `cargo test --test window_live -- --ignored` (cwd src/) on a machine with a display.

#[test]
#[ignore = "needs a display server; run manually"]
fn create_pump_destroy_round_trip() {
    let mut window: u64 = 0;
    let title = "buckminster window_live probe";
    let code = unsafe {
        buckminster::platform::buckminster_window_create(
            title.as_ptr(),
            title.len(),
            320,
            240,
            &mut window,
        )
    };
    assert_eq!(
        code, 0,
        "window create failed (is a display server available?)"
    );
    assert_ne!(window, 0);

    // A few pumps to let the compositor configure the window; poll everything that shows up.
    let mut seen_any = false;
    for _ in 0..20 {
        assert_eq!(buckminster::platform::buckminster_platform_pump(), 0);
        let mut buf = [0u8; 1024];
        let mut written: u32 = 0;
        let mut remaining: u32 = 0;
        let poll = unsafe {
            buckminster::platform::buckminster_platform_events_poll(
                buf.as_mut_ptr(),
                buf.len(),
                &mut written,
                &mut remaining,
            )
        };
        assert_eq!(poll, 0);
        // Walk the record stream: type_id u64 + size u32 header, then the payload, whose first field is the window rid for every windowing/key event today.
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
            buckminster::platform::buckminster_window_set_title(
                window,
                new_title.as_ptr(),
                new_title.len(),
            )
        },
        0
    );

    let mut width: u32 = 0;
    let mut height: u32 = 0;
    assert_eq!(
        unsafe { buckminster::platform::buckminster_window_size(window, &mut width, &mut height) },
        0
    );
    assert!(
        width > 0 && height > 0,
        "window reports a real size ({width}x{height})"
    );

    assert_eq!(buckminster::platform::buckminster_window_destroy(window), 0);
    // Destroy again: stale handle must fail loudly, never alias.
    assert_ne!(buckminster::platform::buckminster_window_destroy(window), 0);

    // The compositor may or may not have delivered events in the window's brief life (Wayland often waits for a present); report rather than assert.
    println!("window_live: saw events during the probe: {seen_any}");
}
