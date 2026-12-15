<p align="center">
  <img src="assets/slidepilot-logo.png" alt="SlidePilot Logo" width="128" height="128" />
</p>

<h1 align="center">SlidePilot</h1>

<p align="center">
  <a href="https://github.com/ThomasPe/SlidePilot/releases/latest"><img src="https://img.shields.io/github/v/release/ThomasPe/SlidePilot?label=Download" alt="Latest Release" /></a>
  <a href="https://github.com/ThomasPe/SlidePilot/actions/workflows/ci.yml"><img src="https://github.com/ThomasPe/SlidePilot/actions/workflows/ci.yml/badge.svg" alt="CI" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-blue.svg" alt="License: MIT" /></a>
  <a href="https://dotnet.microsoft.com/"><img src="https://img.shields.io/badge/.NET-10.0%20LTS-purple.svg" alt=".NET 10 LTS" /></a>
</p>

**SlidePilot** is a fast, lightweight, open-source Windows desktop app, CLI, and MCP server for unattended batch scanning of 35mm slide magazines on **Reflecta DigitDia** and **Pacific Image Electronics (PIE)** USB scanners — built as a modern, native 64-bit replacement for CyberView X.

It talks directly to Windows' built-in `usbscan.sys` driver (no TWAIN, no WIA, no Zadig, no unsigned drivers) and is engineered for low RAM (~115 MB idle on an 8 GB scan PC), crash-proof magazine resuming, and minimal downtime.

<p align="center">
  <img src="assets/screenshot-live.png" alt="SlidePilot Live-Scan Interface" width="900" />
</p>

---

## Highlights

- **Native 64-bit USB/SCSI Driver (`usbscan.sys`)** — Full 16-bit RGB + Infrared (IR) scanning up to 5000 DPI, firmware shading calibration, and `InsertState` speed pacing (no stepper backtracking; ~3.4 min/slide at 5000 DPI RGB+IR on DigitDia 6000).
- **Batch-First WPF Fluent UI** — Room-readable live progress & ETA, magazine queue, review grid (rotate, rescan, mark empty), live hardware slide position (`0xDD`), single-slide in-place scanning, physical **SCAN** button support, system tray, and sleep prevention (`SleepGuard`).
- **Crash-Safe & Jam-Resilient** — Writes a persistent journal after every slide. On transport jam, read error, full disk, or restart, SlidePilot pauses cleanly, keeps your place, and resumes at the exact slot.
- **Instant Downtime Alerts** — Windows tray notifications + alarm sound, zero-account phone push via **[ntfy.sh](https://ntfy.sh)**, generic JSON webhooks (e.g., Home Assistant), and a mobile-friendly LAN status board at `/status`.
- **IT8-Calibrated 16-bit Imaging Pipeline** — Infrared dust & scratch removal (*Magic Touch* equivalent with Kodachrome fallback), IT8.7/1 sensor neutral calibration, IEC sRGB transfer curve, IR-based auto-crop, upright 270° streaming rotation (zero extra RAM), configurable JPEG quality (1–100) and chroma subsampling (`4:4:4` vs. `4:2:0`), plus optional 16-bit RGB + IR TIFF archives.
- **Automation & AI Ready** — Full local HTTP API, `slidepilot-cli`, and a zero-dependency stdio **MCP server (`slidepilot-mcp`)** so AI assistants can monitor batches, inspect slide previews, and assist with post-processing.
- **Built-in Hardware Simulator** — Test every workflow and fault path (jams, read errors, empty slots, dark slides) without physical hardware.

---

## Supported Scanners

| Model | USB VID:PID | Model ID | Status |
| :--- | :---: | :---: | :--- |
| **Reflecta DigitDia 6000** (FW 1.16) | `0x05E3:0x0142` | `0x003A` | **Verified on real hardware** (250–5000 DPI, RGB+IR, batch & single-slide) |
| Reflecta DigitDia 5000 | `0x05E3:0x0142` | `0x002F` | Profile implemented — testers welcome! |
| Pacific Image PowerSlide 5000 | `0x05E3:0x0142` | `0x003C` | Profile implemented — testers welcome! |
| Reflecta DigitDia 7000 | `0x05E3:0x0142` | `0x0055` | Profile implemented — testers welcome! |
| RPS 7200 / CrystalScan / MF 5000 | `0x05E3:0x0144..0x0146` | — | Profiles prepared — see [`docs/ADDING_A_SCANNER.md`](docs/ADDING_A_SCANNER.md) |

Own another DigitDia, PowerSlide, Braun Multimag, or PrimeFilm scanner? Run `slidepilot-cli probe` (read-only, no motor movement) and open a [Scanner Support issue](https://github.com/ThomasPe/SlidePilot/issues/new?template=scanner_support.md)!

---

## Quick Start

### Option 1: Download Prebuilt Binary (No .NET SDK Required)
1. Download **`SlidePilot-v1.0.0-win-x64.zip`** from the [Releases page](https://github.com/ThomasPe/SlidePilot/releases/latest).
2. Extract and run **`SlidePilot.exe`** (ensure the standard Windows `usbscan.sys` scanner driver is installed, e.g. from CyberView X).

### Option 2: Build from Source

**Requirements:** Windows 10/11 (x64) and [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
# Run with real USB scanner
dotnet run --project src/SlidePilot.App -c Release

# Run without hardware (built-in simulator)
dotnet run --project src/SlidePilot.App -- --simulator

# Run all unit tests
dotnet test SlidePilot.slnx
```

### Build Standalone Release Binaries

```powershell
dotnet publish src/SlidePilot.Cli -c Release -r win-x64 --self-contained -o publish/SlidePilot
dotnet publish src/SlidePilot.Mcp -c Release -r win-x64 --self-contained -o publish/SlidePilot
dotnet publish src/SlidePilot.App -c Release -r win-x64 --self-contained -o publish/SlidePilot
```

> **Note:** Close CyberView X before running SlidePilot — Windows grants exclusive access to `\\.\Usbscan0` to one process at a time.

---

## CLI & MCP Server

SlidePilot embeds a lightweight local HTTP API on `http://localhost:8080` (with a read-only mobile status page at `/status` in your LAN).

```powershell
slidepilot-cli probe                                         # Read-only USB hardware dump for porting new models
slidepilot-cli status                                        # Live scanner & magazine status
slidepilot-cli batch "Vacation 1989" 100 --dpi 5000 --quality 99 --subsampling 420
slidepilot-cli magazines                                     # List all scanned magazines & output folders
slidepilot-cli watch                                         # Stream progress (exit code 2 on pause/jam)
slidepilot-cli pause | resume [--skip] | stop
slidepilot-cli device connect|next|prev|reload|calibrate
slidepilot-cli device goto 12
```

### MCP Server (`slidepilot-mcp`)

Add `slidepilot-mcp` as a stdio MCP server in your AI client (e.g., Claude Desktop, Cursor, Antigravity):

```powershell
dotnet run --project src/SlidePilot.Mcp -c Release
```

Exposed tools: `slidepilot_status`, `slidepilot_list_magazines`, `slidepilot_list_slides`, `slidepilot_start_batch`, `slidepilot_pause`, `slidepilot_resume`, `slidepilot_stop`, `slidepilot_device`, `slidepilot_slide_action`, `slidepilot_get_slide_preview` (returns JPEG image directly), and `slidepilot_log`.

---

## Architecture

```text
src/
  SlidePilot.Core     USB usbscan.sys transport, Genesys bridge, PIE SCSI protocol,
                      pooled CCD realigner, Q4.12 shading, streaming rotation, 16-bit TIFF
  SlidePilot.Engine   Batch scan engine, crash-safe journal, IT8 imaging pipeline,
                      zero-dependency JPEG encoder (4:4:4 & 4:2:0), ntfy/webhook alerts, simulator
  SlidePilot.App      Native .NET 10 WPF Fluent desktop app, tray, SleepGuard, local HTTP API & /status
  SlidePilot.Cli      Command-line client + read-only `probe` hardware diagnostics
  SlidePilot.Mcp      Zero-dependency stdio MCP server for AI workflows
tests/
  SlidePilot.Tests    xUnit test suite (protocol, CCD realignment, imaging, JPEG, engine fault recovery)
```

### Documentation

| Document | Description |
| :--- | :--- |
| [`docs/PROTOCOL.md`](docs/PROTOCOL.md) | Live-verified USB/SCSI protocol specification for DigitDia 6000 & PIE scanners |
| [`docs/ADDING_A_SCANNER.md`](docs/ADDING_A_SCANNER.md) | Step-by-step guide to adding support for other DigitDia / PowerSlide / PIE models |
| [`docs/ROADMAP.md`](docs/ROADMAP.md) | Hardware verification benchmarks and feature status |
| [`CONTRIBUTING.md`](CONTRIBUTING.md) | How to contribute code, scanner profiles, and bug reports |

---

## Contributing

Contributions are very welcome — especially hardware probe dumps and testing on DigitDia 4000/5000/7000/8000, PowerSlide, and PrimeFilm scanners! See [`CONTRIBUTING.md`](CONTRIBUTING.md) and our [open issues](https://github.com/ThomasPe/SlidePilot/issues).

## License

Licensed under the [MIT License](LICENSE).
