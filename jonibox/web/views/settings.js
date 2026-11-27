/* Settings, HTTPS certificate setup, and maintenance tab for JoniBox Parent PWA. */

import { api } from "/web/api.js";

export const settingsView = {
  id: "settings",
  icon: "⚙️",
  label: "Mehr",

  async mount(container, ctx) {
    container.innerHTML = `
      <div class="card">
        <h2>🔊 Lautstärke & Schlafenszeit</h2>
        <div>
          <label class="hint">Maximale Hardware-Lautstärke: <strong id="setMaxVolVal">60%</strong></label>
          <input id="setMaxVol" type="range" min="10" max="100" step="5" value="60" />
        </div>
        <label class="toggle-row">
          <span>Schlafenszeit-Sperre aktiv</span>
          <input id="setBedtimeEnabled" type="checkbox" />
        </label>
        <div class="grid-2" style="margin-top:8px;">
          <div>
            <label class="hint">Werktags Start</label>
            <input id="setMorningStart" type="time" value="07:00" />
          </div>
          <div>
            <label class="hint">Werktags Ende</label>
            <input id="setEveningEnd" type="time" value="20:00" />
          </div>
        </div>
        <label class="toggle-row">
          <span>Webradio erlauben</span>
          <input id="setRadioEnabled" type="checkbox" checked />
        </label>
        <hr style="border:none;border-top:1px solid var(--border);margin:10px 0;" />
        <label class="toggle-row">
          <span>Automatische Lautstärke-Anpassung (ReplayGain)</span>
          <input id="setNormEnabled" type="checkbox" checked />
        </label>
        <div style="margin-top:8px;">
          <label class="hint" for="setNormMode">ReplayGain-Modus</label>
          <select id="setNormMode">
            <option value="album">Album-Lautstärke erhalten</option>
            <option value="track">Jeder Titel gleich laut</option>
          </select>
        </div>
        <label class="toggle-row" style="margin-top:8px;">
          <span>Webradio-Lautstärke angleichen</span>
          <input id="setNormRadioLeveling" type="checkbox" checked />
        </label>
      </div>

      <div class="card">
        <h2>🎨 Anzeige & Durchsagen</h2>
        <label class="toggle-row" style="margin-top:2px;">
          <span>Dynamische Cover-Farben (Ambient UI)</span>
          <input id="ambientUiCheckbox" type="checkbox" checked />
        </label>
        <label class="toggle-row">
          <span>Durchsagen erlauben</span>
          <input id="setAnnEnabled" type="checkbox" checked />
        </label>
        <label class="toggle-row">
          <span>Gong vor Durchsage</span>
          <input id="setAnnChime" type="checkbox" checked />
        </label>
        <div style="margin-top:10px;">
          <label class="hint">Mindest-Lautstärke Durchsagen: <strong id="setAnnVolVal">60%</strong></label>
          <input id="setAnnVol" type="range" min="20" max="100" step="5" value="60" />
        </div>
        <div style="margin-top:10px;">
          <label class="hint" for="setAnnTtsEngine">Vorlesestimme (Text-to-Speech)</label>
          <select id="setAnnTtsEngine">
            <option value="auto">Automatisch (Piper bevorzugt)</option>
            <option value="piper">Piper TTS (Natürliche Stimme)</option>
            <option value="pico2wave">Klassisch (pico2wave)</option>
            <option value="espeak-ng">Klassisch (espeak-ng)</option>
            <option value="chime_only">Nur Gong &amp; Text (ohne Sprache)</option>
          </select>
        </div>
        <div style="margin-top:10px;">
          <label class="hint">Sprechtempo (Piper): <strong id="setAnnLengthScaleVal">1.00×</strong> <span style="opacity:0.75;">(kleiner = schneller)</span></label>
          <input id="setAnnLengthScale" type="range" min="0.7" max="1.4" step="0.05" value="1.0" />
        </div>
        <div id="settingsFeedback" class="feedback"></div>
        <div class="row">
          <button id="saveSettingsBtn" type="button" class="btn btn-primary">✓ Einstellungen speichern</button>
        </div>
      </div>

      <div class="card">
        <h2>🔒 HTTPS & Zertifikat-Einrichtung</h2>
        <p id="httpsStatusText" class="hint">Prüfe Zertifikat-Status …</p>
        <div class="row">
          <a href="/setup" class="btn btn-secondary">📜 Zertifikat-Assistent (/setup)</a>
        </div>
      </div>

      <div class="card">
        <h2>💾 Backup &amp; Wiederherstellung</h2>
        <p class="hint">Sichert Einstellungen, Wecker, Kachel-Zuordnungen, Cover und Hör-Statistiken kompakt ohne große MP3-Dateien.</p>
        <div class="row" style="margin-top:8px;">
          <button id="downloadSnapshotBtn" type="button" class="btn btn-primary">💾 Snapshot herunterladen</button>
        </div>
        <hr style="border:none;border-top:1px solid var(--border);margin:12px 0;" />
        <label class="hint" for="restoreSnapshotInput">♻️ Snapshot wiederherstellen (.zip)</label>
        <input id="restoreSnapshotInput" type="file" accept=".zip,application/zip" style="margin-top:6px;" />
        <div id="restorePreviewBox" style="display:none;margin-top:10px;padding:10px;border-radius:10px;background:rgba(255,255,255,0.04);">
          <div id="restorePreviewSummary" class="hint" style="white-space:pre-line;"></div>
          <div style="margin-top:8px;">
            <label class="toggle-row"><span>Einstellungen (config.json)</span><input id="chkRestoreConfig" type="checkbox" checked /></label>
            <label class="toggle-row"><span>Wecker (alarms.json)</span><input id="chkRestoreAlarms" type="checkbox" checked /></label>
            <label class="toggle-row"><span>Alben-Metadaten, Kacheln &amp; Cover</span><input id="chkRestoreLibrary" type="checkbox" checked /></label>
            <label class="toggle-row"><span>Hör-Statistiken</span><input id="chkRestoreStats" type="checkbox" checked /></label>
          </div>
          <div class="row" style="margin-top:10px;">
            <button id="applyRestoreBtn" type="button" class="btn btn-primary">♻️ Jetzt wiederherstellen</button>
          </div>
        </div>
        <div id="backupFeedback" class="feedback"></div>
      </div>

      <div class="card">
        <h2>🛠️ Wartung</h2>
        <div class="row">
          <button id="restartPlayerBtn" type="button" class="btn btn-secondary">🔄 Player neu starten</button>
          <button id="rebootPiBtn" type="button" class="btn btn-danger">⚡ Pi Reboot</button>
        </div>
        <div id="maintFeedback" class="feedback"></div>
      </div>
    `;

    const setMaxVol = document.getElementById("setMaxVol");
    const setMaxVolVal = document.getElementById("setMaxVolVal");
    const setBedtimeEnabled = document.getElementById("setBedtimeEnabled");
    const setMorningStart = document.getElementById("setMorningStart");
    const setEveningEnd = document.getElementById("setEveningEnd");
    const setRadioEnabled = document.getElementById("setRadioEnabled");
    const setNormEnabled = document.getElementById("setNormEnabled");
    const setNormMode = document.getElementById("setNormMode");
    const setNormRadioLeveling = document.getElementById("setNormRadioLeveling");
    const ambientUiCheckbox = document.getElementById("ambientUiCheckbox");
    const setAnnEnabled = document.getElementById("setAnnEnabled");
    const setAnnChime = document.getElementById("setAnnChime");
    const setAnnVol = document.getElementById("setAnnVol");
    const setAnnVolVal = document.getElementById("setAnnVolVal");
    const setAnnTtsEngine = document.getElementById("setAnnTtsEngine");
    const setAnnLengthScale = document.getElementById("setAnnLengthScale");
    const setAnnLengthScaleVal = document.getElementById("setAnnLengthScaleVal");
    const settingsFeedback = document.getElementById("settingsFeedback");
    const maintFeedback = document.getElementById("maintFeedback");
    const backupFeedback = document.getElementById("backupFeedback");
    const httpsStatusText = document.getElementById("httpsStatusText");
    const downloadSnapshotBtn = document.getElementById("downloadSnapshotBtn");
    const restoreSnapshotInput = document.getElementById("restoreSnapshotInput");
    const restorePreviewBox = document.getElementById("restorePreviewBox");
    const restorePreviewSummary = document.getElementById("restorePreviewSummary");
    const chkRestoreConfig = document.getElementById("chkRestoreConfig");
    const chkRestoreAlarms = document.getElementById("chkRestoreAlarms");
    const chkRestoreLibrary = document.getElementById("chkRestoreLibrary");
    const chkRestoreStats = document.getElementById("chkRestoreStats");
    const applyRestoreBtn = document.getElementById("applyRestoreBtn");

    setMaxVol.addEventListener("input", () => { setMaxVolVal.textContent = `${setMaxVol.value}%`; });
    setAnnVol.addEventListener("input", () => { setAnnVolVal.textContent = `${setAnnVol.value}%`; });
    setAnnLengthScale.addEventListener("input", () => {
      setAnnLengthScaleVal.textContent = `${Number(setAnnLengthScale.value).toFixed(2)}×`;
    });

    function setFb(el, msg, isErr) {
      el.textContent = msg || "";
      el.className = "feedback " + (msg ? (isErr ? "err" : "ok") : "");
    }

    try {
      const cfg = await api.getSettings();
      setMaxVol.value = String(cfg.volume?.max_hardware_limit ?? 60);
      setMaxVolVal.textContent = `${setMaxVol.value}%`;
      setBedtimeEnabled.checked = Boolean(cfg.usage_limits?.enabled);
      setMorningStart.value = cfg.usage_limits?.morning_start || "07:00";
      setEveningEnd.value = cfg.usage_limits?.evening_end || "20:00";
      setRadioEnabled.checked = cfg.radio?.enabled !== false;
      setNormEnabled.checked = cfg.audio_normalization?.enabled !== false;
      setNormMode.value = cfg.audio_normalization?.mode === "track" ? "track" : "album";
      setNormRadioLeveling.checked = cfg.audio_normalization?.radio_leveling_enabled !== false;
      ambientUiCheckbox.checked = cfg.display?.ambient_ui_enabled !== false;
      setAnnEnabled.checked = cfg.announcement?.enabled !== false;
      setAnnChime.checked = cfg.announcement?.chime_enabled !== false;
      setAnnVol.value = String(cfg.announcement?.min_volume ?? 60);
      setAnnVolVal.textContent = `${setAnnVol.value}%`;
      const annEngine = cfg.announcement?.tts_engine || "auto";
      setAnnTtsEngine.value = ["auto", "piper", "pico2wave", "espeak-ng", "chime_only"].includes(annEngine)
        ? annEngine
        : "auto";
      const annScale = Number(cfg.announcement?.piper_length_scale ?? 1.0);
      setAnnLengthScale.value = String(Number.isFinite(annScale) ? annScale.toFixed(2) : "1.00");
      setAnnLengthScaleVal.textContent = `${Number(setAnnLengthScale.value).toFixed(2)}×`;
    } catch (err) {
      setFb(settingsFeedback, "✗ " + err.message, true);
    }

    try {
      const setup = await api.getSetupStatus();
      httpsStatusText.textContent = setup.ca_available
        ? "✓ Lokales Root-CA-Zertifikat verfügbar. Über /setup auf neuen Geräten installieren."
        : "ℹ️ Auf dem Pi setup_https.sh ausführen, um vertrauenswürdiges HTTPS & PWA-Installation zu aktivieren.";
    } catch (err) {
      httpsStatusText.textContent = "HTTPS-Status nicht verfügbar.";
    }

    async function saveAll() {
      setFb(settingsFeedback, "Speichere …", false);
      try {
        await api.updateSettings({
          volume: { max_hardware_limit: Number(setMaxVol.value) },
          usage_limits: {
            enabled: Boolean(setBedtimeEnabled.checked),
            morning_start: setMorningStart.value || "07:00",
            evening_end: setEveningEnd.value || "20:00",
          },
          radio: { enabled: Boolean(setRadioEnabled.checked) },
          audio_normalization: {
            enabled: Boolean(setNormEnabled.checked),
            mode: setNormMode.value === "track" ? "track" : "album",
            radio_leveling_enabled: Boolean(setNormRadioLeveling.checked),
          },
          display: { ambient_ui_enabled: Boolean(ambientUiCheckbox.checked) },
          announcement: {
            enabled: Boolean(setAnnEnabled.checked),
            chime_enabled: Boolean(setAnnChime.checked),
            min_volume: Number(setAnnVol.value),
            tts_engine: setAnnTtsEngine.value || "auto",
            piper_length_scale: Number(setAnnLengthScale.value),
          },
        });
        setFb(settingsFeedback, "✓ Einstellungen gespeichert!", false);
        ctx.refreshStatus();
      } catch (err) {
        setFb(settingsFeedback, "✗ " + err.message, true);
      }
    }

    ambientUiCheckbox.addEventListener("change", saveAll);
    document.getElementById("saveSettingsBtn").addEventListener("click", saveAll);

    downloadSnapshotBtn.addEventListener("click", async () => {
      setFb(backupFeedback, "Erstelle Snapshot …", false);
      try {
        const { blob, filename } = await api.downloadBackupSnapshot();
        const url = URL.createObjectURL(blob);
        const link = document.createElement("a");
        link.href = url;
        link.download = filename;
        document.body.appendChild(link);
        link.click();
        link.remove();
        setTimeout(() => URL.revokeObjectURL(url), 1000);
        setFb(backupFeedback, `✓ Snapshot "${filename}" heruntergeladen.`, false);
      } catch (err) {
        setFb(backupFeedback, "✗ " + err.message, true);
      }
    });

    let selectedSnapshotFile = null;
    restoreSnapshotInput.addEventListener("change", async () => {
      const file = restoreSnapshotInput.files && restoreSnapshotInput.files[0];
      selectedSnapshotFile = file || null;
      restorePreviewBox.style.display = "none";
      if (!file) return;
      setFb(backupFeedback, "Prüfe Snapshot (Vorschau) …", false);
      try {
        const preview = await api.restoreBackupSnapshot(file, { dry_run: true });
        const matchedCount = (preview.matched_albums || []).length;
        const radioCount = (preview.radio_tiles || []).length;
        const missingCount = (preview.missing_audio_albums || []).length;
        const alarmCount = preview.alarms?.snapshot_count ?? 0;
        const cfgChanges = (preview.config?.changes || []).join(", ") || "keine";
        const lines = [
          `📦 Snapshot vom: ${preview.snapshot_meta?.created_at || "unbekannt"}`,
          `• Passende Alben auf JoniBox: ${matchedCount}`,
          `• Radio-Kacheln (sofort wiederherstellbar): ${radioCount}`,
          `• Wecker im Snapshot: ${alarmCount}`,
          `• Geänderte Einstellungs-Bereiche: ${cfgChanges}`,
        ];
        if (missingCount > 0) {
          lines.push(`⚠️ ${missingCount} Album/Alben ohne Audio-Ordner auf der Box (werden übersprungen).`);
        }
        restorePreviewSummary.textContent = lines.join("\n");
        restorePreviewBox.style.display = "block";
        setFb(backupFeedback, "", false);
      } catch (err) {
        selectedSnapshotFile = null;
        setFb(backupFeedback, "✗ " + err.message, true);
      }
    });

    applyRestoreBtn.addEventListener("click", async () => {
      if (!selectedSnapshotFile) return;
      if (!window.confirm("Ausgewählte Snapshot-Daten jetzt auf der JoniBox wiederherstellen?")) return;
      setFb(backupFeedback, "Stelle Snapshot wieder her …", false);
      try {
        const res = await api.restoreBackupSnapshot(selectedSnapshotFile, {
          restore_config: chkRestoreConfig.checked,
          restore_alarms: chkRestoreAlarms.checked,
          restore_library_metadata: chkRestoreLibrary.checked,
          restore_statistics: chkRestoreStats.checked,
          dry_run: false,
        });
        const r = res.restored || {};
        setFb(
          backupFeedback,
          `✓ Wiederhergestellt: ${r.albums || 0} Alben, ${r.radio_tiles || 0} Radio-Kacheln, ${r.statistics || 0} Statistiken.`,
          false
        );
        ctx.refreshStatus();
      } catch (err) {
        setFb(backupFeedback, "✗ " + err.message, true);
      }
    });

    document.getElementById("restartPlayerBtn").addEventListener("click", async () => {
      if (!window.confirm("JoniBox Player-Dienst wirklich neu starten?")) return;
      try {
        await api.restartPlayer();
        setFb(maintFeedback, "✓ Player-Neustart ausgelöst.", false);
      } catch (err) {
        setFb(maintFeedback, "✗ " + err.message, true);
      }
    });

    document.getElementById("rebootPiBtn").addEventListener("click", async () => {
      if (!window.confirm("JoniBox Raspberry Pi wirklich komplett neu starten?")) return;
      try {
        await api.rebootDevice();
        setFb(maintFeedback, "✓ Neustart ausgelöst.", false);
      } catch (err) {
        setFb(maintFeedback, "✗ " + err.message, true);
      }
    });
  },
};
