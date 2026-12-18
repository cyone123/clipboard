# Clip patch for accesskit_windows 0.34.0

This directory is based on the crates.io release of accesskit_windows 0.34.0
(AccessKit revision c88605b96d04431f9c3c792464a0f2f253480e94, MIT option).
The original crate checksum is 106c2b961215864d1c2e703ee63269c25c4e80a577ffb2c1017b9c17dcdf83a1.

UI Automation may query a provider after Clip releases its popup. In util.rs
a failed ClientToScreen now returns UIA_E_ELEMENTNOTAVAILABLE. context.rs,
node.rs and text.rs propagate it to the COM caller. Unwrapping the failure
aborts the process across the COM boundary, including the tray listener.

Remove this patch once the GPUI dependency tree selects a release handling
this race. Run --hotkey-test with the window active and check the foreground
and recreation counts, including with an accessibility client attached.
