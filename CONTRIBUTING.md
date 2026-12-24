# Contributing to InstantDesktop

Thanks for helping improve InstantDesktop!

## Design Principles

- **Zero external dependencies:** Code must compile cleanly with Windows' built-in .NET Framework `csc.exe` (C# 5 syntax only—no string interpolation, `out var`, `?.`, `nameof`, tuples, or `using var`).
- **Documented Win32 APIs only:** No DLL injection, memory patching, or undocumented `explorer.exe`/`dwm.exe` hooking.
  The one exception is the order of the desktops, which `DesktopNavigator.cs` reads from Explorer's own registry value. Never write to it, and keep the app working without it.
- **Fast hook callback:** Never perform disk I/O, blocking waits, or `SendInput` inside `WH_KEYBOARD_LL`. Post the work to the input thread's own message loop (`RunPendingShortcut`) or use `AsyncLogger`.
- **One owner:** Only the input thread touches the hook, the hotkeys, and the shortcut state. Other threads call the `Request...` methods.
- **Rules stay testable:** Shortcut decisions belong in `ShortcutLogic.cs`, which must not call Windows. Add a test for every rule you change.
- **Safe failure modes:** Always restore `SPI_SETCLIENTAREAANIMATION = true` and release synthetic modifier keys on pause, lock (`SessionSwitch`), exit, and unhandled exceptions.

## Building & Self-Checking

```powershell
.\build.ps1
.\dist\InstantDesktop.exe --self-check
.\test.ps1
```

`build.ps1` closes a running copy first, because Windows locks a running `.exe`. Start it again afterwards.

## Manual Test Checklist

Before opening a PR, please verify:
1. `Ctrl + Win + Left / Right` switches desktops with animations intact inside Chrome/Firefox/Electron apps.
2. Rapid multi-tap switching (e.g., 3 taps quickly) doesn't get stuck or drop switches.
3. `Win + Tab` holds the native `Alt + Tab` overlay open across repeated `Tab` and `Shift + Tab` taps and commits cleanly on `Win` release (no Start Menu flash).
4. Physical `Alt + Tab` still works identically.
5. With PowerToys Keyboard Manager remapping `Win + C`, pressing `Win + C` and then `Win + .` without releasing `Win` still switches desktops.
6. After several hours idle and after waking from sleep, the first shortcut works.
7. ``Win + Alt + 1`` … `9` jumps to a desktop with windows and to an empty one, and ``Win + Alt + ` `` returns. Releasing the keys opens neither the Start menu nor an app's menu bar.
8. Locking the screen (`Win + L`) or exiting while paused leaves no stuck `Alt`/`Ctrl`/`Win` keys and leaves `ClientAreaAnimation = true`.

## Reporting Bugs

Please include your Windows version/build (`winver`), whether you run PowerToys / AutoHotkey, your `%AppData%\InstantDesktop\config.ini`, and (if reproducible) a snippet from `--debug` (`%LocalAppData%\InstantDesktop\debug.log`).
