# DiaScan – Roadmap und Stand

Stand: 8. Dezember 2026, Branch `feature/diascan-app`. Das Konzept dahinter steht in [KONZEPT.md](KONZEPT.md).

Diese Datei ist die Quelle für „was ist fertig, was fehlt“. Wer ein Feature baut oder am Scanner etwas klärt, zieht die Zeile hier nach.

Bedeutung der Spalte Status:

- **gebaut**: im Code und am Simulator geprüft. Am echten Scanner lief bisher nichts.
- **teilweise**: ein Teil ist gebaut, die Anmerkung sagt, was fehlt.
- **offen**: nicht begonnen.

## Phase 0: Messen am Gerät

Am echten **Reflecta DigitDia 6000 (FW 1.16, ModelId `0x003A`)** gemessen am 10./11. Dezember 2026:

| Punkt | Status | Anmerkung |
| --- | --- | --- |
| Verbinden, Position lesen, vor, zurück, Fach anfahren | **geklärt** | **`0x04` = vor, `0x05` = zurück** (waren vertauscht, korrigiert). **`0x80` setzt nur den Zähler** und bewegt nicht; `GoToSlideAsync` fährt nun schrittweise. `0xD7`/`0x95`/`0x0F`-Offsets, `0x18` CCD-Maske, `0xD1 0x10` (`SLIDE_INIT`) und Shading korrigiert; CCD-Kanäle kommen bereits firmware-ausgerichtet (`offset=0`). |
| Stau provozieren, Antwort des Scanners aufzeichnen | **geklärt** | Nach ~11 s meldet `0xDD`: `SCSI status=0x02, SenseKey=0x09 ASC=0x30 ASCQ=0x01` (`Raw=7000090000000006000000003001`). `DiaScan` pausiert sauber (`pauseReason=Transport`, Exit-Code 2) und **`diascan resume` läuft nach Lösen des Staus ohne Neustart/Power-Cycle weiter!** |
| Magazinende bei kürzerem Magazin | teilweise | Auch ganz ohne Magazin im Kanal setzte der DD6000 kein `LastFrame`-Bit (`0x20`) und scannte leere Fenster (`Mean ~0.765, Dev ~0.0055`). Kurzes Magazin bis Anschlag noch zu testen. |
| Meldet der Scanner ein leeres Fach vor dem Scan? | **geklärt** | **Nein** (`0xDD` ist bit-identisch zu belegten Fächern). Leeres Scanfenster misst **`Mean=0.765, Dev=0.0055`** → `EmptyMinMean` auf `0.65` angepasst. Hinweis: Bei leerem Fach im Magazin unbedingt Verhalten von CyberView X vs. `0x1B` prüfen (bei `0x1B` auf leerem Schacht mit Magazin davor rückte der Scanner nach). |
| Dauer pro Dia je Einstellung | **geklärt (1000 dpi)** | 1000 dpi RGB+IR: **~66 s** mit Kalibrierung (Dia 1), **~43 s** pro Folgedia (`skipCal=True` akzeptiert). 2500/5000 dpi noch offen. |
| Referenzsatz mit CyberView X scannen | offen | 20 bis 30 Dias, Maßstab für Staubkorrektur, Farbe und Schärfe |
| Mehrfachbelichtung am Gerät testen | offen | Nimmt die Firmware des 6000 den Modus an? |
| Drift der Kalibrierung messen | offen | Legt die Pausendauer für eine neue Kalibrierung fest (heute 30 min) |
| Fokus | offen | Protokoll kennt Fokusposition und Autofokus-Modus, der Treiber setzt beides nicht |

## Phase 1a: Scan-Kern

| Feature | Status | Anmerkung |
| --- | --- | --- |
| Aufträge, Magazine, Journal `auftrag.json` | gebaut | |
| Scan mit Pause und Fortsetzen bei Stau, Lesefehler, getrenntem Scanner, vollem Laufwerk | gebaut | Wie der echte Scanner einen Stau meldet, ist ungeprüft |
| Fortsetzen nach Stopp, Absturz, Neustart | gebaut | |
| Ordner und Dateinummer gleich Fachposition | gebaut | |
| Leere Fächer | teilweise | Erkennung nach dem Scan, Dateien werden gelöscht. Überspringen vor dem Scan fehlt (Phase 0) |
| Kalibrierung nach Anlass statt nach Zeit | gebaut | |
| Fertig-Uhrzeit aus gemessenen Zeiten | gebaut | Kalibrierzeit wird nicht getrennt eingerechnet |
| Scan-Einstellungen immer sichtbar, Änderung gilt ab dem nächsten Dia | gebaut | |
| Benachrichtigungen | teilweise | Webhook gebaut. Windows-Benachrichtigung und Ton fehlen |
| Statusboard `/status` und Status als JSON | gebaut | |
| Magic Touch (Staubkorrektur über Infrarot) | teilweise | Einfaches Verfahren gebaut. Vergleich mit CyberView X fehlt. Stärke gilt pro Auftrag, nicht pro Magazin |
| Auto Exposure, Auto Contrast, Auto Balance | gebaut | Nicht mit CyberView X verglichen |
| Auto Color | offen | Herstellereigenes Verfahren, Wirkung nachbilden |
| Digital Noise Reduction | offen | |
| Zuschnitt auf das Bildfenster | **gebaut & geprüft** | IR-basierter Zuschnitt (findet Hoch- und Querformat auch bei dunklen Nacht-/Bühnendias pixelgenau) mit 33-%-RGB-Fallback; voreingestellt an |
| JPEG, Rohdaten als TIFF plus Infrarot, neu entwickeln aus Rohdaten | gebaut | Gamma 2,2 ist ein Startwert |
| Kontrollansicht | teilweise | Raster, Drehen, Nachscannen, Leer markieren gebaut. Vorher/Nachher der Staubkorrektur und Vergleich mit dem Referenzsatz fehlen |
| Geräte-Panel (vor, zurück, anfahren, neu laden, kalibrieren) | gebaut | |
| Kommandozeile `diascan` | gebaut | |
| Blazor-Oberfläche | teilweise | Alle Ansichten gebaut, Klicks nie getestet. Eigenes CSS statt Fluent-Komponenten |
| Eigenes Fenster | teilweise | Edge im App-Modus statt eingebettetem Fenster |
| Scan-Profile | teilweise | Eine Voreinstellung für neue Aufträge, keine benannten Profile |
| Rohdaten nach Frist automatisch löschen | offen | Frist ist noch nicht entschieden |
| Simulator mit auslösbaren Fehlern | gebaut | Stau, Lesefehler, leeres Fach, dunkles Dia |

## Phase 1b: Lieferung und KI-Zugang

| Feature | Status | Anmerkung |
| --- | --- | --- |
| Lieferungsansicht | teilweise | Zusammenfassung je Magazin und Ordnerpfad |
| Azure-Sync mit Warteschlange | offen | |
| Download-Seite mit „Alles herunterladen“ | offen | |
| ZIP pro Magazin | offen | |
| Automatisches Löschen im Speicher | offen | |
| Export auf Datenträger | offen | |
| MCP-Server | offen | Die HTTP-Schnittstelle der App deckt die Befehle bereits ab |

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
- Wie lange bleibt der Download verfügbar, wie lange bleiben die Rohdaten?
- Auf welchem Laufwerk liegen die Rohdaten (bis 355 GB bei 2500 dpi, 1,4 TB bei 5000 dpi pro großem Auftrag)?
- Heißt die heute genutzte Helligkeitskorrektur in CyberView X Auto Exposure oder Auto Contrast?
- Open Source: Lizenz und rechtliche Lage des Protokollwissens.

## Bekannte Schwächen im Code

- Die Einstellungsseite ändert Werte sofort, nicht erst beim Speichern.
- Die Oberfläche liest dieselben Auftragsdaten, die der Scan gerade fortschreibt, und kann kurz einen veralteten Stand zeigen.
- Die Tests liefen bisher nur über den eingebauten Ersatz-Runner (`-p:OfflineShim=true`), nicht über `dotnet test` mit xunit.
- Schwellwerte für leeres Fach, sehr dunkel, Staubkorrektur und Zuschnitt sind Startwerte ohne echte Scans.

Die Bildschirmentwürfe für Scan- und Auftragsansicht liegen nicht im Repository. Die gebaute Oberfläche folgt ihnen.
