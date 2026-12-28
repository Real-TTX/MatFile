# Tests

## Unit-Tests (ohne Container)

`MatFile.Tests` prüft die Bausteine, die für sich allein entscheidbar sind – vor allem
die Pfadprüfung, an der hängt, ob ein Ausbruch aus einem Speicherort möglich ist.

```powershell
dotnet test MatFile.slnx
```

| Datei | Prüft |
|---|---|
| `PathGuardTests.cs` | Normalisierung, Eltern- und Namensregeln, Auflösung gegen den Speicherort, blockierte Ausbrüche über `..` und absolute Pfade, **Speicherort auf der Wurzel** |
| `RemotePathTests.cs` | Basispfad der Gegenstelle vereinheitlichen und zusammensetzen, blockierte Ausbrüche |
| `PermissionModeTests.cs` | Bitmuster ↔ Oktalschreibweise der Zugriffsrechte, Sonderbits bleiben aussen vor, Grenzen |
| `PreviewPolicyTests.cs` | Welche Endung als was gilt und was **nie inline** ausgeliefert wird (HTML, SVG) |
| `ConnectionSettingsTests.cs` | JSON lesen/schreiben inkl. kaputter Datei, Standardports je Protokoll |
| `ConfigStoreTests.cs` | Standardwerte beim ersten Start, Speichern und Wiederlesen, kaputte oder unbekannte Einträge |
| `PasswordHasherTests.cs` | PBKDF2-Format, eigenes Salz je Hash, abgelehnte Fremdformate |
| `ConnectionPoolTests.cs` | Wiederverwenden, nie zwei Ausleihen derselben Verbindung, Kaputtes und Abgerissenes wird geschlossen, Höchstzahl je Gegenstelle, Aufräumen und Beenden, Schlüssel verrät das Kennwort nicht |
| `RootPermissionsTests.cs` | Rechte mehrerer Rollen addieren sich |
| `Platform/BridgeTests.cs` | Verwaltung › MatCloud (Rechte, Code, Name, Ausschalten, Trennen), wann die Brücke zu bleiben muss, und ein Besucher durch den echten Tunnel: Anmeldung, Download, Bremse je Besucher; und dass die Seite einer anderen Brücke nichts ändert. `BridgeCloud.cs` ist das kleine MatCloud dazu, auf echten Sockets nach MatDesign `docs/BRIDGE.md` |

Die CI führt sie bei jedem Push mit aus (`dotnet test MatFile.slnx`).

# Integrationstests

Die Skripte laufen gegen den **laufenden Container** und prüfen die Anwendung von außen
(HTTP, Cookies, Antiforgery). Sie beginnen mit dem Standardkonto `admin` / `admin`.
`test-auth.ps1` ändert dessen Kennwort und setzt es am Ende wieder zurück – dafür senkt es
kurz die Mindestlänge über `/api/system`, weil `admin` sonst zu kurz wäre. Am saubersten
bleibt trotzdem eine **frische Datenbank** je Suite.

## Alles auf einmal: eigener Teststack

`run-all.ps1` setzt vor **jeder** Suite eine frische Datenbank auf – standardmäßig auf dem
Teststack aus `docker-compose.test.yml` (Port **2223**, eigenes Volume, Container
`matfile-test`). Der Entwicklungsstack auf Port 2222 bleibt dabei unangetastet, samt der
dort angelegten Speicherorte.

```powershell
.\tests\run-all.ps1                          # alle Suiten, Teststack
.\tests\run-all.ps1 -Suites test-search      # einzelne Suiten
.\tests\run-all.ps1 -SkipBuild               # ohne Neubau des Images
.\tests\run-all.ps1 -Dev                     # stattdessen auf 2222 - loescht dort die Daten!
```

Am Ende steht eine Zusammenfassung je Suite; der Exitcode ist 1, sobald eine Suite
Fehler meldet.

## Einzeln

Der Teststack laesst sich auch von Hand aufsetzen und einzeln beschicken:

```powershell
docker compose -f docker-compose.test.yml down -v
docker compose -f docker-compose.test.yml up -d --build

.\tests\test-auth.ps1     -BaseUrl http://localhost:2223 -Compose .\docker-compose.test.yml
.\tests\test-admin.ps1    -BaseUrl http://localhost:2223
.\tests\test-storage.ps1  -BaseUrl http://localhost:2223 -Container matfile-test
```

Dasselbe geht gegen den Entwicklungsstack (`docker-compose.dev.yml`, Port 2222,
Container `matfile-dev`) – dort löscht `down -v` allerdings auch die eigenen
Speicherorte, Benutzer und Favoriten.

`test-operations.ps1`, `test-preview.ps1` und `test-search.ps1` arbeiten bewusst in
containerinternen Ordnern (`/storage/optest`, `/storage/pvtest`, `/storage/suchtest`),
damit `sample-data/` aus dem Repo nicht mit Testdateien verschmutzt wird.

Gemeinsame Hilfen stehen in `_helpers.ps1`: Anmeldung, JSON-Aufrufe mit Statuscode und
Fehlerkörper sowie das Anlegen von Speicherorten, Benutzern und Rechtematrizen über `/api`.
Von den Verwaltungsseiten prüfen die Skripte nur, ob sie sich mit dem Recht öffnen und ohne es
mit 403 antworten; bedient werden sie von der Oberflächenprüfung.

## Oberflächenprüfung im Browser

In `tests/ui` liegen drei Prüfungen mit `playwright-core` und dessen eigener Headless-Shell – nie
mit einem installierten Edge oder Chrome. Die CI führt alle bei jedem Push gegen die gebaute
Anwendung aus und hebt die Bilder im Artefakt `testergebnis` auf.

```powershell
cd tests\ui
npm ci
npm run browser      # einmalig: die Headless-Shell holen

node files.mjs --base http://localhost:2223 --storage /storage/sample
node pages.mjs --base http://localhost:2223 --storage /storage/sample --shots .\bilder
node pitfalls.mjs --base http://localhost:2223 --storage /storage/sample
node devices.mjs --base http://localhost:2223 --shots .\bilder
```

| Skript | Prüft |
|---|---|
| `files.mjs` | Bedient den Explorer wie ein Mensch: Speicherort über die Verwaltung anlegen (Verbindungstest, Ordnerauswahl), Ordner und Dateien anlegen, Dateien und ganze Ordner hochladen, Überschreiben mit „für alle“, Ablegen mit der Maus, Umbenennen, Kopieren, Ausschneiden, Packen, Suche im eigenen Tab, Editor samt Schließen direkt nach dem Speichern, Favoriten, Kacheln, Details, Löschen. Arbeitet in einem eigenen Unterordner und räumt ihn wieder weg |
| `pages.mjs` | Jede Seite in vier Größen (PC, schmal, Tablet, Handy; hell und dunkel, Deutsch und Englisch): nichts läuft seitlich über, der Inhalt beginnt oben, das Menü lässt sich als Schublade öffnen, der Browser meldet keinen Fehler. Dazu ein Benutzer ohne Verwaltungsrechte: kein Weg in die Verwaltung, direkte Aufrufe enden mit 403 |
| `pitfalls.mjs` | Stellt Fälle nach, in denen man Daten verlieren oder steckenbleiben könnte: Löschen bei Filter und Wechsel des Speicherorts, alte Zeichenkodierung, Windows-Zeilenenden, große Auswahl herunterladen, angeheftete Tabs, späte Antworten, Ordnerbaum, erzwungener Kennwortwechsel, gesperrter Benutzer |
| `devices.mjs` | Meldet ein Gerät an wie die App auf dem iPhone: Frage nach der Anmeldung, erlauben, ablehnen, abgelaufener Code, Liste, Trennen mit Rückfrage - auf PC, Tablet und Handy |

Alle nehmen `--user` und `--password` (Vorgabe `admin` / `admin`) und enden mit Exitcode 1,
sobald etwas nicht stimmt.

Ohne Browser und ohne Server laufen zwei kleine Prüfungen:

```powershell
node tests/js-check.mjs      # Syntax aller ES-Module
node tests/text-check.mjs    # jeder benutzte Text steht in beiden Sprachen, keiner liegt ungenutzt herum
```

Weicht das Startkennwort ab (z. B. per `MATFILE_ADMIN_PASSWORD` gesetzt), lässt es sich
mit `-SeedPassword <kennwort>` übergeben.

| Skript | Prüft |
|---|---|
| `test-auth.ps1` | Zugriffsschutz, Anmeldung, Kontosperre, erzwungener Kennwortwechsel, Sitzung übersteht Container-Neustart, Abmeldung, Sprachumschaltung und gespeicherte Sprachwahl, `/healthz`, **Rate-Limit für Anmeldeversuche** (429 mit `Retry-After`, Anmeldeseite und übrige Aufrufe bleiben erreichbar – steht am Ende der Suite, weil die Adresse danach eine Minute gebremst ist) |
| `test-admin.ps1` | Verwaltung über die API: Benutzerliste mit Suche/Sortierung/Seiten, Benutzer anlegen/ändern/löschen, doppelter Benutzername, Kennwortpflicht, Rollen anlegen/ändern/löschen samt Rechtekatalog, Schutz von Systemrollen, benutzten Rollen und des eigenen Kontos, Rechteprüfung für Nicht-Administratoren, Verwaltungsseiten mit und ohne Recht, **Kennwortwechsel je Benutzer** (Anmeldung führt zum Wechsel, Kennzeichen fällt danach weg), **Systemeinstellungen** lesen/speichern inkl. Begrenzung der Werte, sofort wirkender Mindestlänge und Sperre ohne `ManageSettings`, **Protokoll** (Seiten, Sortierung neueste zuerst, Filter nach Aktion, Suche, gesperrt ohne `ViewActivityLog` und ohne Anmeldung), Oberfläche auf Deutsch |
| `test-storage.ps1` | Speicherorte anlegen inkl. Pfadprüfungen (relativ, fehlend, Datenverzeichnis, fehlender Name, doppelter Name), Rechtematrix je Rolle inkl. nachträglicher Erweiterung, Listing-API, Sortierung Ordner vor Dateien, ausgeblendete Symlinks nach außen, blockierte Pfadausbrüche, Sichtbarkeit je Rolle, API ohne Anmeldung gesperrt, **Speicherort auf der Containerwurzel `/`** mit unsichtbarem Datenverzeichnis, **Belegung für „Alle Speicherorte"** (`/api/fs/space`: lokaler Speicherort meldet Gesamt und Frei, Rechnung stimmig, unbekannter Speicherort 404, gesperrter Speicherort 404), **nur lesbarer Bind-Mount** (`:ro`: Listing 200, Ordner anlegen und Umbenennen 403 mit `read_only` statt 500) |
| `test-search.ps1` | Suche nach Namen über mehrere Ebenen, Ordner als Treffer, Schreibweise egal, Suche ab einem Unterordner, Inhaltssuche mit Fundstelle als Textzeile, übersprungene Binärdateien, versteckte Dateien nur auf Wunsch, Fortschrittszählung, Abbruch, stückweises Nachladen der Treffer, zu kurze Eingabe, Inhaltssuche ohne Downloadrecht gesperrt, fremde Suche nicht lesbar |

| `test-remote.ps1` | Verbindungstest mit richtigem und falschem Kennwort, Zugangsdaten verschlüsselt gespeichert (Klartext-Suche in der Datenbank), **SFTP, WebDAV, FTP und SMB** jeweils lesen/schreiben/umbenennen/löschen, **Kopieren zwischen lokalem Speicher und Gegenstelle in beide Richtungen**, Pfadausbruch blockiert, Basispfad begrenzt den Zugriff, **Zugriffsrechte über SFTP und FTP** (lesen, setzen, an der Gegenstelle mit `ls -l` geprüft, ungültiger Wert abgelehnt, fehlender Eintrag 404) und die Gegenprobe, dass SMB und WebDAV keine kennen, **SMB ohne feste Freigabe** (Freigaben als Ordner der obersten Ebene, Wechsel hinein, Lesen, Ordner anlegen, Kopie über Freigabegrenzen, und dass sich auf der Freigabenebene nichts anlegen, umbenennen oder löschen lässt), Statusabfrage für die Seitenleiste (erreichbar und Ausfall), **Belegung der Gegenstellen** (SFTP über `statvfs`, WebDAV und FTP melden `supported: false`). Startet die Testserver `sftp`, `webdav`, `ftp` und `smb` über das Compose-Profil `testing`. |
| `test-apps.ps1` | **Schnittstelle für Apps** (`/api/apps/v1`): ein Gerät meldet sich an, wird im Browser erlaubt und macht an jeder Art von Speicherort dasselbe (lokal, SFTP, FTP, SMB, ganzer SMB-Server, WebDAV) - Liste, Bereiche lesen, auf einmal und in Stücken hochladen, umbenennen, löschen; dazu Links aus dem Speicherort hinaus, volle Platte, Ausfall der Gegenstelle, Protokoll mit Gerätename, Abmelden |
| `test-safety.ps1` | **Geht irgendwo eine Datei verloren?** Überschreiben, umbenennen, verschieben, löschen und entpacken an echten Gegenstellen, geprüft auf deren Platte: Ordner werden nie überschrieben, Links selbst gelöscht und nie ihr Ziel, Speicherorte, die ineinander liegen, ein Rohr (`mkfifo`) im Ordner, gleiche Namen in einem Archiv, versteckte SMB-Freigaben |
| `test-preview.ps1` | **Bearbeiten von Textdateien** (speichern, veralteter Stand, nur Textdateien, zu große Dateien schreibgeschützt, Protokolleintrag, Rechte), Vorschautypen im Listing, Bild inline mit Schutzheadern, Video per Range-Anfrage, **HTML und unbekannte Typen nie inline**, Textvorschau inkl. Kürzung großer Dateien, Protokoll zu einem Eintrag, Vorschau ohne Downloadrecht und ohne Anmeldung gesperrt |
| `test-operations.ps1` | **Größengrenze beim Hochladen** (zu große Datei mit 413 abgelehnt, kleinere weiter erlaubt, mehr als angekündigt gestoppt, Grenze wieder aufgehoben), **Zugriffsrechte** auf einem lokalen Ordner (lesen, setzen, gegen `ls -l` geprüft, ohne Schreibrecht nur lesbar, ohne Anmeldung gesperrt), **Datei anlegen** (leer, sofort bearbeitbar, doppelter und ungültiger Name, ohne Schreibrecht gesperrt, Protokolleintrag), Ordner anlegen/umbenennen, Namenskonflikte, Upload in Teilstücken inkl. Fortsetzen bei falschem Offset, Kopieren/Verschieben als Job, Kopie mit neuem Namen, Zielordner im Quellordner, Komprimieren, ZIP-Download, Entpacken, **Zip-Slip blockiert**, Löschen, Rechteprüfung ohne Schreib-/Upload-/Löschrecht, fremde Jobs nicht abbrechbar |
| `test-explorer.ps1` | Explorer als Startseite, eingebettete Übersetzungen, ES-Module, Anzeigeeinstellungen inkl. Normalisierung, **Ordnerbaum standardmäßig aus** und je Benutzer schaltbar, Breite der Seitenleiste auf 180–520 begrenzt, Favoriten anlegen/löschen/nicht doppelt, angeheftete Tabs mit Filterung fremder Roots, Download inkl. Range-Anfrage, Ordner nicht herunterladbar, Pfadausbruch blockiert, Download ohne Recht gesperrt, Zustand je Benutzer getrennt |

Der Teststack hängt `sample-data` zweimal ein: unter `/storage/sample` beschreibbar und unter
`/storage/readonly` mit `:ro`. So lässt sich prüfen, was ein Schreibversuch auf einem nur
lesbaren Bind-Mount liefert - der Fall, den ein NAS-Benutzer mit `:ro` in der Compose-Datei baut.

`test-storage.ps1` legt über `docker exec` Testdaten unter `/storage/internal` im Container an
(inklusive eines Symlinks nach `/etc`, um die Pfadprüfung zu testen).

Jedes Skript gibt pro Prüfung `OK`/`FAIL` aus und beendet sich mit Exitcode 1,
sobald eine Prüfung fehlschlägt. Welchen Container es anspricht, steht in `-Container`;
`test-remote.ps1`, `test-apps.ps1` und `test-safety.ps1` benennen die Gegenstellen über `-RemotePrefix` (`matfile-test` im Teststack).
