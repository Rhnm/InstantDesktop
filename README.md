# InstantDesktop

[![Build](https://github.com/Rhnm/InstantDesktop/actions/workflows/build.yml/badge.svg)](https://github.com/Rhnm/InstantDesktop/actions/workflows/build.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

A tiny, zero-dependency Windows 10/11 tray utility that makes **Virtual Desktop switching instant** *without* killing animations inside your apps—plus optional macOS-style **`Win + Tab` → `Alt + Tab`** and **`Win + < / >`** desktop switching.

## Why This Exists

Windows 11 couples the Virtual Desktop sliding animation to **"Animate controls and elements inside Windows"** (`SPI_SETCLIENTAREAANIMATION`), which is the same OS flag that drives **`prefers-reduced-motion: reduce`** in browsers (Chrome, Firefox, Edge), Electron apps (VS Code, Claude, ChatGPT, Slack), and WebView2 apps (New Outlook).

If you turn that setting off to remove the sluggish desktop slide delay, animations break inside all of your apps.

**InstantDesktop** solves this using only documented Win32 APIs—no DLL injection, no patching `explorer.exe` or `dwm.exe`, and zero external dependencies.

## Features

- **Instant Virtual Desktop switching** on `Ctrl + Win + Left / Right` while keeping `prefers-reduced-motion` untouched inside apps.
- **`Win + <` / `Win + >` desktop cycling** (`Win + Shift + , / .` and optionally unshifted `Win + , / .`).
- **Jump straight to a desktop**: `Win + Alt + 1` … `9` goes to that desktop in one hop, and ``Win + Alt + ` `` goes back to the one you used last. The window you last used there gets the keyboard focus.
- **macOS-style `Win + Tab` → `Alt + Tab` switcher** that properly holds `Alt` open across repeated `Tab` / `Shift + Tab` / arrow taps and commits on `Win` release—while leaving physical `Alt + Tab` completely intact.
- **Keeps working**: if Windows ever drops the keyboard hook, the app notices on the next keystroke and re-installs it (see [Reliability](#reliability)).
- **Fast & lightweight**: one dedicated input thread (0% CPU when idle, zero disk I/O by default, single ~47 KB executable compiled with built-in Windows `csc.exe`, about 33 MB of RAM).
- **Safe by default**: restores `ClientAreaAnimation = true` and releases any synthetic `Alt` key on exit, pause, crash, sign-out, or screen lock (`SessionSwitch`).
- **Configurable**: edit `%AppData%\InstantDesktop\config.ini` or toggle options right from the system tray icon.

## How It Works

1. A low-level keyboard hook (`SetWindowsHookEx` / `WH_KEYBOARD_LL`) runs on its own high-priority thread. It only decides what a key means and returns at once. Keys the app sent itself are recognised by a private label and skipped.
2. For a desktop switch, the app silently flips `SPI_SETCLIENTAREAANIMATION` to `false` with `fWinIni = 0` (no `WM_SETTINGCHANGE` broadcast to apps, no registry writes), sends `Ctrl + Win + Arrow` via `SendInput` with hardware scan codes, and restores `true` `280 ms` after your last switch.
3. Keys you press while those keys are being sent are held back for a moment and replayed in order, so fast typing cannot break a switch or leave `Shift` stuck.
4. For `Win + Tab`, it presses `Alt` before releasing `Win` (suppressing the Start Menu flash), hides `Win` key-repeat while the switcher is open, and releases `Alt` when you release `Win`.
5. For a jump, it activates the window you last used on the target desktop, and Windows moves you there by itself. If that desktop has no open window, it presses `Ctrl + Win + Arrow` as many times as needed. This runs on its own thread, so a busy Explorer cannot slow down your typing.
6. For builds where `explorer.exe` caches `ClientAreaAnimation`, you can enable **Explorer-only notify fallback** in the tray menu. This sends `WM_SETTINGCHANGE` *solely* to `Shell_TrayWnd`, never `HWND_BROADCAST`. Leave it off unless you still see the slide animation.

## Reliability

Windows gives a keyboard hook about 300 ms to answer each key. On Windows 11 build 26300 we measured that after 11 slow answers it **removes the hook without telling the app**. An idle app that was moved out of memory can easily be that slow, so the shortcuts used to die while the tray icon still said "Active". Four things now prevent that:

| Layer | What it does |
|---|---|
| **Stay in memory** | Reserves 32 MB with `SetProcessWorkingSetSizeEx`, runs at High priority, opts out of Efficiency mode, and compiles its code at start-up. |
| **Answer immediately** | The hook never waits for the tray menu, the disk, or `SendInput`. |
| **Watchdog** | Raw Input reports that a key event happened even when the hook is gone. If the hook did not see that event, it is re-installed on the spot, usually on the `Win` press itself, before the rest of the shortcut is typed. Normally only timestamps are compared. If they do not match, it checks whether the event was a real key, because some keyboards also send phantom codes. It never stores or logs keys. |
| **Fallback hotkeys** | `Win + Shift + ,` and `Win + Shift + .` are also registered with `RegisterHotKey`, which has no time limit. `Win + ,` and `Win + .` without Shift cannot be, because Windows reserves them for Desktop Peek and the Emoji Picker. |

The hook is also refreshed after waking from sleep and after unlocking the PC. InstantDesktop never changes the `LowLevelHooksTimeout` registry value; it only reads it.

## Quick Start (Build From Source)

No Visual Studio or .NET SDK needed—uses the `csc.exe` compiler built into Windows:

```powershell
git clone https://github.com/Rhnm/InstantDesktop.git
cd InstantDesktop
.\build.ps1
.\dist\InstantDesktop.exe
```

Optional CLI flags:
- `--quit`: close the running copy cleanly and wait until it has gone (`build.ps1` uses this before replacing the `.exe`).
- `--debug`: enable async logging to `%LocalAppData%\InstantDesktop\debug.log` (auto-rotates at 1 MB).
- `--self-check`: verify platform architecture and `SendInput` `INPUT` struct layout (`40` bytes on x64, `28` bytes on x86).

## Tray Menu & Configuration

Right-click the blue tray icon. The top of the menu shows how many switches were made, whether the shortcuts are working, and how often the hook had to be refreshed. Below that you can toggle:
- **Enabled** *(also double-click the tray icon)*
- **Win+Tab as Alt+Tab (hold & cycle)**
- **Win+</> cycles desktops**
- **Also allow unshifted Win+, / Win+.** *(turn off to keep `Win + .` for the Emoji Picker)*
- **Win+Alt+1..9 jumps to a desktop** *(turn off to give these keys back to Windows)*
- **Explorer-only notify fallback**
- **Repair hook now** *(re-installs the keyboard hook by hand; normally never needed)*
- **Start with Windows** *(writes a per-user `HKCU\...\Run` entry)*
- **Debug logging (async)** / **Open config.ini** / **Open debug log folder**

Settings are saved to `%AppData%\InstantDesktop\config.ini`:

```ini
Enabled=true
EnableCtrlWinArrows=true
EnableWinCommaPeriod=true
AllowUnshiftedCommaPeriod=true
EnableWinTabAsAltTab=true
EnableDesktopJump=true
ExplorerOnlyNotify=false
RestoreDelayMs=280
DebugLogging=false
```

## Code Map (Beginner Reading Order)

The entire app is 9 small C# files under `src/` (no external libraries). Read them in this order to understand how everything works:

1. [`src/Program.cs`](src/Program.cs) — Entry point: parses `--debug` / `--self-check`, prevents duplicate instances, and sets up crash-safe animation recovery.
2. [`src/NativeMethods.cs`](src/NativeMethods.cs) — `AppInfo` constants (`Name`, `Version`) plus all documented Win32 API imports, key codes, and small helpers (`IsKeyDown`, `CreateKeyInput`, `SendKeys`).
3. [`src/Config.cs`](src/Config.cs) — Reads/writes plain-text `%AppData%\InstantDesktop\config.ini` settings with safe defaults.
4. [`src/AsyncLogger.cs`](src/AsyncLogger.cs) — Optional background queue logger so debug logging never blocks keystrokes.
5. [`src/ShortcutLogic.cs`](src/ShortcutLogic.cs) — The rules: decides what each key press means and which keys to send. Never calls Windows, so it can be tested automatically.
6. [`src/KeyboardHookEngine.cs`](src/KeyboardHookEngine.cs) — The input thread: feeds real key events into the rules, sends the resulting keys, pauses/restores the animation flag, and runs the watchdog.
7. [`src/DesktopNavigator.cs`](src/DesktopNavigator.cs) — Jumps to a numbered desktop or back to the last one.
8. [`src/ProcessTuning.cs`](src/ProcessTuning.cs) — Keeps the app in memory and responsive while it sits idle.
9. [`src/TrayAppContext.cs`](src/TrayAppContext.cs) — Draws the tray icon, wires up the menu toggles, manages `Start with Windows`, and reacts to locking/unlocking.

The tests are in [`tests/ShortcutLogicTests.cs`](tests/ShortcutLogicTests.cs). Run them with `.\test.ps1`; they use a pretend keyboard, so nothing is typed on your PC.

## Compatibility Notes

- **Works with PowerToys Keyboard Manager:** If you remap `Win = Cmd` in PowerToys, **InstantDesktop** handles `Win + Tab` and `Win + < / >` directly so you keep smooth hold-and-cycle switching without PowerToys' one-shot remap limitations. Shortcuts also work straight after a remapped one, for example `Win + C` (copy) and then `Win + .` without letting go of `Win`.
- **Elevated (Administrator) windows:** While a window running as administrator (for example Task Manager or an admin terminal) is in front, Windows does not let normal apps see or send keys (UIPI). The shortcuts then fall back to their built-in Windows behaviour until you click another window. InstantDesktop never elevates itself to get around this.
- **`Win + Alt + 1` … `9`:** Windows normally uses these to open the Jump List of a taskbar app. Turn the jump off in the tray menu if you prefer that. Use the number row, not the numeric keypad.
- **Desktop order:** No documented call tells an app in which order your desktops are. InstantDesktop reads it (and never writes it) from the registry value Explorer keeps for itself. If a Windows update removes that value, only the jump shortcuts stop working.
- **Touchpad swipes & Task View clicks:** 4-finger touchpad swipes and clicking desktops inside Task View are handled directly inside `explorer.exe`, so they still use Windows' built-in transition animation.
- **Task View access:** With `Win + Tab` acting as `Alt + Tab`, open Task View using a 3-finger swipe up on your touchpad or the Task View button on the taskbar.

## Contributing

Contributions are welcome! See [CONTRIBUTING.md](CONTRIBUTING.md) for build and PR guidelines.

## License

[MIT](LICENSE)
