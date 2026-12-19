# Contributing to InstantDesktop

Thanks for helping improve InstantDesktop!

## Design Principles

- **Zero external dependencies:** Code must compile cleanly with Windows' built-in .NET Framework `csc.exe` (C# 5 syntax only—no string interpolation, `out var`, `?.`, `nameof`, tuples, or `using var`).
- **Documented Win32 APIs only:** No DLL injection, memory patching, or undocumented `explorer.exe`/`dwm.exe` hooking.
- **Fast hook callback:** Never perform disk I/O or blocking waits inside `WH_KEYBOARD_LL`. Offload work to the dispatcher thread or `AsyncLogger`.
- **Safe failure modes:** Always restore `SPI_SETCLIENTAREAANIMATION = true` and release synthetic modifier keys on pause, lock (`SessionSwitch`), exit, and unhandled exceptions.

## Building & Self-Checking

```powershell
.\build.ps1
.\dist\InstantDesktop.exe --self-check
```

## Manual Test Checklist

Before opening a PR, please verify:
1. `Ctrl + Win + Left / Right` switches desktops with animations intact inside Chrome/Firefox/Electron apps.
2. Rapid multi-tap switching (e.g., 3 taps quickly) doesn't get stuck or drop switches.
3. `Win + Tab` holds the native `Alt + Tab` overlay open across repeated `Tab` and `Shift + Tab` taps and commits cleanly on `Win` release (no Start Menu flash).
4. Physical `Alt + Tab` still works identically.
5. Locking the screen (`Win + L`) or exiting while paused leaves no stuck `Alt`/`Ctrl`/`Win` keys and leaves `ClientAreaAnimation = true`.

## Reporting Bugs

Please include your Windows version/build (`winver`), whether you run PowerToys / AutoHotkey, your `%AppData%\InstantDesktop\config.ini`, and (if reproducible) a snippet from `--debug` (`%LocalAppData%\InstantDesktop\debug.log`).
