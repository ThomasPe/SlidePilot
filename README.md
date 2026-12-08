# DiaScan

Windows-App zum magazinweisen Scannen von Dias mit dem **Reflecta DigitDia 6000**, als Ersatz für CyberView X.
Ein Kundenauftrag läuft vom ersten Magazin bis zur Übergabe durch. Bei Stau oder Fehler pausiert die App, statt abzustürzen, und macht am selben Fach weiter.

| Dokument | Inhalt |
| --- | --- |
| [`docs/ROADMAP.md`](docs/ROADMAP.md) | Stand je Feature, geplante Features, offene Entscheidungen |
| [`docs/KONZEPT.md`](docs/KONZEPT.md) | Das Konzept: Arbeitsablauf, Ansichten, Fehlerbehandlung, Kalibrierung, Bildverarbeitung, Kunden-Download, Phasen |
| [`docs/PROTOCOL.md`](docs/PROTOCOL.md) | Protokoll des Scanners |

Der ursprüngliche Machbarkeitsnachweis (Treiber, WinUI-3-App) liegt unverändert unter [`poc/`](poc/).

## Stand

Gebaut und am Simulator geprüft:

- Aufträge und Magazine, Journal `auftrag.json` pro Auftrag, Fortsetzen nach Stopp, Absturz oder Neustart
- Scan-Ablauf mit Pause und Fortsetzen bei Stau, Lesefehler, getrenntem Scanner und vollem Laufwerk
- Dateinummer gleich Fachposition; leere Fächer werden erkannt, ihre Dateien gelöscht, die Nummer bleibt frei
- Kalibrierung einmal pro Magazin, sonst nur aus Anlass (Auflösung geändert, neu verbunden, lange Pause, Knopf)
- Fertig-Uhrzeit aus gemessenen Zeiten pro Einstellung
- Bildkette: Staubkorrektur über Infrarot, Auto Exposure, Auto Contrast, Auto Balance, Zuschnitt, Drehung, JPEG, Vorschaubilder
- Rohdaten als 16-Bit-TIFF plus Infrarot-TIFF; Dias lassen sich daraus neu entwickeln
- Oberfläche (Blazor): Aufträge, Auftrag, Scan, Kontrolle, Lieferung (nur Übersicht), Gerät, Einstellungen
- Statusboard fürs lokale Netz unter `/status`, Status als JSON unter `/api/status`
- Webhook bei „Magazin fertig“ und bei jeder Fehler-Pause
- Kommandozeile `diascan`
- Simulator mit auslösbaren Fehlern (Stau, Lesefehler, leeres Fach, dunkles Dia)

Noch nicht gebaut: Azure-Upload und Download-Seite, MCP-Server, Auto Color, Digital Noise Reduction, Mehrfachbelichtung, Export auf Datenträger. Die vollständige Liste mit Status steht in der [Roadmap](docs/ROADMAP.md).

### Was noch nicht geprüft ist

- **Nichts davon lief bisher am echten Scanner.** Der Scan-Ablauf nutzt den Treiber aus dem Machbarkeitsnachweis unverändert.
- **Klicks in der Oberfläche sind ungetestet.** Die Entwicklungsumgebung hatte keinen NuGet-Zugang, deshalb fehlte dort das Blazor-Skript. Geprüft sind der Build, das Aussehen aller Ansichten und alle Abläufe über die HTTP-Schnittstelle und die Kommandozeile, nicht die Knöpfe selbst.
- **Die Tests liefen nur über den eingebauten Ersatz-Runner**, nicht über `dotnet test` mit xunit.
- Schwellwerte für „leeres Fach“, „sehr dunkel“, Staubkorrektur, Zuschnitt und der Gamma-Wert sind Startwerte ohne echte Scans.

## Starten

Voraussetzung: .NET 10 SDK.

```powershell
dotnet run --project src/DiaScan.App                 # mit Scanner
dotnet run --project src/DiaScan.App -- --simulator   # ohne Scanner
dotnet test                                           # Tests (xunit über NuGet)
```

Die App öffnet ein Edge-Fenster auf `http://localhost:8080`. Beim ersten Start fragt die Windows-Firewall, weil das Statusboard im lokalen Netz erreichbar ist (abschaltbar in den Einstellungen).

Eigenständiger Build für den Scan-PC:

```powershell
dotnet publish src/DiaScan.App -c Release -r win-x64 --self-contained -o publish/DiaScan
dotnet publish src/DiaScan.Cli -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish/DiaScan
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

## Kommandozeile

Die Kommandozeile spricht mit der laufenden App, alle Befehle gehen durch dieselbe Scan-Steuerung wie die Oberfläche.

```text
diascan status
diascan order new "Müller" --dpi 2500
diascan magazine add Müller "Italien 1978" 50
diascan start Müller 1
diascan watch                 # endet mit Exit-Code 2, wenn pausiert
diascan resume [--skip]
diascan sim stau 7            # nur Simulator
diascan help
```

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
| `src/DiaScan.Core` | Gerätetreiber aus dem Machbarkeitsnachweis: USB-Transport, Protokoll, Zeilen-Zusammenbau, TIFF |
| `src/DiaScan.Engine` | Scan-Steuerung, Aufträge und Journal, Bildkette, Simulator. Keine Abhängigkeit von der Oberfläche |
| `src/DiaScan.App` | ASP.NET Core: Blazor-Oberfläche, Statusboard, lokale HTTP-Schnittstelle |
| `src/DiaScan.Cli` | Kommandozeile gegen die HTTP-Schnittstelle |
| `tests/DiaScan.Tests` | Tests für Ablauf, Speicherung, Bildkette und Protokoll |

Grundsätze:

- Nur `ScanEngine` spricht mit dem Scanner. Oberfläche, Kommandozeile und Statusboard sind Zugänge dazu.
- Nach jedem Dia wird das Journal geschrieben. Jeder Abbruch lässt sich am ersten offenen Fach fortsetzen.
- Die Oberfläche und die Befehle der Schnittstelle sind nur am Scan-PC erreichbar. Aus dem Netz sind nur `/status`, `/api/status` und das letzte Bild lesbar.
- Befehle an die Schnittstelle brauchen die Kopfzeile `X-DiaScan`, damit keine fremde Webseite im Browser den Scanner steuern kann.
- Der Code hat keine NuGet-Abhängigkeiten außer xunit für die Tests und dem Blazor-Skript des SDK. JPEG-Ausgabe und TIFF-Leser sind selbst geschrieben.
