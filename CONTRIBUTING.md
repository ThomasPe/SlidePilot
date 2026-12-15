# Contributing to SlidePilot

Thank you for your interest in contributing to **SlidePilot**!

## Ways to Contribute

### 1. Add Support for Another PIE / Reflecta / Pacific Image Scanner
You don't even have to write code to help bring support to DigitDia 4000/5000/7000/8000, PowerSlide, Braun Multimag, or PrimeFilm scanners:
1. Close CyberView X / VueScan / SilverFast.
2. Run the read-only USB probe (no motor movement):
   ```powershell
   dotnet run --project src/SlidePilot.Cli -- probe
   ```
3. Open a [Scanner Support issue](https://github.com/ThomasPe/SlidePilot/issues/new?template=scanner_support.md) and paste the output.
4. For full porting details, see [`docs/ADDING_A_SCANNER.md`](docs/ADDING_A_SCANNER.md) and [`docs/PROTOCOL.md`](docs/PROTOCOL.md).

### 2. Report Bugs or Suggest Features
- Use the [Bug Report](https://github.com/ThomasPe/SlidePilot/issues/new?template=bug_report.md) or [Feature Request](https://github.com/ThomasPe/SlidePilot/issues/new?template=feature_request.md) templates.
- For hardware issues, please attach relevant excerpts from `%USERPROFILE%\SlidePilot\protokoll\<date>.log`.

### 3. Submit Pull Requests
- Keep dependencies minimal (`SlidePilot.Core`, `SlidePilot.Engine`, `SlidePilot.Cli`, and `SlidePilot.Mcp` have zero third-party NuGet dependencies).
- Run the full test suite before opening a PR:
  ```powershell
  dotnet build SlidePilot.slnx -c Release
  dotnet test SlidePilot.slnx -c Release
  ```
- You can test all UI, error-recovery, and API workflows without physical hardware using `--simulator`.

## Legal & Clean-Room Note
Do **not** commit proprietary vendor binaries, `.msi` installers, `.dll` files, or `.ft` LUT files from CyberView X or SilverFast. All code in this repository must be original and MIT-compatible.
