# JoniBox Manager – Überarbeitung der UI & Album-zentrierte Audio-Suche

> **Branch:** `feature/dl-source`  
> **Ziel-Komponente:** `jonibox_manager` (Windows Desktop Companion App)  
> **Status:** Umgesetzt auf Branch `feature/dl-source`  
> **Bezug:** [PROJECT.md](../PROJECT.md#L1394) (Milestone 17)

---

## 1. Ausgangslage & Zielsetzung

### 1.1 Offline-First als oberstes Prinzip
Die JoniBox steht im Kinderzimmer und soll zuverlässig funktionieren – auch wenn das WLAN im Kinderzimmer schwächelt, der Router neu startet oder die Box unterwegs (Auto/Urlaub) genutzt wird.  
Deshalb bleibt die bestehende lokale Paket-Architektur auf dem Raspberry Pi **zu 100 % unverändert**:

- Alle Audioinhalte (Musik, Hörspiele, Hörbücher) werden im `JoniBox Manager` auf dem PC heruntergeladen bzw. vorbereitet und als fertige Ordner (`*.mp3` / `*.m4a` + `cover.jpg` ≥ 500×500 + `album.json` + ReplayGain-2.0-Tags) per SMB oder REST-API auf den Pi übertragen.
- Einzige Ausnahme bleibt **Webradio** (explizit als Online-Live-Stream-Kachel gekennzeichnet).

### 1.2 Warum Spotify / `spotdl` entfernt wird
Die bisherige Spotify-Integration in `jonibox_manager/spotify_importer.py` basiert auf `spotdl` und sorgt aus strukturellen Gründen für viele frustrierende Fehlschläge:

1. **Quellen-Mismatch (Blindes Cross-Catalog-Matching):** `spotdl` lädt *nichts* von Spotify herunter. Es liest nur Spotify-Metadaten (Titel/Trackliste/Cover) und sucht anschließend automatisiert per Textsuche auf YouTube Music / YouTube nach passenden Audio-Streams.
2. **Hohe Ausfallrate bei Hörbüchern & deutschen Hörspielen:** Verlags-Hörspiele (*Die drei ???*, *TKKG*, *Bibi & Tina*, etc.) existieren auf YouTube Music oft gar nicht oder unter generischen Kapitelnamen (*„Kapitel 01“*, *„Teil 1“*), sodass `spotdl` falsch matcht oder leer ausgeht.
3. **Versteckte Nicht-Verfügbarkeit:** Beim Laden der Spotify-Vorschau erscheinen alle Tracks vermeintlich verfügbar – erst beim eigentlichen Download scheitern Titel einzeln oder komplett.
4. **API-Limits & Ballast-Dependencies:** Spotify-API-Rate-Limits, instabile Token-Helfer und unnötige Build-Abhängigkeiten (`spotdl`, `SpotipyFree`, `spotapi`, `syncedlyrics`, `pykakasi`) blähen sowohl den Code als auch `dist/JoniBoxManager.exe` unnötig auf.

**Konsequenz:** Spotify/`spotdl` wird als Download-Ursprung vollständig entfernt. Ein eigener Streaming-Client (`librespot`) auf dem Pi wird bewusst *nicht* eingeführt, um die Offline-Zuverlässigkeit nicht zu gefährden.

### 1.3 Drei Leitprinzipien für die Neugestaltung

1. **Quelle = Download-Ursprung (*What you see is what you get*):**  
   Wir durchsuchen ausschließlich Kataloge, die das Audio auch direkt selbst ausliefern. Tracks, die dort bereits als nicht abspielbar markiert sind (z. B. `isAvailable == False` in YouTube Music), werden schon *vor* dem Download in der Detailansicht sichtbar markiert und automatisch abgewählt.
2. **Album- & Sammlungs-Zentriert statt Einzelsong-Suche:**  
   Suchtreffer sind immer **zusammenhängende Alben, Hörspiel-Serien, Hörbücher oder kuratierte Sammlungen**.  
   *Referenz-Flow:* Eine Suche nach `„Sabaton“` liefert direkt Album-Karten wie **„Legends“**, **„The War to End All Wars“**, **„Carolus Rex“** usw. (inkl. optionalem Künstler-Banner *„👤 Sabaton – Alle Alben anzeigen →“* für den Diskografie-Drill-Down), sodass man sich ein Album niemals aus Einzeltiteln zusammenklicken muss.
3. **Saubere UI-Trennung:**  
   Der bisherige 1.930-Zeilen-Monolith `jonibox_manager/ui/views/spotify_importer_view.py` mischt Eingabe, Vorschau, Kachel-Zuweisung, Offline-Vorrat und Pi-Bibliothek in einer einzigen riesigen Scroll-Ansicht. Künftig werden **Entdecken & Importieren** und **Bibliothek & Vorrat verwalten** in zwei übersichtliche Haupt-Tabs getrennt.

---

## 2. Quellen-Katalog & Bewertungsmatrix

### 2.1 Übersicht aller offline-fähigen Quellen

| Quelle | Inhalte / Stärke | Such-Ebene | Download-Weg | Verfügbarkeit | Auto-Hörbuch | Phase |
|---|---|---|---|---|---|---|
| **YouTube Music** (`ytmusicapi` + `yt-dlp`) | Musik-Alben (z. B. *Sabaton – Legends*), Kinderlieder, kommerzielle Hörbücher/Hörspiele soweit auf YTM vorhanden | Alben (Standard), Künstler-Diskografie, Community-Playlists | `yt-dlp` direkt per `videoId` → `.mp3` via `ffmpeg` | Sehr hoch; `isAvailable`-Flag vor Download prüfbar | `False` (Musik) / manuell | Phase 2 |
| **ARD Audiothek** (öffentliche GraphQL-/JSON-API) | Deutsche Kinderhörspiele, Wissens-Reihen, Märchen (*WDR Maus*, *KiRaKa*, *Kakadu*, *Ohrenbär*, *Checker Tobi*, BR/NDR/SWR) | Zusammenhängende `ProgramSets` (Staffeln/Reihen) + kuratierte Kinder-Kategorien | Direkter HTTP-MP3-Download (ohne `yt-dlp`, ohne Bot-Check) | **100 %**, legal, werbefrei, sehr schnell | `True` (Standard) | Phase 2 |
| **Podcasts & RSS** (Apple iTunes Search API + RSS XML) | Deutsche Kinder- & Wissens-Podcasts (*GEOlino*, *GEOmini*, *Betthupferl*, *Mira und das fliegende Haus*, *Was ist Was*) | Podcast-Shows (öffnen liefert Episodenliste aus dem RSS-Feed) | Direkter HTTP-MP3/M4A-Download der Enclosure-URLs | **100 %** (bei aktiven Feeds) | `True` (Standard) | Phase 4 |
| **LibriVox / Internet Archive** (`librivox.org` API) | Gemeinfreie klassische Hörbücher & Märchen auf Deutsch (Grimm, Andersen, Jules Verne, Karl May) | Komplette Hörbücher (mit Kapitel-MP3s) | Direkter HTTP-MP3-Download (Kapitel-ZIP/Einzel-MP3s) | **100 %**, gemeinfrei | `True` (Standard) | Phase 4 |
| **Universeller Link-Import** (`🔗 Link`) | YT-Music-Album/Playlist-URL, YouTube-Playlist, langes YouTube-Hörbuchvideo, Podcast-RSS-URL, Bandcamp-Album, SoundCloud-Set | Direktes Laden der verlinkten Sammlung | `yt-dlp` (inkl. automatischem **Kapitel-Split** bei langen Einzelvideos) oder RSS-HTTP | Hoch (abhängig vom Link) | Auto-Heuristik / manuell | Phase 4 |
| **Lokaler Ordner** (`📁 Lokal` – erweitert) | Eigene MP3-/M4A-/M4B-/FLAC-/OGG-Ordner, gerippte Bücherei-CDs, gekaufte Hörbücher | Lokale Verzeichniswahl | Lokales Kopieren + optionaler **M4B-Kapitel-Split** & Cover-/Metadaten-Lookup | **100 %** | Aus `album.json` / manuell | Phase 1 / 4 |
| **Webradio** (`📻 Webradio` – erhalten) | Live-Streams (*MausLive*, *Radio TEDDY*, *TOGGO Radio*, `radio-browser.info`) | Kuratierte Presets & Sendersuche | Kein Audio-Download (Live-Stream-`album.json`) | Online-Kachel (WLAN nötig) | `False` | Phase 3 |

### 2.2 Detail-Spezifikation der Quellen

#### A. YouTube Music (`ytmusicapi` + `yt-dlp`) – Primäre Musikquelle
- **Warum das das Spotify-Problem löst:** Es wird direkt im YouTube-Music-Katalog gesucht (`YTMusic(language="de", location="DE")`, ohne Login/API-Key). Wenn ein Album gefunden wird, besitzt jeder Track bereits eine eindeutige `videoId` in genau derselben Quelle.
- **Album-zentrierte Suche:**
  - Standardsuchfilter: `search(query, filter="albums")`.
  - Parallel oder per Filter-Chip `👤 Künstler`: `search(query, filter="artists")` → ermöglicht den Klick auf ein Künstler-Banner (z. B. *„👤 Sabaton – Alle Alben anzeigen →“*), das `get_artist(channelId)` / `get_artist_albums(...)` lädt und ausschließlich Alben (optional umschaltbar inkl. Singles/EPs) anzeigt.
  - Zusätzlich Filter-Chip `📋 Playlists` (`filter="community_playlists"`) für thematische Sammlungen/Hörbuch-Playlists.
- **Album-Detail & Vorab-Verfügbarkeitsprüfung:**
  - `get_album(browseId)` liefert Titel, Interpret, Jahr, quadratisches hochauflösendes Cover-Thumbnail, vollständige Trackliste inkl. `duration_seconds`, `videoId` und `isAvailable`.
  - Tracks mit `isAvailable == False` oder fehlender `videoId` werden in der UI als `⚠️ Nicht verfügbar` markiert und automatisch abgewählt, statt später beim Download zu überraschen.
- **Download:**
  - `yt-dlp` lädt gezielt die ausgewählten `https://music.youtube.com/watch?v=<videoId>`-URLs herunter (kein Such-Rate-Spiel durch `spotdl`), konvertiert mit dem gebündelten `ffmpeg` zu MP3 und nutzt `deno` als JS-Runtime weiter.

#### B. ARD Audiothek – Primäre Quelle für Kinderhörspiele & Wissen
- **Warum unverzichtbar für eine Kinder-Audio-Box:** Riesiger, hochwertiger, werbefreier deutschsprachiger Katalog öffentlich-rechtlicher Kinderinhalte (WDR Maus, KiRaKa, Deutschlandfunk Kultur Kakadu, rbb Ohrenbär, NDR Mikado, BR/SWR Hörspiele).
- **API & Datenmodell:**
  - Öffentliche ARD-Audiothek-API (GraphQL-/JSON-Endpunkte ohne Login), Suche nach `programSets` (zusammenhängende Hörspiel-Reihen, mehrteilige Bücher, Staffeln) sowie kuratierte Kinder-Einstiege (z. B. *Kinderhörspiele*, *Wissen für Kinder*, *Gute Nacht*).
  - Jeder Treffer öffnet eine zusammenhängende Episoden-/Teile-Liste mit direkter MP3-URL, Dauer, Episodennummer und Quadrat-Cover.
- **Vorteile:** Direkter HTTP-Download ohne `yt-dlp` oder YouTube-Bot-Prüfungen; extrem schnell, 100 % verlässlich, automatisch `audiobook=True`.

#### C. Podcasts & RSS-Feeds (iTunes Search + RSS)
- **Suche:** Kostenlose Apple iTunes Search API ohne API-Key (`https://itunes.apple.com/search?media=podcast&country=DE&entity=podcast&term=...`).
- **Detail-Ansicht:** Lädt den `feedUrl` (RSS/Atom XML) mit `xml.etree.ElementTree`, extrahiert Show-Cover, Beschreibung und alle Audio-Enclosures (`.mp3`/`.m4a`) inkl. Dauer (`itunes:duration`).
- **UX-Helfer für lange Feeds:** Podcasts haben oft 100+ Folgen. In der Album-Detailansicht stehen praktische Schnell-Aktionen bereit: `☑ Neueste 10`, `☑ Alle`, `☐ Keine` sowie Sortierung (`Neueste zuerst` / `Älteste zuerst` für fortlaufende Hörspiel-Serien).

#### D. Freie Hörbücher (LibriVox / Internet Archive)
- **Suche:** Öffentliche LibriVox-JSON-API (`https://librivox.org/api/feed/audiobooks/?title=...&format=json`, gefiltert auf `language=German` bzw. optional alle Sprachen).
- **Detail-Ansicht:** Liefert komplette gemeinfreie Bücher kapitelweise als direkte MP3-URLs (inkl. Vorleser, Gesamtdauer, Cover über Internet Archive). Ideal für Märchen, Sagen und Jugendklassiker.

#### E. Universeller Link-Import (`🔗 Link`)
Für Fälle, in denen man bereits einen konkreten Link aus dem Browser kopiert hat:
- **Unterstützte URLs:**
  - YouTube Music Album/Playlist (`music.youtube.com/playlist?list=...`, `music.youtube.com/browse/MPREb_...`)
  - YouTube Playlist (`youtube.com/playlist?list=...`)
  - Einzelnes langes YouTube-Video / Hörbuch (`youtube.com/watch?v=...`, `youtu.be/...`) → **Automatische Kapitel-Erkennung (`yt-dlp` `chapters`)**: Enthält das Video Zeitstempel-Kapitel, wird ein Hinweis-Banner angezeigt (*„📖 14 Kapitel im Video erkannt – automatisch in einzelne Tracks aufteilen“*), und `ffmpeg` schneidet die heruntergeladene Audiodatei verlustarm bzw. sauber in `01 - Kapitel 1.mp3`, `02 - Kapitel 2.mp3`, …
  - Direkte Podcast-RSS-URL (`https://.../feed.xml` / `.rss`)
  - Bandcamp-Alben (`*.bandcamp.com/album/...`) & SoundCloud-Sets (`soundcloud.com/.../sets/...`) via `yt-dlp` (soweit unverschlüsselt abrufbar).

#### F. Lokaler Ordner (`📁 Lokal` – aufgewertet)
- Bestehender Ordner-Import für gerippte CDs und eigene MP3/M4A/FLAC/OGG-Dateien bleibt komplett erhalten.
- **Neue Komfort-Upgrades:**
  1. **`.m4b`-Hörbuch-Unterstützung:** Erkennt `.m4b`-Dateien mit eingebetteten Kapiteln via `ffprobe -show_chapters` und bietet automatisches Aufteilen in einzelne `.mp3`-Tracks via `ffmpeg` (damit die JoniBox-Titelliste und der Hörbuch-Fortschritt kapitelgenau funktionieren).
  2. **Optionaler Button `🔍 Cover & Metadaten ergänzen`:** Sucht per Albumtitel/Interpret nach hochauflösenden Covern (iTunes Search / MusicBrainz Cover Art Archive), wenn ein lokaler CD-Rip kein `cover.jpg` mitbringt.

#### G. Webradio (`📻 Webradio` – sauber integriert)
- Curated Kids Presets (*Die Maus zum Hören*, *Radio TEDDY*, *TOGGO Radio*, *NDR Mikado*), `radio-browser.info`-Suche, Stream-Tester (`▶ Testen`) und Multi-Sender-Builder bleiben funktional unverändert, erhalten aber ihren eigenen klaren Platz als Online-Kachel-Typ.

#### H. Bewusst ausgeschlossene Quellen
- **Spotify / `spotdl`:** Entfernt (Cross-Catalog-Mismatch, unzuverlässige Downloads).
- **DRM-geschützte Dienste (Audible, Spotify-Cache, Apple Music, Deezer-Ripper):** Werden bewusst *nicht* unterstützt (Kopierschutz-Umgehung, Account-Risiko, Wartungsbruch).

---

## 3. UI-Überarbeitung des `JoniBox Manager`

Das bestehende Dark-Mode-Farbschema aus `jonibox_manager/ui/theme.py` (`BG_PRIMARY="#12151C"`, `BG_CARD="#1B202B"`, `BG_CARD_INNER="#232A38"`, `ACCENT_PRIMARY="#2B7DE9"`, `STATUS_SUCCESS`, `STATUS_WARNING`, `STATUS_DANGER`, `STATUS_INFO`) sowie die Fenstergröße (`1120×800`, minimal `780×480`) bleiben die visuelle Basis.

### 3.1 Neue Top-Navigation (5 Tabs)

In `jonibox_manager/ui/app.py` wird die obere Navigationsleiste von 4 auf **5 klar getrennte Tabs** erweitert:

```text
┌──────────────────────────────────────────────────────────────────────────────────────────┐
│ [🔗 Verbindungsleiste: jonibox.local:8080 | ● Verbunden | Auto-Suche | Verbinden]        │
├──────────────────────────────────────────────────────────────────────────────────────────┤
│ [📊 Dashboard]  [🔍 Entdecken & Import]  [📚 Bibliothek]  [⏰ Wecker]  [⚙️ Einstellungen]  │
└──────────────────────────────────────────────────────────────────────────────────────────┘
```

- **`🔍 Entdecken & Import`** (ersetzt das bisherige `🎵 Alben-Upload` im Import-Fokus): Ausschließlich für Suchen, Stöbern, Vorschau/Track-Auswahl, Kachel-Zuweisung und Download/Staging.
- **`📚 Bibliothek`** (neu aus der überladenen Importer-Ansicht herausgelöst): Verwaltung aller bereits auf der JoniBox installierten Alben sowie des lokalen PC-Offline-Vorrats (`prepared_albums`).

---

### 3.2 Tab `🔍 Entdecken & Import` – Zweistufiger Workflow

Statt alles auf eine lange Seite zu quetschen, arbeitet der Tab mit einem klaren **2-Stufen-Flow**:
- **Stufe 1: Stöbern & Suchen** (Alben-Ergebnis-Grid / Quellen-Auswahl)
- **Stufe 2: Album-Detail & Import** (Cover, Titel/Interpret, Trackliste mit Verfügbarkeit, NFC-Kachel, Transfer)

Ein Klick auf eine Album-Karte wechselt in Stufe 2; der **`← Zurück zu „Sabaton“ (8 Alben)`**-Button springt exakt zur vorherigen Trefferliste inkl. Scrollposition zurück.

#### Wireframe Stufe 1: Musik-Suche (`"Sabaton"`)

```text
┌──────────────────────────────────────────────────────────────────────────────────────────┐
│ Quelle:  (🎵 Musik & Alben)  (🎧 Hörspiele & Wissen)  (🔗 Link)  (📁 Lokal)  (📻 Radio)  │
├──────────────────────────────────────────────────────────────────────────────────────────┤
│ ┌─────────────────────────────────────────────────────────────────┐ ┌──────────────────┐ │
│ │ 🔍 Sabaton                                                  [✖] │ │ 🔍 Suchen        │ │
│ └─────────────────────────────────────────────────────────────────┘ └──────────────────┘ │
│ Filter: [● 💿 Alben]  [👤 Künstler]  [📋 Playlists]                                      │
├──────────────────────────────────────────────────────────────────────────────────────────┤
│ ┌──────────────────────────────────────────────────────────────────────────────────────┐ │
│ │ 👤 Künstler gefunden: Sabaton  •  Heavy Metal / Power Metal   [Alle Alben anzeigen →]│ │
│ └──────────────────────────────────────────────────────────────────────────────────────┘ │
│                                                                                          │
│ Suchtreffer (12 Alben):                                                                  │
│ ┌─────────────────────────────────────────┐  ┌─────────────────────────────────────────┐ │
│ │ ┌──────┐  Legends                       │  │ ┌──────┐  The War to End All Wars       │ │
│ │ │      │  Sabaton                       │  │ │      │  Sabaton                       │ │
│ │ │Cover │  Album • 2025 • 11 Titel       │  │ │Cover │  Album • 2022 • 11 Titel       │ │
│ │ └──────┘  [YT Music]        [Öffnen →]  │  │ └──────┘  [YT Music]        [Öffnen →]  │ │
│ └─────────────────────────────────────────┘  └─────────────────────────────────────────┘ │
│ ┌─────────────────────────────────────────┐  ┌─────────────────────────────────────────┐ │
│ │ ┌──────┐  The Great War                 │  │ ┌──────┐  Carolus Rex (English Version) │ │
│ │ │      │  Sabaton                       │  │ │      │  Sabaton                       │ │
│ │ │Cover │  Album • 2019 • 11 Titel       │  │ │Cover │  Album • 2012 • 12 Titel       │ │
│ │ └──────┘  [YT Music]        [Öffnen →]  │  │ └──────┘  [YT Music]        [Öffnen →]  │ │
│ └─────────────────────────────────────────┘  └─────────────────────────────────────────┘ │
└──────────────────────────────────────────────────────────────────────────────────────────┘
```

**Details zur Ergebnis-Darstellung:**
- **Responsive Grid:** Bei Fensterbreite `>= 980 px` zweispaltig, darunter (`780–979 px`) automatisch einspaltig – kein horizontales Abschneiden.
- **Album-Karte (`AlbumCard`):** Zeigt asynchron geladenes `76×76`-Cover (mit In-Memory-LRU-Cache und Fallback-Platzhalter), fett gedruckten Albumtitel, Interpret, Metazeile (`Typ • Jahr • Track-/Folgenanzahl`), farbiges Quellen-Badge (`YT Music`, `ARD Audiothek`, `Podcast`, `LibriVox`) und den Button `Öffnen →` (gesamte Karte klickbar).
- **Künstler-Drill-Down:** Über das optionale Künstler-Banner oder den Filter-Chip `👤 Künstler` öffnet sich eine kompakte Künstler-Diskografie, die ebenfalls wieder nur **Alben** listet (optional mit Checkbox *„Singles & EPs einblenden“*, Standard: aus, damit Live-/Promo-Singles die Trefferliste nicht überfluten).

#### Modus `🎧 Hörspiele & Wissen` (Stufe 1 – Empty-State & Suche)
- Suchleiste durchsucht **ARD Audiothek**, **Podcasts (iTunes DE)** und **LibriVox** parallel (oder gezielt über Filter-Chips: `[● Alle] [ARD Audiothek] [Podcasts] [Freie Hörbücher]`).
- **Kuratierter Einstieg (ohne Suchbegriff):** Bevor man etwas eintippt, erscheinen Schnell-Buttons wie `🐭 WDR Maus & Wissen`, `🎭 Kinderhörspiele (ARD)`, `🌙 Gute-Nacht-Geschichten`, `📖 Märchen & Klassiker (LibriVox)`, sodass Eltern auch ohne konkrete Idee direkt passende Reihen durchstöbern können.

#### Wireframe Stufe 2: Album-Detail & Import (`Sabaton – Legends`)

```text
┌──────────────────────────────────────────────────────────────────────────────────────────┐
│ [← Zurück zu „Sabaton“ (12 Alben)]                           Quelle: [YT Music • Album]  │
├──────────────────────────────────────────────────────────────────────────────────────────┤
│ ┌────────────┐  Album-Titel:  [ Legends                                                ] │
│ │            │  Interpret:    [ Sabaton                                                ] │
│ │   160×160  │  [○] 📖 Als Hörbuch markieren (Hörfortschritt speichern)                  │
│ │   Cover    │  ✓ Album • 11 Titel (10 verfügbar, 1 nicht verfügbar) • Dauer: 44:18      │
│ └────────────┘  [🖼 Eigenes Cover wählen]                                                │
├──────────────────────────────────────────────────────────────────────────────────────────┤
│ Titelliste (10 von 11 Titeln ausgewählt)      [☑ Alle]  [☐ Auswahl aufheben]             │
│ ┌──────────────────────────────────────────────────────────────────────────────────────┐ │
│ │ [☑] 01. Templars                      Sabaton • 04:55                  [✓ Bereit]    │ │
│ │ [☑] 02. Hordes of Khan                Sabaton • 03:43                  [✓ Bereit]    │ │
│ │ [ ] 03. Beispiel (Gesperrter Track)   Sabaton • 04:10          [⚠️ Nicht verfügbar]   │ │
│ │ [☑] 04. Maid of Steel                 Sabaton • 03:17   (Live:) [⏳ Lade Audio 70%]  │ │
│ └──────────────────────────────────────────────────────────────────────────────────────┘ │
│ (Bei Teilfehlern nach Download: [↻ Fehlgeschlagene Titel erneut versuchen])              │
├──────────────────────────────────────────────────────────────────────────────────────────┤
│ Kachel-UID (optional): [                         ] [⚡ Letzte Kachel von Box übernehmen] │
│ Übertragung: [Automatisch (SMB / REST-API) ▾]   SMB: [\\jonibox\Musik                 ]  │
│ [🚀 Herunterladen & auf JoniBox übertragen]  [💾 Lokal vorbereiten]     [✖ Abbrechen]   │
│ ████████████████████░░░░░░░░  68%   Lade Titel 7 von 10 …                                │
└──────────────────────────────────────────────────────────────────────────────────────────┘
```

**Sonder-Bedienelemente in Stufe 2 (kontextabhängig, nur sichtbar wenn relevant):**
- **Podcasts / lange Reihen:** Toolbar erweitert sich um `[☑ Neueste 10]` und Sortier-Toggle `[↓ Neueste zuerst / ↑ Älteste zuerst]`.
- **YouTube-Einzelvideo / `.m4b` mit Kapiteln:** Sichtbares Info-Banner über der Titelliste: *„📖 14 Kapitel erkannt – wird beim Import automatisch in 14 durchnummerierte MP3-Tracks geteilt“* (mit Toggle, falls nicht gewünscht).
- **Wiederholung bei Teilfehlern:** Scheitern z. B. 1 von 11 Titeln wegen temporärem Netzwerkfehler, bleibt der Rest erhalten und ein Button `↻ Fehlgeschlagene erneut versuchen` lädt nur die fehlenden Titel nach.

#### Modi `🔗 Link`, `📁 Lokal` und `📻 Webradio`
- **`🔗 Link`:** URL-Eingabefeld + `🔍 Link prüfen` → lädt bei Erfolg automatisch in exakt dieselbe **Stufe 2 (Album-Detail & Import)** wie eine Suchkarte.
- **`📁 Lokal`:** Ordner-Wahl + `🔍 Einlesen` → öffnet direkt **Stufe 2** (inkl. optionalem `🔍 Cover & Metadaten ergänzen`-Button und `.m4b`-Kapitelerkennung).
- **`📻 Webradio`:** Behält das spezialisierte Radio-Panel (Presets, `radio-browser.info`, Stream-URL + `▶ Testen`, Multi-Sender-Liste) im gewohnten kompakten Layout ohne Tracklist-Ballast.

---

### 3.3 Tab `📚 Bibliothek` – Entkoppelte Verwaltungsansicht

Aus dem heutigen `SpotifyImporterView` werden die beiden unteren Karten in einen eigenen aufgeräumten Tab verschoben:

```text
┌──────────────────────────────────────────────────────────────────────────────────────────┐
│ Unteransicht:  (📦 Auf der JoniBox (24))   (💾 Offline-Vorrat auf diesem PC (3))        │
├──────────────────────────────────────────────────────────────────────────────────────────┤
│ ┌───────────────────────────────────────────────────────┐ ┌────────────────────────────┐ │
│ │ 🔍 Bibliothek durchsuchen (Titel, Interpret, UID)…    │ │ Filter: [Alle            ▾]│ │
│ └───────────────────────────────────────────────────────┘ └────────────────────────────┘ │
│ ┌──────────────────────────────────────────────────────────────────────────────────────┐ │
│ │ ┌────┐  Die drei ??? – und der Super-Papagei                     Kachel: 0412894512  │ │
│ │ │56px│  Heikedine Körting • 📖 Hörbuch • 40 Titel • Pos: 12:34  [✏️ Bearb.] [🗑️]     │ │
│ │ └────┘                                                                               │ │
│ │ ┌────┐  Sabaton – Legends                                        ⚠️ Keine Kachel     │ │
│ │ │56px│  Sabaton • 🎵 Album • 10 Titel                           [✏️ Bearb.] [🗑️]     │ │
│ └──────────────────────────────────────────────────────────────────────────────────────┘ │
└──────────────────────────────────────────────────────────────────────────────────────────┘
```

- **Sub-Tab `📦 Auf der JoniBox`:** Suchfeld, Filter (`Alle`, `⚠️ Ohne Kachel`, `🎵 Alben`, `📖 Hörbücher`, `📻 Radio`), lazy geladene Cover-Thumbnails (`56×56`) über `GET /api/library/{id}/cover`, sowie `✏️ Bearbeiten` (`LibraryEditorDialog`) und `🗑️ Löschen`.
- **Sub-Tab `💾 Offline-Vorrat auf diesem PC`:** Zeigt lokal vorbereitete Alben aus `%LOCALAPPDATA%\JoniBoxManager\prepared_albums` mit `🚀 Auf Box übertragen`, `✏️ In Entdecken-Editor laden`, `🗑️ Löschen` sowie einem optionalen `🚀 Alle zugeordneten auf Box übertragen`-Sammelbutton.

### 3.4 UX-Schutzmechanismen & Edge-Cases
- **Race-Condition-Schutz bei schneller Suche:** Jede neue Suche bricht laufende vorherige Such-Requests logisch per `search_generation_id` ab bzw. verwirft veraltete Antworten vor dem UI-Update.
- **Asynchrones Cover-Loading mit Cache:** Album-Karten rendern sofort mit Text & Platzhalter; Cover werden in einem kleinen `ThreadPoolExecutor(max_workers=4)` nachgeladen und im Arbeitsspeicher gecacht (beim Schließen/Wechseln der Ergebnisse sauber verworfen, ohne Tkinter-Thread-Fehler).
- **Klare Leer- & Fehlerzustände:** Keine Treffer → hilfreicher Hinweis (*„Keine Alben gefunden – ggf. unter ‚Hörspiele & Wissen‘ oder ‚Link‘ prüfen“*); fehlgeschlagene Quelle in kombinierter Suche → Teil-Ergebnisse der anderen Quellen werden trotzdem angezeigt plus dezenter Warnhinweis.

---

## 4. Technische Architektur & Datenmodelle

### 4.1 Vorgeschlagene Modulstruktur

```text
jonibox_manager/
├── media/                          # NEU: Modulares Quellen-, Such- & Download-Subsystem
│   ├── __init__.py
│   ├── models.py                   # Einheitliche Such-, Detail-, Track- & Progress-Modelle
│   ├── base.py                     # Abstrakte MediaProvider-Basisklasse & Capabilities
│   ├── registry.py                 # Provider-Registry, parallele Suche, URL-Dispatcher
│   ├── ytmusic_provider.py         # YouTube Music (Alben, Künstler-Diskografie, Playlists)
│   ├── youtube_url_provider.py     # YouTube/Bandcamp/SoundCloud-URLs + Kapitel-Erkennung
│   ├── ard_provider.py             # ARD Audiothek (GraphQL/JSON API + Kinder-Kategorien)
│   ├── podcast_provider.py         # iTunes Search DE + RSS/Atom-Feed-Parser
│   ├── librivox_provider.py        # LibriVox JSON API (gemeinfreie Hörbücher)
│   ├── local_provider.py           # Lokaler Ordner-Scanner + M4B-Kapitel + Cover-Lookup
│   ├── downloader.py               # Direkter HTTP-Downloader + yt-dlp-Runner + ffmpeg-Split
│   └── packager.py                 # album.json, cover.jpg, ReplayGain 2.0, SMB/REST-Deploy
├── ui/
│   ├── app.py                      # 5-Tab-Navigation & Controller-Verkabelung
│   ├── views/
│   │   ├── media_discovery_view.py # NEU: Tab „🔍 Entdecken & Import“ (Stufe 1 + Stufe 2)
│   │   ├── library_manager_view.py # NEU: Tab „📚 Bibliothek“ (Pi-Bibliothek + Vorrat)
│   │   └── ...                     # Bestehende Dashboard-, Stats-, Alarms-, Settings-Views
│   └── widgets/
│       ├── album_card.py           # NEU: Wiederverwendbare Album-Suchergebnis-Karte
│       ├── track_list_editor.py    # NEU: Extrahierte Trackliste mit Verfügbarkeit & Retry
│       └── radio_builder_panel.py  # NEU: Ausgelagertes Webradio-Panel
├── radio_browser.py                # Bestehend (unverändert weiterverwendet)
├── audio_normalizer.py             # Bestehend (ReplayGain 2.0)
├── models.py                       # Bestehende Telemetrie- & Re-Export-Modelle
└── spotify_importer.py             # Übergangs-Fassade / schrittweise Ablösung nach Phase 3
```

### 4.2 Kern-Datenmodelle (`jonibox_manager/media/models.py`)

```python
from dataclasses import dataclass, field
from typing import Optional

@dataclass
class AlbumSearchResult:
    """Einheitlicher Album-/Sammlungs-Treffer für das Such-Grid."""
    provider_id: str          # "ytmusic" | "ard" | "podcast" | "librivox"
    item_id: str              # browseId, programSetId, feedUrl, librivox_id
    source_url: str           # Kanonische URL oder Provider-URI
    title: str
    artist: str
    item_type: str = "album"  # "album" | "audiobook" | "series" | "podcast" | "playlist"
    year: Optional[str] = None
    track_count: Optional[int] = None
    cover_url: Optional[str] = None
    audiobook_default: bool = False
    badge_label: str = ""     # z. B. "YT Music", "ARD Audiothek", "Podcast"
    extra: dict = field(default_factory=dict)

@dataclass
class ArtistSearchResult:
    """Optionales Künstler-Banner für direkten Diskografie-Drill-Down."""
    provider_id: str
    artist_id: str            # z. B. YT Music channelId / browseId
    name: str
    subtitle: str = ""
    thumbnail_url: Optional[str] = None

@dataclass
class TrackItem:
    """Einzelner Track bzw. einzelnes Kapitel innerhalb eines AlbumDetail."""
    track_number: int
    title: str
    artist: str = ""
    duration_seconds: int = 0
    download_ref: str = ""    # videoId, direkte MP3-URL, lokaler Pfad oder Kapitel-Timestamp
    is_available: bool = True
    availability_reason: str = ""
    chapter_start_sec: Optional[float] = None
    chapter_end_sec: Optional[float] = None

@dataclass
class AlbumDetail:
    """Vollständige Detailansicht für Stufe 2 (Download & Paketierung)."""
    provider_id: str
    item_id: str
    source_url: str
    title: str
    artist: str
    item_type: str = "album"
    year: Optional[str] = None
    cover_url: Optional[str] = None
    cover_image_bytes: Optional[bytes] = field(default=None, repr=False)
    tracks: list[TrackItem] = field(default_factory=list)
    audiobook_default: bool = False
    supports_chapter_split: bool = False
    tag_id: str = ""
```

### 4.3 Provider-Schnittstelle (`jonibox_manager/media/base.py`)

```python
from abc import ABC, abstractmethod

class MediaProvider(ABC):
    provider_id: str
    display_name: str
    category: str             # "music" | "audiobook" | "link" | "local"
    supports_artist_drilldown: bool = False

    @abstractmethod
    def search_albums(
        self,
        query: str,
        limit: int = 20,
        search_type: str = "album",
    ) -> tuple[list[AlbumSearchResult], list[ArtistSearchResult]]:
        """Sucht zusammenhängende Alben/Reihen (und optional passende Künstler)."""

    def get_artist_albums(
        self,
        artist_id: str,
        include_singles: bool = False,
    ) -> list[AlbumSearchResult]:
        """Liefert die Alben-Diskografie eines Künstlers (optional pro Provider)."""
        return []

    @abstractmethod
    def get_album_detail(self, item_id_or_url: str) -> AlbumDetail:
        """Lädt vollständige Metadaten, Cover-URL und Trackliste inkl. Verfügbarkeit."""
```

### 4.4 Vereinheitlichte Download- & Paketierungs-Pipeline

1. **Direkter HTTP-Downloader** *(ARD Audiothek, Podcasts, LibriVox)*:
   - Streamt Audio-Dateien (`requests`, Chunk-Write in `*.part` + atomares `os.replace`) mit Live-Byte-Fortschritt und `cancel_event`-Unterstützung.
   - Schreibt fehlende ID3-/MP4-Tags (`album`, `artist`, `title`, `tracknumber`) und eingebettetes Cover direkt per `mutagen` (damit Tracks auch beim direkten Kopieren sauber getaggt sind).
2. **`yt-dlp`-Downloader** *(YouTube Music, YouTube-Playlists/Videos, Bandcamp/SoundCloud)*:
   - Lädt ausschließlich per konkreter `videoId` / Track-URL aus `TrackItem.download_ref` (kein blindes Titel-Matching).
   - Nutzt den vorhandenen `ffmpeg`-Resolver und `deno`-Resolver; unterstützt gezielten Einzeltrack-Retry für fehlgeschlagene Tracks.
   - Bei Einzelvideos mit `chapters` (oder lokalen `.m4b`-Dateien): `ffmpeg` teilt verlustarm/sauber anhand `(chapter_start_sec, chapter_end_sec)` in durchnummerierte Einzel-MP3s.
3. **Paketierung & Pi-Deployment (`packager.py`)**:
   - Unveränderte Wiederverwendung der bewährten JoniBox-Logik: `normalize_track_filenames(...)`, `normalize_cover_image(...)` (≥ 500×500 RGB JPEG), `album.json`-Erstellung (inkl. `audiobook`-Flag und Track-Metadaten), `audio_normalizer.normalize_album_directory(...)` (ReplayGain 2.0 auf `-18.0 LUFS`) sowie `deploy_package(...)` via SMB oder REST-API ZIP-Upload.
   - Auf dem Raspberry Pi (`jonibox/`) ist **keinerlei Änderung erforderlich**.

---

## 5. Dependency-, Build- & Test-Migration

### 5.1 `requirements.txt`
- **Entfernen:** `spotdl>=4.2.0` (samt transitiven Spotify-Paketen `SpotipyFree`, `spotapi`, `syncedlyrics`, `pykakasi`).
- **Hinzufügen:**
  - `ytmusicapi>=1.10.0` (unauthentifizierte YouTube-Music-Suche & Album-/Künstler-Metadaten)
  - `yt-dlp>=2025.0.0` (zuverlässiger direkter Download per `videoId` / URL + Kapitel-Metadaten)
- **Beibehalten:** `customtkinter`, `Pillow`, `mutagen`, `requests`, `zeroconf`, `pyinstaller`, FastAPI/Test-Stack.

### 5.2 `JoniBoxManager.spec`, `build_windows.ps1` & `jonibox_manager/main.py`
- **`JoniBoxManager.spec` & `build_windows.ps1`:**
  - Entfernen aus `collect_all`: `spotdl`, `pykakasi`, `syncedlyrics`, `SpotipyFree`, `spotapi`, `curl_cffi` (sofern nicht mehr benötigt).
  - Beibehalten in `collect_all`: `customtkinter`, `PIL`, `yt_dlp`, `yt_dlp_ejs`, `ytmusicapi`, `zeroconf`, `certifi`, sowie gebündeltes `ffmpeg.exe` / `ffprobe.exe`.
  - **FFmpeg-Auflösung in `build_windows.ps1`:** Den bisherigen Fallback `spotdl --download-ffmpeg` durch eine eigene Download-/Prüffunktion (oder `imageio-ffmpeg` / direkten WinGet-/GitHub-Release-Check) ersetzen, sodass der Build ohne `spotdl` auskommt.
  - **Smoke-Test am Ende von `build_windows.ps1`:** `--internal-spotdl --version` in `jonibox_manager/main.py` ablösen durch `--internal-ytdlp --version` (oder einen schnellen In-Process-Check für `yt_dlp` + `ytmusicapi`).

### 5.3 Test-Strategie (Offline-gemockt, ohne echte HTTP-Aufrufe in Unit-Tests)
- `tests/test_media_providers.py`: Gemockte Antworten für `YTMusicProvider` (Album-Treffer wie *Sabaton – Legends*, Künstler-Diskografie, `isAvailable=False`-Markierung), `ARDProvider`, `PodcastProvider` (iTunes + RSS-XML-Parsing inkl. `itunes:duration`), `LibriVoxProvider` und URL-Routing.
- `tests/test_media_downloader.py`: Atomares HTTP-Streaming, Abbruch via `cancel_event`, `yt-dlp`-Kommandobau mit konkreter `videoId`, Kapitel-Split-Berechnung (`ffmpeg`-Aufruf gemockt) und `.m4b`-Kapitel-Extraktion.
- `tests/test_media_discovery_ui.py`: UI-Tests für 5-Tab-Navigation, Wechsel Stufe 1 ↔ Stufe 2, Rückkehr zur Suchliste ohne Verlust der Treffer, automatisches Abwählen nicht verfügbarer Tracks, Podcast-Quick-Selects sowie den ausgelagerten `📚 Bibliothek`-Tab.

---

## 6. Phasenplan (Implementierungs-Roadmap für Branch `feature/dl-source`)

| Phase | Umfang | Ergebnis / Verifikation |
|---|---|---|
| **Phase 1: Fundament & Packager** | `jonibox_manager/media/models.py`, `base.py`, `registry.py`, `packager.py` (aus `spotify_importer.py` extrahiert, ohne `spotdl`-Abhängigkeit) | Bestehende lokale & Radio-Packaging-Tests laufen gegen das neue Modul |
| **Phase 2: Kern-Provider & Downloader** | `ytmusic_provider.py`, `ard_provider.py`, `downloader.py` (HTTP-Stream-Downloader + `yt-dlp`-Runner per `videoId`) | Album-Suche (z. B. *Sabaton* → Alben) & ARD-Hörspiel-Suche + Download mit Unit-Tests verifiziert |
| **Phase 3: UI-Redesign & `📚 Bibliothek`** | `media_discovery_view.py` (Stufe 1 + Stufe 2 + `album_card.py` + `track_list_editor.py` + `radio_builder_panel.py`), `library_manager_view.py`, 5-Tab-Navigation in `app.py` | Vollständige neue Oberfläche benutzbar; `spotify_importer_view.py` abgelöst |
| **Phase 4: Weitere Quellen & Komfort** | `podcast_provider.py`, `librivox_provider.py`, `youtube_url_provider.py` (inkl. Kapitel-Split), `.m4b`-Split & Cover-Lookup in `local_provider.py` | Alle Offline-Quellen im Tab `Entdecken & Import` verfügbar |
| **Phase 5: Bereinigung, Build & Volltest** | `spotdl`-Reste aus `requirements.txt`, `main.py`, `JoniBoxManager.spec`, `build_windows.ps1` entfernen; vollständige Testsuite + PyInstaller-Build prüfen | Alle Tests grün & `dist/JoniBoxManager.exe` startet fehlerfrei |

---

## 7. Abgestimmte Produktentscheidungen (umgesetzt)

Alle drei offenen Punkte wurden abgestimmt und direkt in die Umsetzung übernommen:

1. **Bandcamp & SoundCloud im Link-Tab:** Direkt in `UniversalLinkProvider` via `yt-dlp` unterstützt.
2. **Singles & EPs bei Künstler-Diskografie:** Standardmäßig ausgeblendet (nur Studio-Alben); per Checkbox *„Singles & EPs einblenden“* umschaltbar.
3. **Sammel-Upload im Offline-Vorrat:** Im Sub-Tab `💾 Offline-Vorrat (PC)` steht der Button *„🚀 Alle auf Box übertragen“* für sequentiellen Batch-Upload bereit.
4. **Technisches Detail (`ytmusicapi`):** `YTMusicProvider` initialisiert `YTMusic(language="en", location="DE")`, da `ytmusicapi` mit `language="de"` beim Filter `"albums"` aufgrund lokalisierter Kategorie-Header leere Treffer liefert, während `location="DE"` weiterhin den deutschen Marktkatalog liefert.
