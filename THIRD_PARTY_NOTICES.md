# Third-Party Notices

JukePI (`src/JukePI.Pi`, `src/JukePI.WebApp`, `src/JukePI.Shared`, `src/JukePI.DesktopImporter`) is licensed under the [MIT License](LICENSE) and incorporates or interacts with the following third-party open-source components.

---

## 1. NuGet Dependencies

| Component | Project Usage | License | URL |
|---|---|---|---|
| **Avalonia** (`Avalonia`, `.Desktop`, `.Themes.Fluent`, `.Fonts.Inter`) | Pi touchscreen UI | MIT | <https://github.com/AvaloniaUI/Avalonia> |
| **CommunityToolkit.Mvvm** | MVVM observables & commands | MIT | <https://github.com/CommunityToolkit/dotnet> |
| **MudBlazor** | Cloud WebApp UI components | MIT | <https://github.com/MudBlazor/MudBlazor> |
| **Microsoft.EntityFrameworkCore** (`.Sqlite`, `.Design`) | ORM & SQLite data access | MIT | <https://github.com/dotnet/efcore> |
| **Npgsql.EntityFrameworkCore.PostgreSQL** | Optional PostgreSQL provider | PostgreSQL | <https://github.com/npgsql/efcore.pg> |
| **Microsoft.AspNetCore.Authentication.OpenIdConnect** | Optional OIDC login | MIT | <https://github.com/dotnet/aspnetcore> |
| **SkiaSharp** (`.NativeAssets.Linux.NoDependencies`) | Image resizing & cover fallback | MIT | <https://github.com/mono/SkiaSharp> |
| **TagLibSharp** | MP3/M4B/audio tag reading & writing | LGPL-2.1 | <https://github.com/mono/taglib-sharp> |
| **Iot.Device.Bindings** | MFRC522 SPI RFID support | MIT | <https://github.com/dotnet/iot> |
| **QRCoder** | QR code pairing display | MIT | <https://github.com/codebude/QRCoder> |
| **NAudio.Wasapi** | Optional Windows playback backend | MIT | <https://github.com/naudio/NAudio> |
| **System.IO.Ports** | USB serial RFID reader support | MIT | <https://github.com/dotnet/runtime> |
| **xUnit**, **Microsoft.NET.Test.Sdk**, **Microsoft.AspNetCore.Mvc.Testing** | Unit & integration tests | Apache-2.0 / MIT | <https://xunit.net/> |

---

## 2. Raspberry Pi Runtime & Optional External Binaries

The binaries below are **not** statically linked into JukePI; they are installed separately via Debian/Raspberry Pi OS `apt` or downloaded on-demand by `jukepi-install.sh`, `scripts/setup_piper.sh`, or `scripts/ota-migrations/`.

| Component | Purpose | License | URL |
|---|---|---|---|
| **mpv** | Local audio & radio playback (`IPC`) | GPL-2.0-or-later / LGPL-2.1-or-later | <https://mpv.io/> |
| **FFmpeg / ffprobe** | Loudness analysis, chapter split, splash conversion | GPL / LGPL | <https://ffmpeg.org/> |
| **Piper TTS** | Optional offline neural TTS binary | MIT | <https://github.com/rhasspy/piper> |
| **Piper German Voices** (`thorsten`, `kerstin`) | Optional `.onnx` voice models | CC0 / CC-BY (see model card) | <https://huggingface.co/rhasspy/piper-voices> |
| **espeak-ng** / **Pico TTS** | Optional fallback TTS engines | GPL-3.0 / Apache-2.0 | <https://github.com/espeak-ng/espeak-ng> |
| **go-librespot** | Optional Spotify Connect daemon (separate process, off by default) | GPL-3.0 | <https://github.com/devgianlu/go-librespot> |

---

## 3. Windows Desktop Media-Importer Bundled Tools (Optional CI Zip)

CI release builds (`build-and-release.yml`) optionally bundle external tools into `resources/bin/` inside the Windows release ZIP:

| Tool | Source | License | Corresponding Source / Notes |
|---|---|---|---|
| **yt-dlp** (`yt-dlp.exe`) | <https://github.com/yt-dlp/yt-dlp> | The Unlicense | Public domain dedication |
| **FFmpeg / ffprobe** (`ffmpeg.exe`, `ffprobe.exe`) | <https://github.com/BtbN/FFmpeg-Builds> (`win64-gpl`) | GPL-3.0-or-later | Built from FFmpeg sources at <https://ffmpeg.org/download.html> (`win64-gpl` recipe at BtbN/FFmpeg-Builds) |
| **Deno** (`deno.exe`) | <https://github.com/denoland/deno> | MIT | JS runtime used by `yt-dlp` |

---

## 4. Bundled Media Assets (`assets/`, `alarms/`)

Default background screens (`assets/*.jpg`) and bundled alarm ringtones (`alarms/*.mp3`) are included for out-of-the-box appliance usability. If you redistribute JukePI commercially or publish derivative firmware images, please verify compatibility of all bundled images and audio files or replace them with your own licensed assets (which can also be customized per household in the Cloud WebApp under **Einstellungen → Hintergründe** and `/alarms`).
