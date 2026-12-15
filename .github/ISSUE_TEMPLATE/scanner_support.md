---
name: Scanner Model Support
about: Submit a read-only `slidepilot probe` dump to help add support for a Reflecta / PIE / PowerSlide scanner
title: '[Scanner] Add support for <Model Name>'
labels: 'hardware-support'
---

### Scanner Details
- **Manufacturer & Model:** (e.g., Reflecta DigitDia 5000 / 7000, PowerSlide 5000, Braun Multimag)
- **Firmware Version:** (if known)
- **Windows Version:** (e.g., Windows 11 24H2 x64)
- **Installed Driver:** (e.g., CyberView X `usbscan.sys`)

### `slidepilot probe` Output
Close CyberView X / VueScan / SilverFast and run:
```powershell
dotnet run --project src/SlidePilot.Cli -- probe
```
Paste the complete output below:
```text

```

### Willingness to Test
- [ ] I can test low-DPI (250/500 DPI) scan & slide-transport builds on this scanner.
