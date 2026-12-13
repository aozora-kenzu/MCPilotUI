# Changelog v1.1.2 - 2026-12-13

Fix self-update swap script crash (CRLF/ASCII) and harden Update & Restart.

## Fixed

- **Self-update `.cmd` script crash (exit 255) leaving `.new` unswapped:** `AppUpdateService.ScheduleRestart` previously relied on C# raw string literal line endings (LF when built from LF checkouts) combined with `chcp 65001` and a 3-byte UTF-8 em-dash (`—`) inside a `REM` comment, which caused `cmd.exe` to miscalculate byte offsets and fail before swapping `MCPilotUI.exe.new` or restarting the app. Extracted `AppUpdateService.BuildUpdateSwapScript(...)` to always emit explicit CRLF (`\r\n`) line endings, UTF-8 without BOM, and pure-ASCII script commands/comments.
- **Hardened update swap & special-character path handling:** Added `/NH` to `tasklist`, verified target move completion (`if exist "%TARGET%"`) before attempting to move `.new` into place, switched self-deletion to `(goto) 2>NUL & del /F /Q "%~f0"` for clean exit code 0, and launched `cmd.exe` with `/d /c ""scriptPath""` so install paths with spaces, `&`, parentheses, `%`, or Unicode work reliably.

## Added

- **End-to-end `cmd.exe` self-update regression tests:** Added xUnit tests verifying explicit CRLF/ASCII script formatting and executing the generated `.cmd` swap script via `cmd.exe` against live child process exit across special-character and Unicode paths (52/52 tests).
