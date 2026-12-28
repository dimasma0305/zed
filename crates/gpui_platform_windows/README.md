# GPUI Windows backend

This crate comes from [zed-industries/gpui at ae352876](https://github.com/zed-industries/gpui/tree/ae352876787d0f3ec39592b7ba8fc6186eb4700e/crates/gpui_platform_windows) under the Apache 2.0 license. The workspace patches the Windows backend so cursor queries can fall back to the last mouse event when Windows locks or disconnects the input desktop.

When updating GPUI, refresh this crate and its test fonts from the same revision. Keep the workspace dependency declarations, local test font paths, and cursor changes in `src/window.rs`, `src/window/events.rs` and `src/window/direct_manipulation.rs`. Run `cargo test -p gpui_platform_windows cursor_position_tests` on Windows.
