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
- **macOS-style `Win + Tab` → `Alt + Tab` switcher** that properly holds `Alt` open across repeated `Tab` / `Shift + Tab` / arrow taps and commits on `Win` release—while leaving physical `Alt + Tab` completely intact.
- **Fast & lightweight**: dedicated `AboveNormal` worker thread (0% CPU when idle, zero disk I/O by default, single ~18 KB executable compiled with built-in Windows `csc.exe`).
- **Safe by default**: restores `ClientAreaAnimation = true` and releases any synthetic `Alt` key on exit, pause, crash, sign-out, or screen lock (`SessionSwitch`).
- **Configurable**: edit `%AppData%\InstantDesktop\config.ini` or toggle options right from the system tray icon.

## How It Works

1. Installs a low-level keyboard hook (`SetWindowsHookEx` / `WH_KEYBOARD_LL`) that ignores synthetic inputs (`LLKHF_INJECTED`).
2. When you trigger a desktop switch, a dedicated worker thread silently flips `SPI_SETCLIENTAREAANIMATION` to `false` with `fWinIni = 0` (no `WM_SETTINGCHANGE` broadcast to apps, no registry writes), sends the desktop switch via `SendInput` with hardware scan codes (`MapVirtualKey`), and restores `true` `280 ms` after your last switch.
3. For builds where `explorer.exe` caches `ClientAreaAnimation`, you can enable **Explorer-only notify fallback** in the tray menu—this sends `WM_SETTINGCHANGE` *solely* to `Shell_TrayWnd`, never `HWND_BROADCAST`.
4. For `Win + Tab`, it tracks physical `Win` state independently of synthetic releases, presses `Alt` before releasing `Win` (suppressing the Start Menu flash), swallows `Win` key-repeat while the switcher is open, and releases `Alt` when you release `Win`.

## Quick Start (Build From Source)

No Visual Studio or .NET SDK needed—uses the `csc.exe` compiler built into Windows:

```powershell
git clone https://github.com/Rhnm/InstantDesktop.git
cd InstantDesktop
.\build.ps1
.\dist\InstantDesktop.exe
```

Optional CLI flags:
- `--debug`: enable async logging to `%LocalAppData%\InstantDesktop\debug.log` (auto-rotates at 1 MB).
- `--self-check`: verify platform architecture and `SendInput` `INPUT` struct layout (`40` bytes on x64, `28` bytes on x86).

## Tray Menu & Configuration

Right-click the blue tray icon to toggle:
- **Enabled** *(also double-click the tray icon)*
- **Win+Tab as Alt+Tab (hold & cycle)**
- **Win+</> cycles desktops**
- **Also allow unshifted Win+, / Win+.** *(turn off to keep `Win + .` for the Emoji Picker)*
- **Explorer-only notify fallback**
- **Start with Windows** *(writes a per-user `HKCU\...\Run` entry)*
- **Debug logging (async)** / **Open config.ini** / **Open debug log folder**

Settings are saved to `%AppData%\InstantDesktop\config.ini`:

```ini
Enabled=true
EnableCtrlWinArrows=true
EnableWinCommaPeriod=true
AllowUnshiftedCommaPeriod=true
EnableWinTabAsAltTab=true
ExplorerOnlyNotify=false
RestoreDelayMs=280
DebugLogging=false
```

## Code Map (Beginner Reading Order)

The entire app is 6 small C# files under `src/` (no external libraries). Read them in this order to understand how everything works:

1. [`src/Program.cs`](src/Program.cs) — Entry point: parses `--debug` / `--self-check`, prevents duplicate instances, and sets up crash-safe animation recovery.
2. [`src/NativeMethods.cs`](src/NativeMethods.cs) — `AppInfo` constants (`Name`, `Version`) plus all documented Win32 API imports, key codes, and small helpers (`IsKeyDown`, `CreateKeyInput`, `SendKeys`).
3. [`src/Config.cs`](src/Config.cs) — Reads/writes plain-text `%AppData%\InstantDesktop\config.ini` settings with safe defaults.
4. [`src/AsyncLogger.cs`](src/AsyncLogger.cs) — Optional background queue logger so debug logging never blocks keystrokes.
5. [`src/KeyboardHookEngine.cs`](src/KeyboardHookEngine.cs) — The core engine: `HookCallback` routes keys into small, readable handlers for `Win + Tab` → `Alt + Tab` and instant desktop switching (`Ctrl + Win + Left/Right`, `Win + < / >`).
6. [`src/TrayAppContext.cs`](src/TrayAppContext.cs) — Draws the tray icon, wires up the menu toggles, manages `Start with Windows`, and resets/re-hooks on lock screen or wake from sleep.

## Compatibility Notes

- **Works with PowerToys Keyboard Manager:** If you remap `Win = Cmd` in PowerToys, **InstantDesktop** handles `Win + Tab` and `Win + < / >` directly so you keep smooth hold-and-cycle switching without PowerToys' one-shot remap limitations.
- **Elevated (Administrator) windows:** Windows UIPI blocks non-elevated `WH_KEYBOARD_LL` hooks when an elevated window has focus.
- **Touchpad swipes & Task View clicks:** 4-finger touchpad swipes and clicking desktops inside Task View are handled directly inside `explorer.exe`, so they still use Windows' built-in transition animation.
- **Task View access:** With `Win + Tab` acting as `Alt + Tab`, open Task View using a 3-finger swipe up on your touchpad or the Task View button on the taskbar.

## Contributing

Contributions are welcome! See [CONTRIBUTING.md](CONTRIBUTING.md) for build and PR guidelines.

## License

[MIT](LICENSE)
