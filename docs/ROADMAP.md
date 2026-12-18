# SlidePilot – Roadmap und Stand

Stand: 8. Dezember 2026, Branch `feature/slidepilot-app`. Das Konzept dahinter steht in [KONZEPT.md](KONZEPT.md).

Diese Datei ist die Quelle für „was ist fertig, was fehlt“. Wer ein Feature baut oder am Scanner etwas klärt, zieht die Zeile hier nach.

Bedeutung der Spalte Status:

- **gebaut**: im Code und am Simulator geprüft. Am echten Scanner lief bisher nichts.
- **teilweise**: ein Teil ist gebaut, die Anmerkung sagt, was fehlt.
- **offen**: nicht begonnen.

## Phase 0: Messen am Gerät

Am echten **Reflecta DigitDia 6000 (FW 1.16, ModelId `0x003A`)** gemessen am 10.–13. Dezember 2026:

| Punkt | Status | Anmerkung |
| --- | --- | --- |
| Verbinden, Position lesen, vor, zurück, Fach anfahren | **geklärt** | **`0x04` = vor, `0x05` = zurück** (waren vertauscht, korrigiert). **`0x80` setzt nur den Zähler** und bewegt nicht; `GoToSlideAsync` fährt nun schrittweise. `0xD7`/`0x95`/`0x0F`-Offsets, `0x18` CCD-Maske, `0xD1 0x10` (`SLIDE_INIT`) und Shading korrigiert; CCD-Kanäle kommen bereits firmware-ausgerichtet (`offset=0`). **Wichtiger Fund bei 2500/5000 dpi:** `RR` läuft >8 Zeilen vor `BB` (`maxChannelLead=9` bei 2500 dpi), was im alten 8er-Ringpuffer einen -8/-16-px-Versatz verursachte → in `CcdLineRealigner` durch gepoolte Kanal-Queues behoben (`R-G=0, B-G=0, IR-G=0` verifiziert). |
| Stau provozieren, Antwort des Scanners aufzeichnen | **geklärt** | Nach ~11 s meldet `0xDD`: `SCSI status=0x02, SenseKey=0x09 ASC=0x30 ASCQ=0x01` (`Raw=7000090000000006000000003001`). `SlidePilot` pausiert sauber (`pauseReason=Transport`, Exit-Code 2) und **`slidepilot resume` läuft nach Lösen des Staus ohne Neustart/Power-Cycle weiter!** |
| Magazinende bei kürzerem Magazin | **geklärt** | Der DD6000 setzt das `LastFrame`-Bit (`0x20`) **nie** – auch über Fach 100 hinaus meldet `0xDD` konstant `Flags=0x05, Last=False` und scannt endlos leere Fenster (`Mean ~0.792, Dev ~0.036`). Magazinende wird über die Magazingröße gesteuert (optional später „N leere Fächer in Folge“). |
| Meldet der Scanner ein leeres Fach vor dem Scan? | **geklärt** | **Nein** (`0xDD` ist auch bei leerem Fach mitten im Magazin bit-identisch). Leeres Scanfenster misst `Mean=0.765 / Dev=0.0055` (mit Shading) bzw. `Mean=0.792 / Dev=0.036` (ohne Shading) → `EmptyMinMean=0.65`, `EmptyMaxDeviation=0.06`. |
| Dauer pro Dia je Einstellung | **geklärt** | 1000 dpi RGB+IR: **66 s** (mit Kal.) / **43 s** (`skipCal`). 2500 dpi RGB+IR: **111 s** / **85 s** (100 MB Rohdaten; CyberView X: ~150 s/Dia). 5000 dpi RGB+IR: nach `1-MB-READ` + `1 ms` Busy-Poll + `0xDC[0x10] InsertState=3` (aus `DD6000.dll` `ScanStratagy`) **kein Backtracking mehr** und Stream-Rate **`40,6 Zeilen/s` (~3 min/Dia** statt ursprünglich ~8 min/Dia, 401 MB Rohdaten)! Kalibrier-Overhead konstant ~25–34 s. |
| Referenzsatz mit CyberView X + IT8-Kalibrierdia | **geklärt** | 10 CyberView-X-Referenzscans (2500 dpi, **Auto Exposure + Magic Touch**) in `C:\Diascan` + 2500-dpi-16-Bit-Rohscan des SilverFast IT8.7/1-Targets **`E140430`** (Fuji Provia). 24-stufiger Graukeil zeigt exakte Sensor-Neutralbalance (`R→G: 0.9558·R - 291`, `B→G: 1.0161·B - 124`; ca. +290 Rot-Überschuss in Tiefen durch IR-Restempfindlichkeit auf Film). Mit IT8-Balance + Schwarzpunkt + sRGB-Kurve deckt sich SlidePilot im 1:1-Vergleich (`image0002.jpg`) mit CyberView X bei besserer Lichterzeichnung. |
| Mehrfachbelichtung am Gerät testen | **geklärt** | **Ja, nativ in Hardware unterstützt!** `MODE SELECT[10]=0x04` + 53-Byte `0xDC` liefert 3 Belichtungen pro Zeile + IR (`RR/GG/BB`, `R1/G1/B1`, `R2/G2/B2`, `II` → 10 Kanal-Zeilen/Bildzeile). Auch Mehrfachabtastung (`MultiSamplePasses=2`) läuft nativ (`2× RGB + 1× IR` → 7 Kanal-Zeilen/Bildzeile). |
| Drift der Kalibrierung messen | **geklärt** | 32-min-Messreihe (`15:45` kalt → `16:17` warm): Kaltstart → warm (erste 6 min) ~3–6 % Shift (`Gain B 31→33`, `ADC R 44→46`); Warmbetrieb (6→31 min) `< 1 %` Helligkeitsdrift (`Mean 0.0238→0.0240`). Einmal kalibrieren am Magazinstart + 30-min-Pausengrenze bestätigt. |
| Fokus | **geklärt** | DD6000 ist **Fixfokus** (kein Fokusmotor). `0xD1 0x10` mit `param=1/100/500` liefert identische Zeit (`31,5 s`) und Schärfe (`LaplacianVar=33.9`). `0xD1 0x10` ist reines `SLIDE_INIT`. |

## Phase 1a: Scan-Kern

| Feature | Status | Anmerkung |
| --- | --- | --- |
| Aufträge, Magazine, Journal `auftrag.json` | gebaut | |
| Scan mit Pause und Fortsetzen bei Stau, Lesefehler, getrenntem Scanner, vollem Laufwerk | gebaut & geprüft (Stau) | Stau am echten DD6000 (`09/30/01`) inkl. `resume` ohne Neustart verifiziert |
| Fortsetzen nach Stopp, Absturz, Neustart | gebaut | |
| Ordner und Dateinummer gleich Fachposition | gebaut | |
| Leere Fächer | teilweise | Erkennung nach dem Scan, Dateien werden gelöscht. Überspringen vor dem Scan fehlt (Phase 0) |
| Kalibrierung nach Anlass statt nach Zeit | gebaut | |
| Fertig-Uhrzeit aus gemessenen Zeiten | gebaut | Kalibrierzeit wird nicht getrennt eingerechnet |
| Scan-Einstellungen immer sichtbar, Änderung gilt ab dem nächsten Dia | gebaut | |
| Benachrichtigungen | **gebaut** | Windows-Tray-Benachrichtigung + Alarmton + Taskbar-Blinken + Handy-Push (`ntfy.sh`) + JSON-Webhook inkl. Stau-Erinnerung |
| Statusboard `/status` und Status als JSON | gebaut | |
| Magic Touch (Staubkorrektur über Infrarot) | teilweise | Einfaches Verfahren gebaut. Vergleich mit CyberView X fehlt. Stärke gilt pro Auftrag, nicht pro Magazin |
| Auto Exposure, Auto Contrast, Auto Balance | gebaut & geprüft | Mit IT8-Sensor-Neutralbalance (`E140430`), Schwarzpunkt und sRGB-Kurve gegen CyberView X (`image0002.jpg`) abgeglichen |
| Auto Color | offen | Herstellereigenes Verfahren, Wirkung nachbilden |
| Digital Noise Reduction | offen | |
| Zuschnitt auf das Bildfenster | **gebaut & geprüft** | IR-basierter Zuschnitt (findet Hoch- und Querformat auch bei dunklen Nacht-/Bühnendias pixelgenau) mit 33-%-RGB-Fallback; voreingestellt an |
| JPEG, Rohdaten als TIFF plus Infrarot, neu entwickeln aus Rohdaten | gebaut & geprüft | sRGB-Übertragungskurve (IEC 61966-2-1) + IT8-Sensor-Neutralbalance eingebaut |
| Kontrollansicht | teilweise | Raster, Drehen, Nachscannen, Leer markieren gebaut. Vorher/Nachher der Staubkorrektur und Vergleich mit dem Referenzsatz fehlen |
| Geräte-Panel (vor, zurück, anfahren, neu laden, kalibrieren) | gebaut | |
| Kommandozeile `slidepilot` | gebaut | |
| Oberfläche (WPF .NET 11 Fluent) | **gebaut** | Schlanke native Batch-UI (~40 MB RAM statt Blazor/Edge): Quick-Start, Live-Scan, Kontrolle, Protokoll, Geräte-Leiste, Einstellungen (speichert erst beim Klick) |
| Eigenes Fenster & Betriebssicherheit | **gebaut** | Nativ in WPF inkl. System-Tray & `SleepGuard` (verhindert Windows-Ruhezustand während laufender Magazine) |
| Scan-Profile | teilweise | Eine Voreinstellung für neue Aufträge, keine benannten Profile |
| Rohdaten nach Frist automatisch löschen | offen | Frist ist noch nicht entschieden |
| Simulator mit auslösbaren Fehlern | gebaut | Stau, Lesefehler, leeres Fach, dunkles Dia |

## Phase 1b: Lieferung und KI-Zugang

> **Scope-Entscheidung (12.12.2026):** Kundenportal, Azure-Upload und Download-Seite werden **nicht** Teil von SlidePilot — das übernimmt später ggf. ein eigenes Projekt. SlidePilot liefert lokal (Ordnerstruktur, ZIP, Export auf Datenträger).

| Feature | Status | Anmerkung |
| --- | --- | --- |
| Lieferungsansicht | teilweise | Zusammenfassung je Magazin und Ordnerpfad |
| Azure-Sync mit Warteschlange | ausgegliedert | Nicht Teil von SlidePilot (später eigenes Projekt) |
| Download-Seite mit „Alles herunterladen“ | ausgegliedert | Nicht Teil von SlidePilot (später eigenes Projekt) |
| ZIP pro Magazin | offen | |
| Automatisches Löschen im Speicher | ausgegliedert | Entfällt mit Kundenportal/Azure |
| Export auf Datenträger | offen | |
| MCP-Server (`slidepilot-mcp`) | **gebaut** | Stdio-MCP-Server (JSON-RPC 2.0, 0 NuGet-Abhängigkeiten) gegen die lokale API inkl. Live-Status, Batch-Start, Pause/Resume, Gerätebefehle und Dia-Vorschaubildern |

## Phase 2: Bildverbesserung

| Feature | Status | Anmerkung |
| --- | --- | --- |
| Mehrfachbelichtung (HDR) | offen | Parameter im Treiber vorhanden, am Gerät nicht bestätigt |
| Mehrfachabtastung gegen Rauschen | offen | Parameter im Treiber vorhanden |
| Filmprofile | offen | |
| Farbstich und Ausbleichen korrigieren | offen | |
| Hochformat und seitenverkehrte Dias erkennen | offen | |
| Große Defekte mit lernbasiertem Verfahren füllen | offen | |

## Vorgeschlagen, noch nicht entschieden

| Vorschlag | Nutzen |
| --- | --- |
| Mitschnitt der Scanner-Kommunikation im Simulator abspielen | Ein echter Stau lässt sich ohne Gerät beliebig oft nachstellen |
| Ruhezustand und Update-Neustart während eines Magazins verhindern | Windows beendet sonst einen mehrstündigen Scan |
| Probescan des ersten Dias vor dem Durchlauf | Fängt falsch eingelegte Magazine und falsche Einstellungen ab |
| Auftragszusammenfassung als Lieferschein und Rechnungsgrundlage | Dias pro Magazin, leere Fächer, Summe |
| Platzvorschau beim Anlegen eines Auftrags | Erwarteter Bedarf gegen freien Speicher |
| Kontaktbogen pro Magazin als PDF | Übersicht für den Kunden |
| Kopierprüfung beim Export auf Datenträger | Jede Datei vollständig angekommen |

## Offene Entscheidungen

- Über welchen Dienst kommen die Benachrichtigungen aufs Handy?
- Gesamt-ZIP pro Auftrag zusätzlich zur Magazin-ZIP?
- Wie lange bleiben die Rohdaten auf dem Scan-PC?
- Auf welchem Laufwerk liegen die Rohdaten (ca. 100 GB/1.000 Dias bei 2500 dpi FullSquareMount, 400 GB/1.000 Dias bei 5000 dpi)?
- ~~Heißt die heute genutzte Helligkeitskorrektur in CyberView X Auto Exposure oder Auto Contrast?~~ → **geklärt: Auto Exposure** (zusammen mit Magic Touch).
- Open Source: Lizenz und rechtliche Lage des Protokollwissens.

## Bekannte Schwächen im Code

- ~~Die Einstellungsseite ändert Werte sofort, nicht erst beim Speichern.~~ → **behoben** im WPF-Einstellungsdialog.
- ~~Die Tests liefen bisher nur über den eingebauten Ersatz-Runner~~ → **geklärt:** `dotnet test` mit xunit läuft sauber.
- Magic Touch (Staubkorrektur) noch an sichtbar staubigen/verkratzten Dias sowie hellem Tageslichtmotiv gegenprüfen.

Die Bildschirmentwürfe für Scan- und Auftragsansicht liegen nicht im Repository. Die gebaute Oberfläche folgt ihnen.
