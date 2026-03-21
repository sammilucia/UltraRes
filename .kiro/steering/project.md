# UltraRes Project Notes

## What It Is
UltraRes is a Windows system tray app that automatically switches display resolution, refresh rate, HDR state, and Windows color profiles based on which processes (games, apps) are running. It reverts to defaults when those processes close.

## Codebase
There are two versions:
- Root directory: original Go implementation (legacy, still functional)
- `src/`: new C# / Avalonia implementation with Fluent theme

## C# Project (src/)

### Tech Stack
- .NET 8, Avalonia 11.3
- `Avalonia.Themes.Fluent` — Fluent Design theme, auto dark/light mode
- `FluentAvaloniaUI` — additional WinUI3-style controls
- `System.Windows.Forms.NotifyIcon` — native WinForms system tray (with ContextMenuStrip)
- P/Invoke for Win32 display APIs (same as Go version)

### Key Files
- `Program.cs` — entry point, Avalonia AppBuilder setup
- `App.axaml.cs` — app class, theme detection, single instance, tray setup, WinForms message loop
- `Services/NotifyIconManager.cs` — system tray menu (WinForms), display state polling
- `Services/DisplayManager.cs` — resolution, refresh rate, HDR, color profiles via Win32 P/Invoke
- `Services/ProcessWatcher.cs` — exe trigger monitoring
- `Services/ConfigService.cs` — INI config read/write
- `Services/SingleInstanceGuard.cs` — named mutex
- `Views/SettingsWindow.axaml` — settings dialog (Avalonia Fluent)
- `Views/AboutWindow.axaml` — about dialog (Avalonia Fluent)
- `Views/PickerWindow.axaml` — resolution/rate picker dialog
- `Models/AppConfig.cs` — config data model

### Building
Requires .NET 8 SDK.
```
cd src/UltraRes
dotnet restore
dotnet build
```
Release:
```
dotnet publish -c Release -r win-x64 --self-contained false -o publish
```

## Go Project (root, legacy)

### Building
```
go build -ldflags "-H=windowsgui" -o ultrares.exe .
```

## Config Format (config.ini)
INI-style with sections `[Resolutions]`, `[RefreshRates]`, `[HDR]`, `[ColorProfiles]`. Each entry can have `= trigger1.exe,trigger2.exe` or `= default`. The `default` keyword marks the value to revert to when no triggers are running.

Config is stored in `%APPDATA%\UltraRes\config.ini`. On first run, if a `config.ini` exists next to the exe (from older versions), it's automatically migrated to the appdata location.

## Single Instance
Uses a named Windows mutex (`Global\UltraRes_SingleInstance`).

## Version
- Go: `appVersion` const in `main.go`
- C#: `AppVersion` const in `NotifyIconManager.cs` + `Version` in `.csproj`
