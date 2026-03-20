# UltraRes Project Notes

## What It Is
UltraRes is a Windows system tray app written in Go that automatically switches display resolution, refresh rate, and HDR state based on which processes (games, apps) are running. It reverts to defaults when those processes close.

## Tech Stack
- Go (1.21+)
- `github.com/getlantern/systray` — system tray menu
- `github.com/lxn/walk` — native Windows GUI dialogs (settings, about)
- Windows APIs: `user32.dll` (EnumDisplaySettings, ChangeDisplaySettings, CCD/DisplayConfig for HDR)
- `kernel32.dll` — process enumeration (CreateToolhelp32Snapshot), single-instance mutex

## Key Files
- `main.go` — entry point, tray menu, process watcher, display state poller
- `settings.go` — settings dialog (walk), about dialog, config save logic
- `config.go` — INI config parsing (Resolutions, RefreshRates, HDR sections)
- `config.ini` — user config file
- `displayManager/DisplayManager.go` — Windows display API wrappers (resolution, refresh rate, HDR)
- `procwatch.go` — process enumeration via Windows API

## Building
Always build with the windowsgui linker flag to suppress the console window:
```
go build -ldflags "-H=windowsgui" -o ultrares.exe .
```
Never use a plain `go build` — it will show a terminal window at runtime.

## Config Format (config.ini)
INI-style with sections `[Resolutions]`, `[RefreshRates]`, `[HDR]`. Each entry can have `= trigger1.exe,trigger2.exe` or `= default`. The `default` keyword marks the value to revert to when no triggers are running.

Config is stored in `%APPDATA%\UltraRes\config.ini`. On first run, if a `config.ini` exists next to the exe (from older versions), it's automatically migrated to the appdata location. The `configPath()` function in `config.go` handles resolution and migration.

## Single Instance
The app uses a named Windows mutex (`Global\UltraRes_SingleInstance`) to prevent multiple instances. On restart (after settings save), it releases the mutex before launching a new process.

## Version
Current version is defined as `appVersion` const in `main.go`.
