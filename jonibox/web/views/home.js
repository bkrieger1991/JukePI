/* Home dashboard tab for JoniBox Parent PWA. */

function formatDuration(seconds) {
  const s = Math.max(0, Math.floor(Number(seconds) || 0));
  const m = Math.floor(s / 60);
  const rem = s % 60;
  return `${String(m).padStart(2, "0")}:${String(rem).padStart(2, "0")}`;
}

function renderStatus(status, els) {
  if (!status) return;
  const pb = status.playback || {};
  const vol = status.volume || {};
  const wifi = status.wifi || {};

  if (status.is_bedtime) {
    els.playTitle.textContent = "🛌 Schlafenszeit aktiv";
    els.playMeta.textContent = "Wiedergabe ist außerhalb der erlaubten Zeiten gesperrt.";
  } else if (status.is_playing || pb.track_title) {
    els.playTitle.textContent = pb.track_title || pb.track_album || "Wiedergabe";
    els.playMeta.textContent = [pb.track_artist, pb.track_album].filter(Boolean).join(" • ") || "Aktiv";
  } else {
    els.playTitle.textContent = "Bereit für die nächste Kachel";
    els.playMeta.textContent = "Aktuell läuft kein Hörspiel oder Album.";
  }

  els.playTime.textContent = pb.is_live
    ? `🔴 LIVE • ${formatDuration(pb.time_pos)}`
    : `${formatDuration(pb.time_pos)} / ${formatDuration(pb.duration)}`;

  els.volValue.textContent = `${vol.virtual_volume ?? 0}% (Hardware-Limit ${vol.max_hardware_limit ?? 60}%)`;
  els.wifiValue.textContent = wifi.connected
    ? `${wifi.ssid || "WLAN"} (${wifi.ip_address || ""})`
    : "Nicht verbunden";
  els.albumsValue.textContent = `${status.system?.library_album_count ?? 0} Kacheln`;
}

export const homeView = {
  id: "home",
  icon: "🏠",
  label: "Start",
  _els: null,

  async mount(container, ctx) {
    container.innerHTML = `
      <div class="card">
        <h2>🎵 Aktuelle Wiedergabe</h2>
        <div id="homePlayTitle" style="font-size: 1.08rem; font-weight: 700;">Lade Status …</div>
        <div id="homePlayMeta" class="hint" style="margin-top: 4px;"></div>
        <div class="kv-list" style="margin-top: 12px;">
          <div class="kv-item"><span class="kv-label">Position</span><span id="homePlayTime" class="kv-val">00:00 / 00:00</span></div>
          <div class="kv-item"><span class="kv-label">Lautstärke</span><span id="homeVolValue" class="kv-val">–</span></div>
          <div class="kv-item"><span class="kv-label">Netzwerk</span><span id="homeWifiValue" class="kv-val">–</span></div>
          <div class="kv-item"><span class="kv-label">Bibliothek</span><span id="homeAlbumsValue" class="kv-val">–</span></div>
        </div>
      </div>
    `;

    this._els = {
      playTitle: document.getElementById("homePlayTitle"),
      playMeta: document.getElementById("homePlayMeta"),
      playTime: document.getElementById("homePlayTime"),
      volValue: document.getElementById("homeVolValue"),
      wifiValue: document.getElementById("homeWifiValue"),
      albumsValue: document.getElementById("homeAlbumsValue"),
    };

    if (ctx.lastStatus) {
      renderStatus(ctx.lastStatus, this._els);
    }
  },

  onStatus(status) {
    if (this._els) {
      renderStatus(status, this._els);
    }
  },
};
