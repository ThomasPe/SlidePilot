# DiaScan

Modern 64-bit Windows scanner driver, CLI tool, and **WinUI 3** desktop app for **Reflecta DigitDia 6000** (and compatible Pacific Image Electronics / Reflecta USB slide & film scanners), communicating directly with Windows' inbox `usbscan.sys` driver—no CyberView X, TWAIN, WIA, or Zadig driver swap required.

## Highlights

* **Native Windows `usbscan.sys` Transport (`DiaScan.Core`)**: Direct `CreateFileW(\\.\UsbscanN)` + `DeviceIoControl` (`IO_BLOCK`) + `ReadFile`/`WriteFile` with Genesys Logic USB-to-SCSI bridge framing (`Knock(0x30/0x00/0xE0)`, `0x84` phase machine, `0xFFF0` bulk chunking, `BUSY` retries, auto `REQUEST SENSE`).
* **Full-Magazine Batch Scanning (`DiaScan.App`)**: WinUI 3 Fluent app designed around 36/50/100-slide magazines—auto-saves lossless 48-bit RGB (16-bit/ch) + 16-bit Infrared TIFFs directly to disk per slide, with live preview, IR channel toggle, filmstrip history, ETA, and automatic End-of-Magazine detection (`0xDD` LastFrame).
* **Cooperative Calibration Support**: Supports *Firmware Exposure Only*, *Calibrate Once per Magazine* (dark/white reference lines -> cached host-side Q4.12 shading table), and *Calibrate Before Every Slide*.
* **Multi-Model Registry**: Built for DigitDia 6000 (`0x3A`) with profiles for DigitDia 5000 (`0x2F`), DigitDia 7000 (`0x55`), PowerSlide 5000 (`0x3C`), and extensible stubs for RPS 7200 / CS 7200 / MF 5000.
* **Offline DigitDia 6000 Simulator**: Full wire-level mock transport for developing and testing without hardware attached.

## Solution Layout

* `src/DiaScan.Core` — USB transport, Genesys USB-SCSI bridge, PIE SCSI commands, model profiles, CCD line realigner (`RR`/`GG`/`BB`/`II`), Q4.12 shading corrector, and dependency-free 16-bit TIFF writer.
* `src/DiaScan.App` — Unpackaged 64-bit WinUI 3 desktop application.
* `src/DiaScan.Cli` — Command-line hardware probe (`probe`), slide transport (`slide`), single scan (`scan`), and magazine batch (`batch`) tool.
* `tests/DiaScan.Core.Tests` — xUnit test suite.
* `docs/PROTOCOL.md` — Complete reverse-engineered DigitDia 6000 / PIE USB-SCSI protocol specification.

## Build & Test

```powershell
# Run unit tests
dotnet test tests/DiaScan.Core.Tests/DiaScan.Core.Tests.csproj

# Run WinUI 3 app locally (x64)
dotnet run --project src/DiaScan.App/DiaScan.App.csproj -p:Platform=x64

# Run CLI probe (add --mock without hardware)
dotnet run --project src/DiaScan.Cli/DiaScan.Cli.csproj -- probe --mock
```

## Publish Portable Offline Builds (No Internet Required on Scanning PC)

```powershell
# WinUI 3 self-contained folder (copy whole folder to scanning PC, run DiaScan.App.exe)
dotnet publish src/DiaScan.App/DiaScan.App.csproj -c Release -r win-x64 -p:Platform=x64 --self-contained true -o publish/DiaScan-WinUI3-win-x64

# Single-file standalone CLI executable
dotnet publish src/DiaScan.Cli/DiaScan.Cli.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/DiaScan-Cli-win-x64
```
