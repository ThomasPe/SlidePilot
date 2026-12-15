# Neues DigitDia- / PIE-Modell hinzufügen (Porting Guide)

SlidePilot wurde bislang am echten **Reflecta DigitDia 6000 (FW 1.16, ModelId `0x003A`)** vollständig gemessen und verifiziert.
Die gesamte Reflecta-DigitDia- und Pacific-Image-PowerSlide-Familie teilt sich denselben Genesys-USB-SCSI-Treiber (`usbscan.sys`, siehe [PROTOCOL.md](PROTOCOL.md)).

Dieser Leitfaden beschreibt Schritt für Schritt, wie du Unterstützung für ein weiteres Modell – z. B. **DigitDia 4000, 5000, 7000, 8000** oder **PowerSlide 5000 / X / XE** – testen und per Pull Request oder Issue beisteuern kannst.

---

## Modell-Übersicht (aktueller Stand)

| Modell | USB VID:PID | PIE ModelId (`INQUIRY[0x74..0x75]`) | Max DPI | Profil angelegt? | Live verifiziert? |
| :--- | :--- | :--- | ---: | :---: | :---: |
| **Reflecta DigitDia 6000** | `0x05E3:0x0142` | `0x003A` | 5000 | ja | **ja (FW 1.16)** |
| **Reflecta DigitDia 5000** | `0x05E3:0x0142` | `0x002F` | 3600 | ja | noch offen |
| **Pacific Image PowerSlide 5000** | `0x05E3:0x0142` | `0x003C` | 5000 | ja | noch offen |
| **Reflecta DigitDia 7000** | `0x05E3:0x0142` | `0x0055` | 10000 | ja | noch offen |
| **Reflecta DigitDia 8000 / 4000 / PowerSlide X / XE** | zu prüfen | zu prüfen | zu prüfen | noch offen | noch offen |

Die Modell-Registry liegt in [`src/SlidePilot.Core/Models/ScannerModelProfile.cs`](../src/SlidePilot.Core/Models/ScannerModelProfile.cs).

---

## Schritt 1: Rein lesenden Hardware-Dump erzeugen (`slidepilot probe`)

Schließe deinen Scanner per USB an (Windows-Standardtreiber `usbscan.sys` aus der CyberView-X-Installation, **kein** Zadig/Treibertausch nötig). Die SlidePilot-GUI darf dabei **nicht** laufen (USB-Handle ist exklusiv).

Führe dann aus:

```powershell
dotnet run --project src/SlidePilot.Cli -- probe
```

Der Befehl bewegt **keinen Motor** und liest ausschließlich:
1. USB `VID` / `PID` / `bcdDevice` über `\\.\Usbscan0..15`
2. **`INQUIRY (0x12)`** (164 Bytes) – Vendor, Product, Firmware, `MaxOpticalDpi`, `MaxOpticalScanWidthPx`, `HardwareRevision [0x35]`, `CapabilityFlags [0x64]`, `PieModelId [0x74..0x75]`
3. **`GET_CONTROL_BIT_LIST (0xDD)`** (12 Bytes) – aktuelles Fach, Feeder-Ready-Flags, `LastFrame`-Bit
4. **`READ_CALIBRATION_INFO (0xD7)`** (103 Bytes) – Belichtungszeit (`IT`), `Gain`, `ADC`-Offset, `Light`
5. **`Block95 (0x0A/0x95)`** (128 Bytes) – Shading-Geometrie (`widthPx`, `lineCount`, `bits`)

Du kannst die fertige Markdown-Ausgabe direkt in ein GitHub-Issue kopieren – selbst wenn du keinen Code schreiben willst, hilft uns dieser Dump enorm weiter!

---

## Schritt 2: 7-Punkte-Checkliste am echten Gerät

Wenn du dein Modell selbst im Code verifizieren möchtest, prüfe diese sieben Punkte der Reihe nach (das Protokoll unter `%USERPROFILE%\SlidePilot\protokoll\<Datum>.log` zeichnet dabei jeden einzelnen SCSI-Befehl auf):

### 1. USB-ID & Profil-Zuordnung
- Meldet `slidepilot probe` eine bisher unbekannte `PID` (außerhalb `0x0142..0x014B`) oder `PieModelId`?
- Prüfe `ScannerModelRegistry.IsSupportedUsbId(...)` und `ScannerModelRegistry.Resolve(...)` in [`ScannerModelProfile.cs`](../src/SlidePilot.Core/Models/ScannerModelProfile.cs).
- Prüfe die gültige DPI-Tabelle (`SupportedDpis`): Ein ungültiger DPI-Wert wird vom Scanner bei `MODE SELECT (0x15)` mit `CHECK CONDITION` abgelehnt.

### 2. Magazin-Transportrichtung (`0xD1`)
Teste in der App über die Geräte-Leiste (`Vor ▶`, `◀ Zurück`, `Anfahren`, `Neu laden`):
- Bewegt `0x04` das Magazin vorwärts und `0x05` rückwärts (wie beim DD6000)?
- Bewegt `0xD1 0x80` das Magazin physisch oder setzt es wie beim DD6000 nur den internen Zähler?
- Ist die Fein-Schritt-Richtung invertiert (`InvertStepDirection = true`, bekannt vom DD5000)?
- Meldet `0xDD` nach jedem Schritt das richtige Fach (`CurrentSlideIndex`), oder muss `VerifyPosition` angepasst werden?

### 3. Kalibrierung & `0xD7` / `0xDC` / `Block95` / `0x18`
Starte einen kleinen Testscan bei niedriger Auflösung (z. B. 500 oder 1000 dpi, RGB+IR):
- Passt `CalibrationDescriptor.ParseFromBlock95(...)` (`widthPx`, `nLines`, `bits`) zu deinem Modell?
- Liegen `IT`, `Gain`, `ADC`, `Light` in `0xD7` an denselben Offsets (`+60..102`, siehe [PROTOCOL.md](PROTOCOL.md#0xd7--read_calibration_info-103-bytes-in-live-verified-on-dd6000-fw-116))?
- Akzeptiert der Scanner `skipCalibration` (`MODE SELECT[9] |= 0x08`) beim zweiten Dia, oder meldet `0x1B` Sense `06/82/00` (`MUST_CALIBRATE`)?
- Liefert `0x18` (`READ_CCD_MASK`) eine saubere Aktiv-Pixel-Maske zum Subsampling der Shading-Tabelle?

### 4. Kanal-Ausrichtung (CCD-Versatz) bei mittlerer & hoher Auflösung
Scanne ein kontrastreiches Dia bei **2500 dpi** (und ggf. max. Auflösung) mit RGB+IR:
- Prüfe an hellen Kanten/Reflexen, ob Rot, Grün, Blau und IR exakt übereinander liegen (kein vertikaler Farbsaum).
- **Wichtig:** Der DD6000 meldet in `GET_PARAM[6..7]` zwar `(8, 8)`, liefert die Kanäle aber bereits firmware-ausgerichtet (`filterOffset1 = 0, filterOffset2 = 0`). Falls ein anderes Modell die Kanäle **unausgerichtet** liefert, muss `CcdLineRealigner` statt `(0, 0)` die Werte aus `geom.FilterOffset1` / `geom.FilterOffset2` (modellabhängiges Flag im `ScannerModelProfile`) verwenden.
- Prüfe im Log `maxChannelLead` – dank der unbeschränkten Kanal-Queues in `CcdLineRealigner` kann kein Kanal mehr überlaufen.

### 5. Leeres Fach & Magazinende
- Prüfe an einem leeren Fach `Mean` und `Deviation` (DD6000: `Mean ~0.765–0.792`, `Dev ~0.006–0.036` → `EmptyMinMean = 0.65`, `EmptyMaxDeviation = 0.06`).
- Prüfe über das Magazinende hinaus, ob dein Modell `LastFrame` (`0xDD` Bit `0x20`) setzt oder – wie der DD6000 – nie setzt.

### 6. Stau-Verhalten
- Probiere einen harmlosen, leicht lösbaren Stau aus und notiere den Sense-Code aus dem Protokoll (DD6000: `SenseKey=0x09 ASC=0x30 ASCQ=0x01`).
- Prüfe, ob `Fortsetzen` nach Lösen des Staus ohne Neustart/Power-Cycle weiterläuft.

### 7. Optional: Sensor-Neutralbalance (IT8 / Graukeil)
- Die Standardwerte in `DevelopOptions` (`SensorGain = [0.9558, 1.0, 1.0161]`, `SensorOffset = [-220, 0, -90]`) wurden am DD6000 mit dem IT8.7/1-Target `E140430` gemessen.
- Falls dein Modell eine deutlich andere LED-/CCD-Farbbalance hat, lohnt sich ein 2500-dpi-Rohscan eines Graukeils oder IT8-Targets, um modellspezifische Standardwerte abzuleiten.

---

## Schritt 3: Code-Stellen für einen Pull Request

Für ein neues Modell genügen in der Regel 2–4 kleine Änderungen:

1. **`src/SlidePilot.Core/Models/ScannerModelProfile.cs`**
   - Neues `ScannerModelProfile` anlegen (inkl. `VendorId`, `ProductId`, `PieModelId`, `MaxOpticalDpi`, `SupportedDpis`, Quirks) und in `AllProfiles` sowie `Resolve(...)` eintragen.
2. **`src/SlidePilot.Core/Models/PieScannerDevice.cs`** *(nur falls das Modell abweichende Protokoll-Quirks braucht, z. B. CCD-Offset oder Fokusmotor)*
   - Quirk als boolesches/typisches Feld auf `ScannerModelProfile` modellieren statt mit magischen Modell-IDs zu verzweigen.
3. **`tests/SlidePilot.Tests/CoreProtocolTests.cs`**
   - Unit-Test ergänzen, der `ScannerModelRegistry.Resolve(...)` und eventuelle Modell-Quirks gegen den `MockDigitDiaTransport` absichert.
4. **`docs/ROADMAP.md` & diese Datei**
   - Modell in der Tabelle oben als „Live verifiziert“ eintragen (inkl. getesteter Firmware-Version).

Vor dem PR einmal prüfen:

```powershell
dotnet build SlidePilot.slnx
dotnet test
```
