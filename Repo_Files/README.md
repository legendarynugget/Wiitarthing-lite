# WiitarLite

Lightweight Windows bridge that pairs a Nintendo Wii Guitar (`RVL-CNT-01`) over Bluetooth and emulates an Xbox 360 Guitar (`VID 0x1430` / `PID 0x4734`) via ViGEmBus for Clone Hero.

## Features
- **One-Click Bluetooth Sync**: Built-in **Sync New Guitar** (supports Red Sync button or `1+2`) and **Unpair All**
- **Auto-Connect**: Automatically reconnects when your paired guitar wakes up
- **Full Guitar Support**: 5 frets, strum up/down, whammy bar (auto-calibrated), analog stick, Start/Back/Home
- **Star Power Tilt**: Adjustable tilt threshold slider and **Zero Rest** calibration
- **Live Diagnostics**: Input visualizer, polling rate (`Hz`), Bluetooth gap/spike telemetry, and collapsible debug log
- **System Tray**: Optional minimize-to-tray support

## Requirements
- Windows 10 / 11
- .NET Framework 4.8
- [ViGEmBus Driver](https://github.com/nefarius/ViGEmBus/releases)

## Usage
1. Install **ViGEmBus** if you haven't already.
2. Download the latest `WiitarLite-Release.zip` from the **Releases** tab and extract it.
3. Run `WiitarLite.exe`.
4. Click **Sync New Guitar** and press the red Sync button inside the Wiimote battery cover (or hold `1+2`).

## Building from Source
- Open `WiitarLite.csproj` in Visual Studio (or run `dotnet build -c Release`) targeting `.NET Framework 4.8`.
- Requires the `Nefarius.ViGEm.Client` NuGet package.
