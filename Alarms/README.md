# JoniBox Alarm Ringtones (`Alarms/`)

Place local `.mp3` ringtone files in this directory (for example `vogelgezwitscher.mp3`, `sanfter_gong.mp3`, or `guten_morgen.mp3`).

- During deployment (`.\deploy.ps1`), this folder is synchronized to `/home/jonibox/Alarms/` on the Raspberry Pi.
- Only `.mp3` files in the top-level `Alarms/` directory are selectable in the **⏰ Wecker** tab.
- If `Alarms/` is empty or a configured file is missing on disk, JoniBox automatically falls back to its built-in pure-Python notification chime so an alarm never fails silently.
