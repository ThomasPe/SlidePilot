# SlidePilot – Konzept

Stand des Konzepts: 8. Dezember 2026. Was davon gebaut ist, steht in [ROADMAP.md](ROADMAP.md).

SlidePilot ersetzt CyberView X am Reflecta DigitDia 6000 durch eine Windows-App, die einen Kundenauftrag mit 1.000 bis 5.000 Dias vom ersten Magazin bis zum Download-Link führt und bei Stau oder Fehler pausiert statt abzustürzen.

## Rahmen

| Punkt | Festlegung |
| --- | --- |
| Gerät | Reflecta DigitDia 6000, Auflösungen 250, 500, 1000, 2500 und 5000 dpi |
| Volumen | etwa ein Kunde pro Monat mit 1.000 bis 5.000 Dias, geliefert in 36er-, 50er- oder 100er-Magazinen |
| Auslieferung | JPEG; üblich 2500 dpi (ca. 5 MB pro Bild), in Ausnahmen 5000 dpi (ca. 20 MB) |
| Plattform | nur Windows, 64 Bit |
| Lizenz | Open Source möglich, nicht zwingend |

Aus dem Prototyp (jetzt unter `poc/`) wird nur die Gerätetechnik übernommen. Bedienoberfläche und Funktionsumfang sind in diesem Konzept neu entworfen.

Die übernommene Technik:

- Direkter Zugriff auf den Scanner über den Windows-eigenen Treiber `usbscan.sys`, ohne CyberView X, TWAIN oder Treibertausch
- Magazinsteuerung: ein Dia vor und zurück, Dia Nr. N anfahren, Magazin neu laden, Magazinende erkennen
- Scan mit 16 Bit pro Farbkanal plus eigenem Infrarotkanal
- Kalibrierung in drei Modi: nur Firmware, einmal pro Magazin, vor jedem Dia
- Simulator des DigitDia 6000 für Entwicklung und Tests ohne angeschlossenes Gerät

## Arbeitsablauf

Der Auftrag ist die zentrale Einheit: ein Kunde, eine Liste von Magazinen, ein Satz Scan-Einstellungen. Alles andere hängt daran.

1. **Auftrag anlegen.** Kundenname, Auflösung (2500 oder 5000 dpi), Staubkorrektur an oder aus, Lieferart. Die App legt den Auftragsordner an.
2. **Magazine erfassen.** Jedes Magazin bekommt einen Namen (die Beschriftung des Kastens) und eine Größe (36, 50 oder 100). Die Liste lässt sich vorab komplett eintippen oder beim Einlegen Stück für Stück ergänzen.
3. **Magazin einlegen und starten.** Ein Klick. Die App zeigt sofort die voraussichtliche Fertig-Uhrzeit.
4. **Scan läuft unbeaufsichtigt.** Jedes Dia wird direkt nach dem Scan als Rohdatei gesichert, zum JPEG entwickelt und hochgeladen. Bei Stau oder Fehler pausiert die App und meldet sich.
5. **Magazin kontrollieren.** Miniaturübersicht mit markierten Auffälligkeiten. Einzelne Positionen lassen sich nachscannen, drehen oder als leer markieren.
6. **Nächstes Magazin.** Die App schlägt das nächste Magazin der Liste vor.
7. **Auftrag abschließen.** Download-Link erzeugen, auf Wunsch Kopie auf USB-Stick oder Festplatte, Rohdaten nach einer Frist löschen.

## Bedienoberfläche

Die App hat sechs Ansichten. Sie folgen dem Arbeitsablauf, nicht den Funktionen des Scanners.

| Ansicht | Zweck | Zeigt |
| --- | --- | --- |
| Aufträge | Startseite, Überblick | Alle Aufträge mit Fortschritt (Dias und Magazine), offene Aufgaben wie „Magazin 7 wartet auf Kontrolle“ |
| Auftrag | Ein Kunde von Anfang bis Ende | Magazinliste mit Zustand je Magazin (offen, läuft, pausiert, zu kontrollieren, fertig), Einstellungen, Restzeit für den ganzen Auftrag |
| Scan | Das laufende Magazin | Aktuelles Dia groß, Position „23 von 50“, Fertig-Uhrzeit, Filmstreifen der letzten Dias, Pause und Stopp |
| Kontrolle | Qualität eines fertigen Magazins | Raster aller Dias, Auffälligkeiten markiert, Staubkorrektur vorher und nachher, Aktionen Nachscannen, Drehen, Leer |
| Lieferung | Übergabe an den Kunden | Upload-Stand, Download-Link mit Ablaufdatum, Export auf Datenträger |
| Einstellungen | Einmaliges Einrichten | Scan-Profile, Speicherorte, Benachrichtigungen, Azure-Zugang, Kalibrierung |

Grundsätze für alle Ansichten:

- Ein Hauptknopf pro Zustand: „Magazin starten“, „Fortsetzen“, „Kontrolle abschließen“.
- Der Scannerzustand steht dauerhaft in einer Statusleiste: verbunden, Position, bereit oder beschäftigt.
- Position und Fertig-Uhrzeit sind in der Scan-Ansicht so groß, dass sie quer durch den Raum lesbar sind.
- Im Fehlerfall erscheint ein Balken mit Klartext und dem nächsten Schritt, kein modaler Dialog.
- Die manuelle Gerätesteuerung (vor, zurück, Position anfahren, Magazin neu laden) liegt in einem eigenen Geräte-Panel und ist aus jeder Ansicht erreichbar.

Die Scan-Einstellungen des Auftrags sind immer sichtbar: Eine Leiste unter den Reitern zeigt sie in jeder Ansicht des Auftrags, also auch während des Scans. Änderungen während eines laufenden Magazins gelten ab dem nächsten Dia. Das Journal hält fest, mit welchen Einstellungen jedes Dia gescannt wurde.

**Technik der Oberfläche**

Die Oberfläche ist eine Web-Oberfläche in Blazor. Die App liefert sie selbst aus und zeigt sie am Scan-PC in einem eigenen Fenster.

- Das Statusboard ist eine Seite derselben Oberfläche, kein zweites Programm.
- Ein Coding-Agent kann die Oberfläche selbst starten, per Screenshot prüfen und korrigieren.
- Die Sprache bleibt C#. Das Aussehen ist mit Fluent-Komponenten nah an Windows, aber nicht nativ.

## Aufbau und Zugänge

Eine Scan-Steuerung im Hintergrund bedient den Scanner. Oberfläche, Statusboard, Kommandozeile und KI-Assistent sind vier Zugänge zu derselben Steuerung.

| Zugang | Gedacht für | Umfang |
| --- | --- | --- |
| Blazor-Oberfläche im eigenen Fenster | Tägliche Arbeit am Scan-PC | Alles |
| Statusboard im Browser | Blick vom Handy im Heimnetz | Nur lesen |
| Kommandozeile `slidepilot` | Skripte, Tests, Coding-Agenten | Status abfragen, Aufträge und Magazine anlegen, Magazin starten, pausieren und fortsetzen, Position anfahren, einzelnes Dia nachscannen |
| MCP-Server | Scannen mit KI-Unterstützung | Dieselben Befehle als Werkzeuge, dazu Miniaturen der Dias zum Ansehen |

- Die Scan-Steuerung läuft getrennt von der Oberfläche. Ein Fehler in der Anzeige bricht keinen Scan ab.
- Alle Zugänge gehen durch dieselbe Warteschlange. Zwei Befehle erreichen den Scanner nie gleichzeitig.
- Kommandozeile und MCP-Server arbeiten auch mit dem Simulator. Ein Coding-Agent kann damit jeden Ablauf ohne Gerät durchspielen.
- Kommandozeile und MCP-Server sind nur am Scan-PC selbst erreichbar. Das Löschen von Aufträgen, Rohdaten und Downloads bleibt der Oberfläche vorbehalten.

Beispiele für die Arbeit mit einem KI-Assistenten über den MCP-Server:

- „Lege den Auftrag Müller mit zwölf 50er-Magazinen an und starte das erste.“
- „Was ist beim Scan gerade los, und wann ist das Magazin fertig?“
- „Sieh dir Magazin 3 an und nenne mir die Dias, die ich nachscannen sollte.“

## Fehler, Stau und Fortsetzen

Bei jedem Fehler gilt dieselbe Regel: Verbindung halten, Magazin pausieren, melden, nach dem Beheben an derselben Position weitermachen. Die Nummerierung verrutscht dabei nie, weil jede Datei an ihre Fachposition gebunden ist.

Die Protokollanalyse ([PROTOCOL.md](PROTOCOL.md)) nennt drei Ursachen für die Abstürze von CyberView X 5.16.75:

- Bei einer unerwarteten Antwort des Scanners schließt das Programm die Geräteverbindung mitten im Scan und zeigt einen Fehlerdialog. Ein Stau führt genau dorthin.
- Scanner-Modul und Staubentfernung sind 32-Bit-Programme und stoßen bei großen 16-Bit-Scans mit Infrarot an die Speichergrenze.
- Mit Infrarot schreibt das Programm eine Datei nach `C:\Windows\System32`, was ohne Administratorrechte scheitert.

SlidePilot läuft mit 64 Bit, schreibt nur in den Auftragsordner und setzt die Verbindung nach einer unerwarteten Antwort zurück, statt sie zu schließen.

| Ereignis | Woran die App es erkennt | Reaktion |
| --- | --- | --- |
| Stau oder Transport hängt | Transportbefehl endet mit Fehlercode, oder der Scanner wird innerhalb der Wartezeit nicht bereit | Pause, Alert, Position anzeigen. Nach „Fortsetzen“ liest die App die Position neu aus und bietet an: dieses Dia erneut scannen oder mit dem nächsten weiter |
| Fehler mitten im Scan eines Dias | Lesefehler oder unerwartete Antwort | Verbindung zurücksetzen, dasselbe Dia einmal automatisch wiederholen. Beim zweiten Fehler Pause und Alert |
| Scanner getrennt oder ausgeschaltet | Gerät nicht mehr erreichbar | Pause, Alert, automatisch neu verbinden, dann „Fortsetzen“ anbieten |
| Magazinende früher als erwartet | Scanner meldet letztes Dia vor der erfassten Magazingröße | Magazin mit der tatsächlichen Anzahl abschließen und den Unterschied vermerken |
| Leeres Fach | Scanner meldet kein Dia im Fach. Meldet er das nicht zuverlässig, erkennt die App das nahezu einfarbige Bild nach dem Scan | Fach ohne Scan überspringen. Ein bereits gescanntes leeres Bild wird samt Rohdatei gelöscht. Die Nummer des Fachs bleibt frei |
| App-Absturz, Windows-Neustart, Stromausfall | Beim Start liegt ein unfertiges Magazin im Journal | Fortsetzen beim ersten nicht gesicherten Dia anbieten |
| Festplatte fast voll | Freier Platz reicht nicht für das nächste Dia | Vor dem nächsten Dia pausieren, Alert |
| Upload schlägt fehl | Fehler der Azure-Übertragung | Scan läuft weiter, Upload wird später wiederholt |

Grundlage ist ein Journal pro Auftrag: Nach jedem Dia hält die App Fachposition, Dateien, Zustand und Dauer fest. Daraus entstehen Fortsetzen, Nummerierung und Zeitschätzung.

Welchen Fehlercode der DigitDia 6000 bei einem Stau tatsächlich liefert, steht nicht in der Protokollanalyse. Das muss einmal am Gerät gemessen werden: Stau provozieren, Antwort des Scanners aufzeichnen.

## Zeitschätzung, Benachrichtigungen und Statusboard

Beim Start eines Magazins zeigt die App eine Fertig-Uhrzeit, die aus eigenen Messungen stammt, nicht aus festen Tabellen.

**Zeitschätzung**

- Die App speichert die Dauer jedes gescannten Dias zusammen mit den Einstellungen: Auflösung, Infrarot an oder aus, Mehrfachbelichtung, Kalibriermodus.
- Fertig-Uhrzeit = jetzt + verbleibende Dias × typische Dauer für genau diese Einstellungen, plus einmalig die Kalibrierung.
- Für eine noch nie benutzte Kombination erscheint die Schätzung nach den ersten zwei bis drei Dias.
- Die Auftragsansicht rechnet dieselbe Zahl auf alle offenen Magazine hoch: verbleibende Scanstunden für den ganzen Auftrag.

**Benachrichtigungen**

| Ereignis | Am PC | Aufs Handy |
| --- | --- | --- |
| Magazin fertig | Windows-Benachrichtigung und Ton | ja |
| Pause wegen Stau oder Fehler | Windows-Benachrichtigung und Ton | ja, mit Wiederholung, solange niemand reagiert |
| Scanner getrennt | Windows-Benachrichtigung | ja |
| Auftrag vollständig hochgeladen | Windows-Benachrichtigung | optional |

Der Weg aufs Handy ist ein allgemeiner Webhook: Die App ruft bei jedem Ereignis eine einstellbare Adresse auf. Daran lässt sich Home Assistant ebenso anschließen wie ein anderer Dienst.

**Statusboard im lokalen Netz**

Die App liefert eine kleine Webseite aus, die jedes Gerät im Heimnetz im Browser öffnen kann, etwa `http://scan-pc:8080/status`.

- Inhalt: Auftrag und Magazin, Position „23 von 50“, Fertig-Uhrzeit, Miniatur des letzten Dias, Zustand (läuft, pausiert, Fehler mit Klartext), Fortschritt des ganzen Auftrags.
- Die Seite aktualisiert sich selbst und ist für das Handy ausgelegt.
- Nur lesend: kein Start, kein Stopp, keine Kundendaten außer dem Auftragsnamen. Erreichbar nur im lokalen Netz.
- Derselbe Status steht als JSON bereit, damit Home Assistant ihn als Sensor einlesen kann.

## Dateien und Benennung

Jedes Magazin wird ein Ordner mit dem Magazinnamen, jedes Dia eine Datei mit Magazinname und laufender Nummer. Die Rohdaten liegen getrennt davon und gehen nicht an den Kunden.

```
Aufträge/
  2026-12 Müller/
    01 Italien 1978/
      Italien 1978_001.jpg
      Italien 1978_002.jpg
    02 Familienfeiern/
      Familienfeiern_001.jpg
    _roh/
      01 Italien 1978/
        001.tif
        001_ir.tif
    auftrag.json
```

- **Ordner:** Magazinname mit vorangestellter Reihenfolgenummer, damit die Magazine beim Kunden in Scan-Reihenfolge erscheinen.
- **Nummer:** dreistellig, beginnt in jedem Magazin bei 001 und entspricht der Fachposition. Ein leeres Fach hinterlässt eine Lücke, dafür findet der Kunde zu jeder Datei das Dia im Magazin wieder.
- **Lieferdatei:** JPEG in der Auflösung des Auftrags, Zielgröße wie heute etwa 5 MB bei 2500 dpi und 20 MB bei 5000 dpi.
- **Rohdatei:** TIFF mit 16 Bit pro Farbkanal plus Infrarotkanal als eigene Datei. Damit lassen sich Staubkorrektur und Farbe neu rechnen, ohne das Dia erneut zu scannen.
- **Journal:** `auftrag.json` hält Einstellungen, Magazine, Zustand und Dauer jedes Dias fest.

Rohdaten sind groß und werden deshalb nur befristet aufbewahrt. Unkomprimiert, berechnet für den Scanbereich des Prototyps von 1,45 × 0,98 Zoll:

| Auflösung | Bildgröße | Rohdaten pro Dia | 1.000 Dias | 5.000 Dias |
| --- | --- | --- | --- | --- |
| 2500 dpi | 3625 × 2450 Pixel | 71 MB | 71 GB | 355 GB |
| 5000 dpi | 7250 × 4900 Pixel | 284 MB | 284 GB | 1,4 TB |

Verlustfreie Kompression im TIFF verringert diese Mengen. Die App löscht die Rohdaten eines Auftrags automatisch nach einer einstellbaren Frist ab Lieferung.

## Kalibrierung

SlidePilot kalibriert einmal beim Start eines Magazins und danach nur aus einem konkreten Anlass, nicht nach Zeit.

| Anlass | Neu kalibrieren |
| --- | --- |
| Magazin wird gestartet | ja |
| Auflösung, Farbtiefe oder Infrarot geändert | ja, vor dem nächsten Dia |
| Scanner war ausgeschaltet oder getrennt | ja, vor dem nächsten Dia |
| Pause wegen Stau oder Fehler | nein, erst ab einer einstellbaren Pausendauer |
| Knopf im Geräte-Panel | ja |

- Die Kalibrierung gleicht die ungleichmäßige Empfindlichkeit der Sensorpixel und die Lichtverteilung aus. Beides ändert sich vor allem mit der Temperatur, also nach dem Einschalten und nach langem Stillstand.
- Ab welcher Pausendauer eine neue Kalibrierung nötig ist, entscheidet eine Messung in Phase 0: einmal kalibrieren, dann über zwei Stunden in Abständen ein leeres Fach scannen und die Abweichung bestimmen.
- Das Journal vermerkt jede Kalibrierung, damit Helligkeitssprünge zwischen zwei Dias nachvollziehbar bleiben.

## Bildverarbeitung

Die Staub- und Kratzerkorrektur über den Infrarotkanal ist die wichtigste Bildfunktion der ersten Ausbaustufe und muss mindestens so gut sein wie die von CyberView X.

Alle sechs automatischen Korrekturen von CyberView X gibt es auch in SlidePilot. Voreingestellt sind die beiden, die heute bei Kundenaufträgen laufen: automatische Helligkeit und Magic Touch.

Jedes Dia durchläuft dieselbe Kette: Rohscan mit Infrarot, Kalibrierung, Staubkorrektur, Farbe und Belichtung, Zuschnitt, Drehung, JPEG. Scannen und Entwickeln sind getrennt: Die Kette läuft aus den Rohdaten und lässt sich für ein Magazin mit anderen Einstellungen wiederholen.

| Funktion | Was sie tut | Phase |
| --- | --- | --- |
| Magic Touch | Staub- und Kratzerentfernung über den Infrarotkanal | 1 |
| Auto Exposure | Belichtung für den größten Umfang zwischen Schwarz und Weiß | 1 |
| Auto Balance | Gleicht die Farbkanäle über das Histogramm aus und entfernt Farbstich | 1 |
| Auto Contrast | Setzt Weiß- und Schwarzpunkt automatisch | 1 |
| Auto Color | Farbverbesserung nach einem Verfahren des Herstellers | 1 |
| Digital Noise Reduction | Filter gegen Filmkorn | 1 |
| Automatischer Zuschnitt auf das Bildfenster | Entfernt den Diarahmen | 1 |
| Mehrfachbelichtung für dunkle Dias | Zwei Belichtungen pro Dia, verrechnet zu einem Bild mit mehr Zeichnung in den Schatten (HDR) | 2 |
| Mehrfachabtastung gegen Rauschen | Mehrere Durchgänge pro Dia | 2 |
| Filmprofile | Farbprofile je Filmtyp | 2 |

Die ersten sechs Zeilen sind die automatischen Korrekturen laut [CyberView X5 Handbuch](https://manualmachine.com/reflecta/mf5000/2502807-user-manual). Auto Color ist ein herstellereigenes Verfahren: SlidePilot bildet die Wirkung nach, Maßstab ist der Referenzsatz. Die Einstelldateien der CyberView-X-Installation (`RGB_Balance_V2-CCD.INI`, `AUTOCOLOR-CCD.INI`, `AUTOCROP_V2.INI`) dienen dabei als Anhaltspunkt.

**Mehrfachbelichtung (HDR)**

- Der DigitDia 8000 bietet die Funktion ab Werk als [Multipass Xposure](https://www.foto-erhardt.de/zubehoer/dies-das/scanner/reflecta-digitdia-8000-dia-filmscanner.html).
- Weg 1: Das Protokoll enthält einen Mehrfachbelichtungs-Modus mit zwei Belichtungszeiten und getrennt markierten Bildzeilen. Ob die Firmware des DigitDia 6000 ihn annimmt, zeigt ein Test in Phase 0.
- Weg 2, falls nicht: Die App scannt das Dia zweimal mit unterschiedlicher Belichtungszeit und verrechnet beide Scans. Das Dia bleibt dazwischen im Schacht.
- Preis in beiden Fällen: deutlich längere Scanzeit pro Dia. Die Funktion ist deshalb pro Magazin zuschaltbar.

**Staubkorrektur**

- Verfahren: Aus dem Infrarotbild entsteht eine Maske der Defekte, die maskierten Stellen werden aus der Umgebung aufgefüllt.
- Grenze des Verfahrens: Bei Kodachrome und Schwarzweißfilm arbeitet Infrarot-Korrektur unzuverlässig. Die Stärke ist deshalb pro Magazin wählbar: aus, normal, stark.
- Abnahme: ein Referenzsatz von 20 bis 30 Dias (sauber, staubig, zerkratzt, Kodachrome), einmal mit CyberView X und Magic Touch gescannt. Die Kontrollansicht zeigt beide Ergebnisse nebeneinander.
- Weil Rohbild und Infrarotkanal gespeichert sind, lässt sich das Verfahren ohne Scanner weiterentwickeln und auf alte Aufträge erneut anwenden.

**Phase 2: moderne Verfahren**

- Korrektur von Farbstich und Ausbleichen alter Dias
- Rauschminderung
- Erkennung von Hochformat und seitenverkehrt eingelegten Dias
- Auffüllen großer Defekte, die das Infrarotbild zeigt, mit einem lernbasierten Verfahren

## Kunden-Download

Jedes fertige JPEG wird sofort in einen Azure Blob Storage kopiert. Der Kunde bekommt einen Link auf eine Seite mit einem Knopf „Alles herunterladen“. Bis zum Löschen ist das zugleich die zweite Kopie außer Haus.

**Synchronisierung**

- Ein Container pro Auftrag, Speicherort in der EU, kein öffentlicher Zugriff.
- Der Upload läuft im Hintergrund aus einer Warteschlange, die einen Neustart übersteht. Er blockiert den Scan nie.
- Bei 50 Mbit/s Upload (6,25 MB pro Sekunde) braucht ein JPEG mit 5 MB knapp eine Sekunde, eines mit 20 MB gut drei Sekunden. Der Upload hält also mit dem Scanner Schritt.
- Wird ein Dia nachgescannt oder gedreht, ersetzt die App die Datei auch im Speicher.

**Download-Seite**

- Eine Seite pro Auftrag hinter einem nicht erratbaren Link mit Ablaufdatum. Kein Konto, kein Durchblättern der Bilder.
- Oben der Knopf „Alles herunterladen“, darunter jedes Magazin einzeln als ZIP.
- Die ZIP eines Magazins entsteht, sobald dessen Kontrolle abgeschlossen ist.

| Menge | 2500 dpi | 5000 dpi |
| --- | --- | --- |
| Magazin mit 50 Dias | 250 MB | 1 GB |
| Auftrag mit 1.000 Dias | 5 GB | 20 GB |
| Auftrag mit 5.000 Dias | 25 GB | 100 GB |

Eine einzelne ZIP für den ganzen Auftrag ist bei diesen Mengen anfällig für Abbrüche. „Alles herunterladen“ lädt deshalb die Magazin-ZIPs nacheinander. Eine zusätzliche Gesamt-ZIP für kleine Aufträge ist eine offene Entscheidung.

**Aufräumen**

- Link und Dateien laufen nach einer festen Frist ab. Das Ablaufdatum steht auf der Download-Seite.
- Azure löscht den Container danach automatisch über eine Lebenszyklusregel.
- Die Bilder sind private Familienfotos: Speicherort, Frist und Löschung gehören in die Auftragsbestätigung an den Kunden.

## Phasen

Phase 1 endet, wenn ein kompletter Kundenauftrag ohne CyberView X durchläuft. Davor steht eine kurze Messphase am Gerät.

| Phase | Inhalt | Fertig, wenn |
| --- | --- | --- |
| 0 Messen | Stau provozieren und Antwort des Scanners aufzeichnen, leeres Fach prüfen, Dauer pro Dia je Einstellung messen, Referenzsatz mit CyberView X scannen, Mehrfachbelichtung am Gerät testen, Drift der Kalibrierung messen | Fehlercodes, Zeiten und Referenzbilder liegen vor |
| 1a Scan-Kern | Aufträge und Magazine, Scan mit Pause und Fortsetzen, Journal, Ordner und Nummerierung, Fertig-Uhrzeit, Benachrichtigungen, Statusboard, die sechs automatischen Korrekturen, Zuschnitt, JPEG, Kontrollansicht, Kommandozeile | Ein Auftrag läuft komplett durch, und ein provozierter Stau endet in Pause und Fortsetzen |
| 1b Lieferung und KI-Zugang | Azure-Sync, Download-Seite, Magazin-ZIPs, automatisches Löschen, Export auf Datenträger, MCP-Server | Ein Kunde lädt seinen Auftrag über den Link herunter |
| 2 Bildverbesserung | Mehrfachbelichtung, Mehrfachabtastung, Filmprofile, moderne Verfahren | Jedes Verfahren ist am Referenzsatz sichtbar besser |
| Später | Veröffentlichung als Open Source, weitere Scanner der Reihe (Profile für DigitDia 5000 und 7000 sind im Treiber angelegt) | offen |

## Offene Fragen

- Welchen Fehlercode liefert der DigitDia 6000 bei einem Stau?
- Meldet der Scanner ein leeres Fach zuverlässig vor dem Scan? Davon hängt ab, ob leere Fächer übersprungen oder erst nach dem Scan verworfen werden.
- Heißt die heute genutzte Helligkeitskorrektur in CyberView X Auto Exposure oder Auto Contrast?
- Über welchen Dienst kommen die Benachrichtigungen aufs Handy?
- Braucht es zusätzlich zur Magazin-ZIP eine Gesamt-ZIP pro Auftrag?
- Wie lange bleibt der Download verfügbar, und wie lange bleiben die Rohdaten auf der Platte?
- Auf welchem Laufwerk liegen die Rohdaten? Ein großer Auftrag braucht 355 GB bei 2500 dpi und 1,4 TB bei 5000 dpi.
- Open Source: Welche Lizenz? Das Protokollwissen stammt aus der Analyse der CyberView-X-Dateien; die rechtliche Lage ist vor einer Veröffentlichung zu klären.
