# TaskbarMonitor

A lightweight Windows overlay that draws live system metrics **directly on the taskbar**.
Nothing is added to the desktop and no window has to stay in the foreground: the five
readings are sampled once per second and painted inside the taskbar band, leaving the
tray area untouched.

| Metric | Source | Default warning / high |
| --- | --- | --- |
| CPU % | Win32 API | 70 / 90 |
| CPU temperature | LibreHardwareMonitor | 70 / 85 |
| RAM % | Win32 API | 80 / 92 |
| GPU load | LibreHardwareMonitor | 80 / 95 |
| GPU temperature | LibreHardwareMonitor | 75 / 90 |

## Features

- Colour-coded levels (normal / warning / high) with configurable thresholds and colours.
- Per-metric on/off and display order.
- Settings window, tray icon, single-instance guard.
- **Topmost guard**: Explorer raises the taskbar above overlays on every taskbar click, which
  buries the strip behind it. The overlay is restored on the reorder event instead of waiting
  for the next one-second poll.
- Optional start with Windows.

## Requirements

- Windows 10/11, x64.
- .NET 9 SDK to build (`net9.0-windows`, WPF, with Windows Forms for the tray icon).
- Temperature and GPU readings come from LibreHardwareMonitor; some sensors need the app to
  run as administrator.

## Build and run

```
dotnet build -c Release
Run.cmd
```

`Run.cmd` runs `bin\current\TaskbarMonitor.exe` when a build is already there and otherwise
falls back to `dotnet run`. It never rebuilds, so a running instance is not disturbed.
Settings are stored as JSON next to the executable.

## Verification tools

- `tools/ui-smoke.ps1` - bounded UI Automation smoke test. Launches with a scratch settings
  file, checks the overlay sits inside the real taskbar band and clear of the tray, verifies a
  duplicate launch is rejected, then closes only the processes it started.
- `tools/zorder-recovery.ps1` - regression check for the taskbar-click flicker. Reproduces the
  z-order change Explorer makes and asserts the overlay is back on top promptly.

## Layout

| Path | Contents |
| --- | --- |
| `MainWindow.xaml(.cs)` | Overlay window, positioning, drag handling |
| `MonitorService.cs` | Metric sampling (CPU/RAM via Win32, sensors via LibreHardwareMonitor) |
| `Taskbar.cs`, `TaskbarLayout.cs`, `TaskbarSurface.cs` | Taskbar lookup, layout and the topmost guard |
| `Settings.cs`, `SettingsWindow.xaml(.cs)` | Settings model, thresholds, colours and UI |
| `GdiText.cs` | Text rendering into the taskbar surface |
| `SingleInstance.cs`, `AutoStart.cs`, `TrayIcon.cs`, `SystemTheme.cs` | Supporting behaviour |
| `Assets/`, `Themes/` | Icon and menu styles |

## Notes

- UI labels are in Korean.
- No licence file yet - treat this as all rights reserved until one is added.
