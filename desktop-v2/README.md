# JoniBox Media Importer v2 (.NET 10 WPF)

Schlanke Windows-Companion-App zum Durchsuchen, lokalen Herunterladen (mit heimischer IP), Normalisieren (ReplayGain 2.0, `-18,0 LUFS`) und Hochladen von Online-Medien in die **JoniBox Cloud-WebApp**.

## Funktionsumfang

- **Online-Quellen:**
  - **YouTube Music** (Alben, Künstler-Diskografien, Playlists)
  - **ARD Audiothek** (Suche & kuratierte Kinder-Empfehlungen: Die Maus, Kinderhörspiele, Gute Nacht, Wissen)
  - **Podcasts & RSS-Feeds** (iTunes-Suche DE + direkte RSS-URLs)
  - **LibriVox** (deutschsprachige gemeinfreie Hörbücher & Märchen)
  - **Universal Direkt-Link** (YouTube inkl. Kapitel-Splitting, Bandcamp, SoundCloud, ARD, Podcast-RSS)
- **Lokale Paketierung:**
  - MP3-Konvertierung mit wählbarer Ziel-Bitrate (`192 kbps` Musik / `128 kbps` Hörbuch) zur Schonung des 5-GiB-Cloud-Quotas
  - Automatisches Cover-Center-Crop auf `600×600 px` JPEG (+ iTunes/MusicBrainz Online-Cover-Suche & Dark-Theme Fallback-Cover)
  - Lokale EBU-R128-Lautheitsanalyse (`ffmpeg`) & ReplayGain-2.0-Tags (`TagLibSharp`)
- **JoniBox Cloud-Kopplung:**
  - Sicher verschlüsselte Speicherung von Server-URL & `jb_imp_...`-Token über Windows DPAPI (`%LOCALAPPDATA%\JoniBoxImporter\`)
  - Live-Anzeige von Haushalt, 5-GiB-Cloud-Quota und gekoppelten Boxen
  - Direktes Zuweisen zu Ziel-JoniBoxen inkl. **„⚡ Letzte Kachel übernehmen“**
  - Zuverlässiger **5-MiB-Chunked-Upload** gegen `/api/importer/uploads/*` mit automatischem Retry

## Starten & Bauen

```powershell
# Tests ausführen
dotnet test desktop-v2/JoniBox.Importer.sln

# WPF-App starten
dotnet run --project desktop-v2/src/JoniBox.Importer.Wpf/JoniBox.Importer.Wpf.csproj
```

## Externe Tools (`yt-dlp.exe`, `ffmpeg.exe`)

`yt-dlp.exe` liegt bereits direkt im Repository unter `desktop-v2\resources\bin\yt-dlp.exe` und wird beim Build/Publish automatisch nach `<AppDir>\resources\bin\` kopiert.

Die App sucht `yt-dlp.exe`, `ffmpeg.exe` und `ffprobe.exe` automatisch in:
1. `<AppDir>\resources\bin\`
2. `desktop-v2\resources\bin\`
3. WinGet-Installationsordner (`Gyan.FFmpeg`)
4. System-`PATH`
