#!/usr/bin/env python3
import glob
import json
import os
import socket
import subprocess
import sys
import threading
import time

# WICHTIG: Pygame Sound verbieten, damit kein PipeWire-Konflikt entsteht!
os.environ["SDL_AUDIODRIVER"] = "dummy"

from mfrc522 import SimpleMFRC522
import pygame

MUSIC_DIR = "/home/jonibox/music"
MPV_SOCKET = "/tmp/mpvsocket"
MASCOT_PATHS = ["/home/jonibox/music/idle_mascot.jpg", "/home/jonibox/idle_mascot.jpg"]


# ----------------- MPV IPC STEUERUNG -----------------
def start_mpv():
  if os.path.exists(MPV_SOCKET):
    try:
      os.remove(MPV_SOCKET)
    except OSError:
      pass

  cmd = [
      "mpv",
      "--idle=yes",
      "--keep-open=yes",
      f"--input-ipc-server={MPV_SOCKET}",
      "--no-video",
      "--volume=35",
  ]
  p = subprocess.Popen(
      cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL
  )
  print(f"[MPV] Gestartet mit PID {p.pid}")
  return p


def send_mpv(command):
  if not os.path.exists(MPV_SOCKET):
    return None
  try:
    with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as client:
      client.settimeout(0.2)
      client.connect(MPV_SOCKET)
      msg = json.dumps(command) + "\n"
      client.sendall(msg.encode("utf-8"))
      response = client.recv(1024)
      return json.loads(response.decode("utf-8"))
  except Exception:
    return None


def get_mpv_property(prop_name, default=None):
  res = send_mpv({"command": ["get_property", prop_name]})
  if res and "data" in res and res["data"] is not None:
    return res["data"]
  return default


def format_time(seconds):
  if not seconds or seconds < 0:
    return "00:00"
  m = int(seconds // 60)
  s = int(seconds % 60)
  return f"{m:02d}:{s:02d}"


# ----------------- BIBLIOTHEK SCANNEN -----------------
def scan_library():
  library = {}
  for root, dirs, files in os.walk(MUSIC_DIR):
    if "album.json" in files:
      try:
        with open(os.path.join(root, "album.json"), "r", encoding="utf-8") as f:
          data = json.load(f)
          tag_id = str(data.get("tag_id")).strip()
          titel = data.get("titel", os.path.basename(root))
          interpret = data.get("interpret", "Unbekannter Künstler")

          audio_files = []
          for ext in ("*.mp3", "*.ogg", "*.flac", "*.wav", "*.m4a"):
            audio_files.extend(glob.glob(os.path.join(root, ext)))
          audio_files.sort()

          cover = None
          for c_name in ("cover.jpg", "cover.png", "folder.jpg", "Cover.jpg"):
            c_path = os.path.join(root, c_name)
            if os.path.exists(c_path):
              cover = c_path
              break

          if tag_id and audio_files:
            library[tag_id] = {
                "titel": titel,
                "interpret": interpret,
                "files": audio_files,
                "cover": cover,
                "path": root,
            }
      except Exception as e:
        print(f"Fehler beim Lesen von {root}/album.json: {e}")
  return library


# ----------------- HAUPTPROGRAMM (GUI) -----------------
def main():
  os.environ["DISPLAY"] = ":0"
  pygame.init()

  screen = pygame.display.set_mode((800, 480), pygame.FULLSCREEN | pygame.NOFRAME)
  pygame.display.set_caption("JoniBox")
  pygame.mouse.set_visible(False)

  font_huge = pygame.font.SysFont("dejavusans", 34, bold=True)
  font_title = pygame.font.SysFont("dejavusans", 28, bold=True)
  font_med = pygame.font.SysFont("dejavusans", 20, bold=True)
  font_small = pygame.font.SysFont("dejavusans", 16)

  mpv_process = start_mpv()
  time.sleep(0.4)

  library = scan_library()
  reader = SimpleMFRC522()

  # Maskottchen laden
  mascot_surf = None
  for m_path in MASCOT_PATHS:
    if os.path.exists(m_path):
      try:
        raw_m = pygame.image.load(m_path)
        mascot_surf = pygame.transform.smoothscale(raw_m, (250, 250))
        break
      except Exception:
        pass

  current_tag = None
  current_album = None
  is_playing = False
  tag_present = False
  tag_removed_time = 0.0

  # Gemerkte Abspielposition
  saved_track_index = 0
  saved_time_pos = 0.0

  last_seen_time = 0.0
  unknown_tag_display = None

  track_title = ""
  track_artist = ""
  track_album = ""
  time_pos = 0.0
  duration = 0.0
  volume_val = 35

  def rfid_loop():
    nonlocal current_tag, current_album, is_playing, tag_present, tag_removed_time
    nonlocal saved_track_index, saved_time_pos, last_seen_time, unknown_tag_display, library

    while True:
      try:
        tag_id_int, _ = reader.read_no_block()
        now = time.time()

        if tag_id_int:
          last_seen_time = now
          tag_id = str(tag_id_int).strip()

          if not tag_present:
            # Tag wurde frisch aufgelegt
            tag_present = True
            tag_removed_time = 0.0

            if tag_id != current_tag:
              # NEUES ALBUM aufgelegt -> altes vergessen, von vorne beginnen
              library = scan_library()
              if tag_id in library:
                unknown_tag_display = None
                current_tag = tag_id
                current_album = library[tag_id]
                saved_track_index = 0
                saved_time_pos = 0.0
                print(f"[PLAY] Neues Album: {current_album['titel']}")

                send_mpv({"command": ["stop"]})
                first = True
                for f in current_album["files"]:
                  send_mpv({
                      "command": [
                          "loadfile",
                          f,
                          "replace" if first else "append",
                      ]
                  })
                  first = False
                send_mpv({"command": ["set_property", "pause", False]})
                is_playing = True
              else:
                print(f"[NFC] Unbekannter Tag: {tag_id}")
                unknown_tag_display = tag_id
            else:
              # GLEICHES ALBUM wieder aufgelegt -> an gemerkter Stelle weiterspielen!
              if current_album and not is_playing:
                print(
                    f"[PLAY] Gleiche Kachel zurück -> Weiter ab Sekunde"
                    f" {int(saved_time_pos)}!"
                )
                send_mpv({"command": ["set_property", "pause", False]})
                is_playing = True
        else:
          # Kein Tag im Moment erkannt -> nach 1.2s als "entfernt" werten
          if tag_present and (now - last_seen_time > 1.2):
            print("[PAUSE] Kachel entfernt -> Pausiere & merke Position!")
            tag_present = False
            tag_removed_time = now

            # Position und Songindex für später sichern
            pos_now = get_mpv_property("time-pos", 0.0)
            idx_now = get_mpv_property("playlist-pos", 0)
            if pos_now is not None:
              saved_time_pos = float(pos_now)
            if idx_now is not None:
              saved_track_index = int(idx_now)

            send_mpv({"command": ["set_property", "pause", True]})
            is_playing = False

        time.sleep(0.2)
      except Exception:
        time.sleep(0.5)

  rfid_thread = threading.Thread(target=rfid_loop, daemon=True)
  rfid_thread.start()

  # UI-Geometrie
  bar_rect = pygame.Rect(400, 210, 360, 16)
  bar_hitbox = pygame.Rect(400, 195, 360, 46)

  btn_prev = pygame.Rect(420, 280, 80, 80)
  btn_play = pygame.Rect(530, 270, 100, 100)
  btn_next = pygame.Rect(660, 280, 80, 80)

  btn_vol_down = pygame.Rect(450, 400, 60, 50)
  btn_vol_up = pygame.Rect(650, 400, 60, 50)

  clock = pygame.time.Clock()
  running = True
  scrubbing = False
  last_poll_time = 0

  while running:
    now_loop = time.time()

    # Dauer seit Entfernen der Kachel
    time_since_removal = (
        (now_loop - tag_removed_time)
        if (not tag_present and tag_removed_time > 0)
        else 0.0
    )

    # Nach 10 Sekunden ohne Kachel -> Zurück zum Idle-Screen
    show_player = False
    if current_album:
      if tag_present or (time_since_removal < 10.0):
        show_player = True

    # MPV-Status alle 0.4s abfragen
    if show_player:
      if now_loop - last_poll_time > 0.4:
        last_poll_time = now_loop
        if not scrubbing:
          time_pos = get_mpv_property("time-pos", saved_time_pos)
        duration = get_mpv_property("duration", 0.0)
        media_title = get_mpv_property("media-title")
        meta_artist = get_mpv_property("metadata/by-key/artist")
        meta_album = get_mpv_property("metadata/by-key/album")
        volume_val = get_mpv_property("volume", 35)

        track_title = media_title if media_title else "Titel lädt..."
        track_artist = (
            meta_artist
            if meta_artist
            else (current_album["interpret"] if current_album else "")
        )
        track_album = (
            meta_album
            if meta_album
            else (current_album["titel"] if current_album else "")
        )

    for event in pygame.event.get():
      if event.type == pygame.QUIT or (
          event.type == pygame.KEYDOWN and event.key == pygame.K_ESCAPE
      ):
        running = False

      elif event.type == pygame.MOUSEBUTTONDOWN:
        x, y = event.pos

        # Wenn Kachel fehlt: CONTROLS SIND INAKTIV!
        if show_player and not tag_present:
          continue

        if show_player:
          # Fortschrittsleiste antippen / schieben
          if bar_hitbox.collidepoint(x, y) and duration > 0:
            scrubbing = True
            ratio = max(0.0, min(1.0, (x - bar_rect.x) / bar_rect.width))
            target_sec = ratio * duration
            time_pos = target_sec
            send_mpv({"command": ["seek", target_sec, "absolute"]})

          # Play / Pause
          elif btn_play.collidepoint(x, y):
            if is_playing:
              send_mpv({"command": ["set_property", "pause", True]})
              is_playing = False
            else:
              send_mpv({"command": ["set_property", "pause", False]})
              is_playing = True

          # Vor / Zurück
          elif btn_prev.collidepoint(x, y):
            send_mpv({"command": ["playlist-prev"]})
          elif btn_next.collidepoint(x, y):
            send_mpv({"command": ["playlist-next"]})

          # Lautstärke
          elif btn_vol_down.collidepoint(x, y):
            send_mpv({"command": ["add", "volume", -5]})
          elif btn_vol_up.collidepoint(x, y):
            send_mpv({"command": ["add", "volume", 5]})

      elif event.type == pygame.MOUSEMOTION:
        if tag_present and scrubbing and duration > 0:
          x, y = event.pos
          ratio = max(0.0, min(1.0, (x - bar_rect.x) / bar_rect.width))
          target_sec = ratio * duration
          time_pos = target_sec

      elif event.type == pygame.MOUSEBUTTONUP:
        if scrubbing and duration > 0:
          send_mpv({"command": ["seek", time_pos, "absolute"]})
          scrubbing = False

    # ----------------- ZEICHNEN -----------------
    screen.fill((16, 20, 26))

    if show_player:
      # 1. Großes Coverbild
      cover_box = pygame.Rect(30, 40, 340, 340)
      if current_album.get("cover"):
        try:
          c_surf = pygame.image.load(current_album["cover"])
          c_surf = pygame.transform.smoothscale(c_surf, (340, 340))
          screen.blit(c_surf, cover_box.topleft)
          pygame.draw.rect(
              screen, (60, 75, 95), cover_box, width=2, border_radius=14
          )
        except Exception:
          pygame.draw.rect(
              screen, (30, 38, 50), cover_box, border_radius=14
          )
      else:
        pygame.draw.rect(screen, (30, 38, 50), cover_box, border_radius=14)
        t_no = font_med.render("Kein Cover", True, (120, 135, 155))
        screen.blit(t_no, (140, 195))

      # 2. Textfelder
      s_art = font_small.render(track_artist[:30].upper(), True, (0, 210, 210))
      screen.blit(s_art, (400, 45))

      s_tit = font_title.render(track_title[:22], True, (255, 255, 255))
      screen.blit(s_tit, (400, 75))

      s_alb = font_small.render(f"Album: {track_album[:26]}", True, (150, 165, 185))
      screen.blit(s_alb, (400, 120))

      # Status-Pill: Unterscheidet ob Kachel da ist oder fehlt!
      if tag_present:
        st_color = (0, 230, 140) if is_playing else (255, 170, 0)
        st_text = "● WIEDERGABE" if is_playing else "❚❚ PAUSIERT"
      else:
        st_color = (255, 120, 80)
        countdown = max(1, int(10 - time_since_removal))
        st_text = f"❚❚ PAUSIERT (Kachel fehlt - {countdown}s)"

      s_stat = font_small.render(st_text, True, st_color)
      screen.blit(s_stat, (400, 155))

      # 3. Fortschrittsleiste
      pygame.draw.rect(screen, (35, 45, 60), bar_rect, border_radius=8)
      pct = (time_pos / duration) if duration > 0 else 0.0
      pct = max(0.0, min(1.0, pct))
      fill_w = int(bar_rect.width * pct)
      if fill_w > 0:
        fill_color = (0, 180, 255) if tag_present else (100, 120, 140)
        fill_rect = pygame.Rect(bar_rect.x, bar_rect.y, fill_w, bar_rect.height)
        pygame.draw.rect(screen, fill_color, fill_rect, border_radius=8)

      scrub_x = bar_rect.x + fill_w
      dot_color = (255, 255, 255) if tag_present else (160, 170, 180)
      pygame.draw.circle(screen, dot_color, (scrub_x, bar_rect.centery), 9)

      t_cur = font_small.render(format_time(time_pos), True, (200, 210, 225))
      t_dur = font_small.render(format_time(duration), True, (130, 145, 165))
      screen.blit(t_cur, (400, 232))
      screen.blit(t_dur, (715, 232))

      # 4. Buttons (Wenn Kachel fehlt: optisch ausgegraut/inaktiv)
      btn_bg = (35, 42, 55) if tag_present else (25, 30, 38)
      play_bg = (0, 140, 255) if tag_present else (60, 75, 95)
      icon_col = (220, 230, 245) if tag_present else (120, 130, 140)

      # Prev
      pygame.draw.circle(screen, btn_bg, btn_prev.center, 38)
      pygame.draw.polygon(
          screen,
          icon_col,
          [
              (btn_prev.centerx + 8, btn_prev.centery - 14),
              (btn_prev.centerx - 10, btn_prev.centery),
              (btn_prev.centerx + 8, btn_prev.centery + 14),
          ],
      )

      # Play / Pause
      pygame.draw.circle(screen, play_bg, btn_play.center, 48)
      if is_playing:
        pygame.draw.rect(
            screen,
            icon_col,
            (btn_play.centerx - 12, btn_play.centery - 16, 8, 32),
            border_radius=2,
        )
        pygame.draw.rect(
            screen,
            icon_col,
            (btn_play.centerx + 4, btn_play.centery - 16, 8, 32),
            border_radius=2,
        )
      else:
        pygame.draw.polygon(
            screen,
            icon_col,
            [
                (btn_play.centerx - 8, btn_play.centery - 18),
                (btn_play.centerx + 16, btn_play.centery),
                (btn_play.centerx - 8, btn_play.centery + 18),
            ],
        )

      # Next
      pygame.draw.circle(screen, btn_bg, btn_next.center, 38)
      pygame.draw.polygon(
          screen,
          icon_col,
          [
              (btn_next.centerx - 8, btn_next.centery - 14),
              (btn_next.centerx + 10, btn_next.centery),
              (btn_next.centerx - 8, btn_next.centery + 14),
          ],
      )

      # Lautstärke
      pygame.draw.rect(screen, btn_bg, btn_vol_down, border_radius=10)
      t_vmin = font_med.render("－", True, icon_col)
      screen.blit(t_vmin, (btn_vol_down.centerx - 8, btn_vol_down.centery - 12))

      t_vtxt = font_small.render(
          f"Vol: {int(volume_val)}%", True, (150, 165, 185)
      )
      screen.blit(t_vtxt, (540, 415))

      pygame.draw.rect(screen, btn_bg, btn_vol_up, border_radius=10)
      t_vpls = font_med.render("＋", True, icon_col)
      screen.blit(t_vpls, (btn_vol_up.centerx - 8, btn_vol_up.centery - 12))

    elif unknown_tag_display:
      pygame.draw.rect(screen, (28, 34, 46), (100, 80, 600, 320), border_radius=20)
      t1 = font_huge.render("Neuer NFC-Chip!", True, (255, 210, 50))
      t2 = font_med.render(
          "Kopiere diese ID in deine album.json:", True, (200, 215, 230)
      )
      t3 = font_huge.render(unknown_tag_display, True, (0, 200, 255))
      screen.blit(t1, (240, 120))
      screen.blit(t2, (180, 190))
      screen.blit(t3, (280, 250))

    else:
      # IDLE-SCREEN mit Maskottchen
      if mascot_surf:
        screen.blit(mascot_surf, (275, 70))
        t1 = font_huge.render("JoniBox", True, (255, 255, 255))
        t2 = font_med.render(
            "Lege ein Album auf die Box...", True, (0, 210, 210)
        )
        screen.blit(t1, (330, 340))
        screen.blit(t2, (250, 395))
      else:
        t1 = font_huge.render("JoniBox bereit!", True, (255, 255, 255))
        t2 = font_med.render(
            "Lege ein Album auf die Box...", True, (140, 160, 190)
        )
        screen.blit(t1, (270, 180))
        screen.blit(t2, (240, 245))

    pygame.display.flip()
    clock.tick(30)

  mpv_process.terminate()
  pygame.quit()


if __name__ == "__main__":
  main()