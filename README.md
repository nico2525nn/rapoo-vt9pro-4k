# Rapoo VT9 Pro 4K

Battery, DPI, polling rate, sensor, button, and profile control for the Rapoo
VT9 Pro 4K on Windows and Linux. One C# (Uno Platform) app; no vendor software.

<img src="docs/images/winui-overview.png" width="560" alt="Overview">

## Download

[Releases](https://github.com/nico2525nn/rapoo-vt9pro-4k/releases) — extract and run `RapooControl(.exe)`.

| Bundle | Requires |
|:--|:--|
| Windows portable | nothing |
| Windows slim | [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0), [Windows App Runtime 2.5.1+](https://aka.ms/windowsappsdk/2.5/2.5.1/windowsappruntimeinstall-x64.exe) |
| Linux portable | X11, OpenGL |
| Linux slim | [.NET 10 Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (set `DOTNET_ROOT` if it is not in `/usr/share/dotnet`) |

## Notes

- The notification area shows the battery percentage (Windows). Close-to-tray,
  start-hidden, and sign-in start are in Settings.
- 0-TX mode sends nothing to the mouse; turn it off to change settings.
- Quit the official Rapoo software first; two programs cannot share the mouse.
- Firmware updates launch the official updater you select; this app never flashes firmware.
- Linux needs access to `/dev/hidraw`:

  ```udev
  SUBSYSTEM=="hidraw", ATTRS{idVendor}=="24ae", MODE="0660", TAG+="uaccess"
  ```

- Language: Settings, or `RAPOO_LANG=ja` on first launch.

## Build

```bash
dotnet test uno/RapooControl.Tests
dotnet build uno/RapooControl/RapooControl.csproj -f net10.0-desktop
./uno/package-linux.sh                                              # Linux bundles
powershell -ExecutionPolicy Bypass -File uno/package-windows.ps1   # Windows bundles (on Windows)
```

[Architecture](docs/ARCHITECTURE.md) · [Protocol](docs/PROTOCOL.md) · MIT
