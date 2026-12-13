# DiaScan

Schlanke Windows-App (.NET 10 WPF mit Windows-11-Fluent-Theme, ~40–60 MB RAM) zum unbeaufsichtigten magazinweisen Batch-Scannen von Dias mit dem **Reflecta DigitDia 6000**, als schneller, absturzsicherer Ersatz für CyberView X.
Bei Stau oder Fehler pausiert die App, alarmiert sofort (Desktop-Ton/Tray, `ntfy.sh`-Handy-Push, Webhook) und macht nach dem Beheben exakt am selben Fach weiter.

| Dokument | Inhalt |
| --- | --- |
| [`docs/ROADMAP.md`](docs/ROADMAP.md) | Stand je Feature, Phase-0-Messwerte, geplante Features |
| [`docs/PROTOCOL.md`](docs/PROTOCOL.md) | Live-verifiziertes USB/SCSI-Protokoll des DigitDia 6000 & der PIE-Familie |
| [`docs/ADDING_A_SCANNER.md`](docs/ADDING_A_SCANNER.md) | Anleitung für Mitwirkende: Unterstützung für DigitDia 4000/5000/7000/8000 & PowerSlide beisteuern |
| [`docs/KONZEPT.md`](docs/KONZEPT.md) | Hintergrundkonzept: Arbeitsablauf, Fehlerbehandlung, Kalibrierung, Bildverarbeitung |
| [`LICENSE`](LICENSE) | MIT-Lizenz |

Der ursprüngliche Machbarkeitsnachweis liegt unverändert unter [`poc/`](poc/).

## Stand

Am echten **Reflecta DigitDia 6000 (FW 1.16)** verifiziert (Phase 0 abgeschlossen) + neue schlanke Batch-Architektur:

- **Native WPF-App (.NET 10 Fluent):** Batch-Quick-Start, quer durch den Raum lesbare Live-Scan-Ansicht, Magazin-Kontrolle (Raster, Drehen, Nachscannen, Leer), Geräte-Leiste, Protokoll, System-Tray und Windows-Ruhezustand-Schutz (`SleepGuard`)
- **Pause & Fortsetzen:** Übersteht Stau (`09/30/01` am echten Gerät verifiziert), Lesefehler, getrennten Scanner, volles Laufwerk und Neustart über `auftrag.json`-Journal
- **Alarme zur Downtime-Minimierung:** Windows-Tray + Alarmton + Taskbar-Blinken, **ntfy.sh-Handy-Push** (ohne Account, mit Priorität `urgent` und Wiederholung), JSON-Webhook sowie leichtes Handy-Statusboard unter `/status`
- **IT8-kalibrierte Bildkette:** IR-Staubkorrektur, IT8-Sensor-Neutralbalance (`E140430`), Schwarzpunkt, IEC-sRGB-Kurve, IR-basierter Auto-Crop für Hoch-/Querformat, 16-Bit-TIFF + IR-Rohdaten
- **KI- & Automations-Zugang:** Kommandozeile `diascan` und eigener **MCP-Server (`diascan-mcp`)** über stdio inkl. Dia-Vorschaubildern
- **Simulator** mit auslösbaren Fehlern (`stau`, `lesefehler`, `leer`, `dunkel`)

## Starten

Voraussetzung: .NET 10 SDK.

```powershell
dotnet run --project src/DiaScan.App                 # mit Scanner
dotnet run --project src/DiaScan.App -- --simulator   # ohne Scanner
dotnet test                                           # Tests (xunit über NuGet)
```

Die App öffnet direkt ihr natives Windows-Fenster (kein Browser/Edge nötig) und startet im Hintergrund die schlanke lokale HTTP-API auf `http://localhost:8080` (Statusboard im LAN unter `/status`, abschaltbar in den Einstellungen). Mit `--no-window` läuft sie auch komplett headless im Tray.

Eigenständiger Build für den Scan-PC:

```powershell
dotnet publish src/DiaScan.App -c Release -r win-x64 --self-contained -o publish/DiaScan
dotnet publish src/DiaScan.Cli -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish/DiaScan
dotnet publish src/DiaScan.Mcp -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish/DiaScan
```

Ohne NuGet-Zugang (wie in der Entwicklungsumgebung dieses Stands):

```bash
dotnet build src/DiaScan.App -p:RequiresAspNetWebAssets=false   # Oberfläche dann ohne Interaktion
dotnet run --project tests/DiaScan.Tests -p:OfflineShim=true    # Tests über den Ersatz-Runner
```

### Wo liegt was

| Was | Ort |
| --- | --- |
| Aufträge | `%USERPROFILE%\DiaScan\Aufträge\<JJJJ-MM Kunde>\` (änderbar in den Einstellungen) |
| JPEGs für den Kunden | `<Auftrag>\<NN Magazinname>\<Magazinname>_<Fach>.jpg` |
| Rohdaten | `<Auftrag>\_roh\<NN Magazinname>\<Fach>.tif` und `<Fach>_ir.tif` |
| Vorschaubilder | `<Auftrag>\_vorschau\` |
| Protokoll mit jedem Scanner-Befehl | `%USERPROFILE%\DiaScan\protokoll\<Datum>.log` |
| Einstellungen | `%LOCALAPPDATA%\DiaScan\einstellungen.json` |

Umgebungsvariablen: `DIASCAN_DATA` (Datenordner), `DIASCAN_SETTINGS` (Einstellungsdatei), `DIASCAN_SIMULATOR=1`, `DIASCAN_URL` (für die Kommandozeile).

## Kommandozeile & MCP-Server (KI-Steuerung)

Sowohl `diascan` (CLI) als auch `diascan-mcp` (MCP-Server über stdio) sprechen mit der lokalen HTTP-Schnittstelle der laufenden App:

```text
diascan probe                 # rein lesender USB-Dump für neue Scanner-Modelle
diascan status
diascan batch "Magazin 01" 50 --dpi 2500
diascan magazines
diascan watch                 # endet mit Exit-Code 2, wenn pausiert
diascan resume [--skip]
diascan sim stau 7            # nur Simulator
diascan help
```

MCP-Server starten (z. B. als stdio-MCP-Eintrag in einem KI-Client):

```powershell
dotnet run --project src/DiaScan.Mcp
```

Werkzeuge: `diascan_status`, `diascan_list_magazines`, `diascan_list_slides`, `diascan_start_batch`, `diascan_pause`, `diascan_resume`, `diascan_stop`, `diascan_device`, `diascan_slide_action`, `diascan_get_slide_preview` (liefert JPEG-Vorschau direkt als Bild) und `diascan_log`.

## Am Scan-PC zuerst prüfen

Diese Punkte entscheiden, ob der Ablauf am echten Gerät stimmt. Das Protokoll (`protokoll\<Datum>.log`) zeichnet dabei jeden Befehl auf.

1. **Verbinden und Position.** Seite „Gerät“: verbinden, ein Dia vor, ein Dia zurück, Fach anfahren. Stimmt das angezeigte Fach mit dem Magazin überein? Bewegt „Anfahren“ das Magazin wirklich, oder setzt es nur den Zähler?
2. **Stau.** Einen Stau provozieren und im Protokoll nachsehen, was der Scanner meldet. Die App pausiert bei jedem fehlgeschlagenen Transportbefehl und bei einer Position, die nicht zur erwarteten passt.
3. **Magazinende.** Ein Magazin mit weniger Dias als erfasst scannen. Wenn der Scanner das Ende falsch meldet: Einstellung „Magazinende vom Scanner übernehmen“ ausschalten.
4. **Leeres Fach.** Ein Fach leer lassen. Wird es als leer erkannt? Sonst den Schwellwert in den Einstellungen anpassen.
5. **Bild.** Ein Dia mit CyberView X und mit DiaScan scannen und vergleichen: Helligkeit (Gamma), Farbe, Staubkorrektur, Schärfe.
6. **Zeiten.** Nach den ersten Magazinen stimmt die Fertig-Uhrzeit von selbst, die Zeiten stehen in `zeiten.json`.

Wenn die Positionsmeldung des Scanners unzuverlässig ist, lässt sich die Prüfung in den Einstellungen abschalten. Die App zählt dann selbst.

## Aufbau

| Projekt | Inhalt |
| --- | --- |
| `src/DiaScan.Core` | Gerätetreiber: USB-Transport (`usbscan.sys`), PIE-SCSI-Protokoll, gepooltes CCD-Demuxing, Q4.12-Shading, TIFF |
| `src/DiaScan.Engine` | Scan-Steuerung, Journal, IT8-Bildkette, ntfy/Webhook-Benachrichtigungen, Simulator. Keine UI-Abhängigkeit |
| `src/DiaScan.App` | Native WPF-App (.NET 10 Fluent), System-Tray, Ruhezustand-Schutz, eingebettete lokale HTTP-API + `/status` |
| `src/DiaScan.Cli` | Kommandozeile gegen die lokale HTTP-Schnittstelle |
| `src/DiaScan.Mcp` | Abhängigkeitsfreier stdio-MCP-Server für KI-Assistenten (inkl. Dia-Vorschaubilder) |
| `tests/DiaScan.Tests` | xunit-Tests für Ablauf, Speicherung, Bildkette und Protokoll |

Grundsätze:

- Nur `ScanEngine` spricht mit dem Scanner. Oberfläche, Kommandozeile und Statusboard sind Zugänge dazu.
- Nach jedem Dia wird das Journal geschrieben. Jeder Abbruch lässt sich am ersten offenen Fach fortsetzen.
- Die Oberfläche und die Befehle der Schnittstelle sind nur am Scan-PC erreichbar. Aus dem Netz sind nur `/status`, `/api/status` und das letzte Bild lesbar.
- Befehle an die Schnittstelle brauchen die Kopfzeile `X-DiaScan`, damit keine fremde Webseite im Browser den Scanner steuern kann.
- Der Code hat keine NuGet-Abhängigkeiten außer xunit für die Tests und dem Blazor-Skript des SDK. JPEG-Ausgabe und TIFF-Leser sind selbst geschrieben.
