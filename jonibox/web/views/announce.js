/* Parent smartphone announcements tab (presets, TTS, MediaRecorder & file upload). */

import { api } from "/web/api.js";

export const announceView = {
  id: "announce",
  icon: "📢",
  label: "Durchs.",

  async mount(container, ctx) {
    container.innerHTML = `
      <div class="card">
        <h2>⚡ Schnell-Durchsagen</h2>
        <div id="presetGrid" class="preset-grid">
          <div class="hint">Lade Schnell-Durchsagen …</div>
        </div>
      </div>

      <div class="card">
        <h2>💬 Freitext vorlesen</h2>
        <textarea id="ttsText" rows="3" maxlength="200" placeholder="z. B. Oma und Opa sind da!"></textarea>
        <div class="row">
          <select id="ttsIcon" class="row-auto" style="width: 90px;">
            <option value="📢">📢</option>
            <option value="🍽️">🍽️</option>
            <option value="🦷">🦷</option>
            <option value="🛏️">🛏️</option>
            <option value="👋">👋</option>
            <option value="❤️">❤️</option>
          </select>
          <button id="sendTtsBtn" type="button" class="btn btn-primary">📢 Durchsage senden</button>
        </div>
        <label class="toggle-row">
          <span>Vorherige Wiedergabe danach fortsetzen</span>
          <input id="resumeCheckbox" type="checkbox" checked />
        </label>
        <div id="ttsFeedback" class="feedback"></div>
      </div>

      <div class="card">
        <h2>🎙️ Sprachnachricht aufnehmen</h2>
        <p class="hint">Direktaufnahme im Browser (über HTTPS) oder Audio-Datei / Handy-Aufnahme senden.</p>
        <input id="voiceCaption" type="text" maxlength="200" placeholder="Optionale Anzeige-Nachricht" />
        <div class="row">
          <button id="recordBtn" type="button" class="btn btn-warm">🎙️ Aufnahme starten</button>
          <button id="sendVoiceBtn" type="button" class="btn btn-success hidden">🚀 Senden</button>
        </div>
        <label class="file-label">
          📁 Audio aufnehmen / Datei wählen (.wav, .mp3, .ogg, .webm, .m4a)
          <input id="audioFileInput" type="file" accept="audio/*" capture />
        </label>
        <div id="voiceFeedback" class="feedback"></div>
      </div>
    `;

    const presetGrid = document.getElementById("presetGrid");
    const ttsText = document.getElementById("ttsText");
    const ttsIcon = document.getElementById("ttsIcon");
    const resumeCheckbox = document.getElementById("resumeCheckbox");
    const sendTtsBtn = document.getElementById("sendTtsBtn");
    const ttsFeedback = document.getElementById("ttsFeedback");
    const voiceCaption = document.getElementById("voiceCaption");
    const recordBtn = document.getElementById("recordBtn");
    const sendVoiceBtn = document.getElementById("sendVoiceBtn");
    const audioFileInput = document.getElementById("audioFileInput");
    const voiceFeedback = document.getElementById("voiceFeedback");

    let mediaRecorder = null;
    let recordedChunks = [];
    let recordedBlob = null;
    let recordedExt = ".webm";

    function setFb(el, msg, isErr) {
      el.textContent = msg || "";
      el.className = "feedback " + (msg ? (isErr ? "err" : "ok") : "");
    }

    async function triggerTts(text, icon, presetId) {
      setFb(ttsFeedback, "Sende Durchsage …", false);
      try {
        await api.sendTts({
          text,
          icon,
          preset_id: presetId || null,
          resume_playback: Boolean(resumeCheckbox.checked),
        });
        setFb(ttsFeedback, "✓ Durchsage auf JoniBox gestartet!", false);
        ctx.refreshStatus();
      } catch (err) {
        setFb(ttsFeedback, "✗ " + err.message, true);
      }
    }

    try {
      const data = await api.getPresets();
      const presets = data.presets || [];
      presetGrid.innerHTML = "";
      presets.forEach((preset) => {
        const btn = document.createElement("button");
        btn.type = "button";
        btn.className = "btn preset-btn";
        btn.innerHTML = `<span style="font-size:1.35rem;"></span><span></span>`;
        btn.children[0].textContent = preset.icon || "📢";
        btn.children[1].textContent = preset.label || preset.text;
        btn.addEventListener("click", () => triggerTts(preset.text, preset.icon, preset.id));
        presetGrid.appendChild(btn);
      });
    } catch (err) {
      presetGrid.innerHTML = `<div class="hint">Schnell-Durchsagen konnten nicht geladen werden.</div>`;
    }

    sendTtsBtn.addEventListener("click", () => {
      const text = ttsText.value.trim();
      if (!text) {
        setFb(ttsFeedback, "Bitte zuerst einen Text eingeben.", true);
        return;
      }
      triggerTts(text, ttsIcon.value, null);
    });

    async function uploadAudio(blobOrFile, filename) {
      setFb(voiceFeedback, "Übertrage Sprachnachricht …", false);
      const form = new FormData();
      form.append("file", blobOrFile, filename);
      form.append("text", voiceCaption.value.trim());
      form.append("icon", "🎙️");
      form.append("resume_playback", resumeCheckbox.checked ? "true" : "false");
      try {
        await api.sendAudio(form);
        setFb(voiceFeedback, "✓ Sprachnachricht wird abgespielt!", false);
        recordedBlob = null;
        sendVoiceBtn.classList.add("hidden");
        ctx.refreshStatus();
      } catch (err) {
        setFb(voiceFeedback, "✗ " + err.message, true);
      }
    }

    audioFileInput.addEventListener("change", () => {
      const file = audioFileInput.files && audioFileInput.files[0];
      if (!file) return;
      uploadAudio(file, file.name || "sprachnachricht.m4a");
      audioFileInput.value = "";
    });

    if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia || typeof MediaRecorder === "undefined") {
      recordBtn.disabled = true;
      recordBtn.textContent = "🎙️ Direktaufnahme benötigt HTTPS (unten Datei nutzen)";
    } else {
      recordBtn.addEventListener("click", async () => {
        if (mediaRecorder && mediaRecorder.state === "recording") {
          mediaRecorder.stop();
          recordBtn.textContent = "🎙️ Neu aufnehmen";
          recordBtn.className = "btn btn-warm";
          return;
        }
        try {
          const stream = await navigator.mediaDevices.getUserMedia({ audio: true });
          recordedChunks = [];
          recordedBlob = null;
          sendVoiceBtn.classList.add("hidden");
          const mime = MediaRecorder.isTypeSupported("audio/webm") ? "audio/webm" : "";
          mediaRecorder = mime ? new MediaRecorder(stream, { mimeType: mime }) : new MediaRecorder(stream);
          recordedExt = (mediaRecorder.mimeType || "").includes("ogg")
            ? ".ogg"
            : (mediaRecorder.mimeType || "").includes("mp4")
            ? ".m4a"
            : ".webm";
          mediaRecorder.ondataavailable = (ev) => {
            if (ev.data && ev.data.size > 0) recordedChunks.push(ev.data);
          };
          mediaRecorder.onstop = () => {
            stream.getTracks().forEach((t) => t.stop());
            recordedBlob = new Blob(recordedChunks, { type: mediaRecorder.mimeType || "audio/webm" });
            sendVoiceBtn.classList.remove("hidden");
            setFb(voiceFeedback, "Aufnahme bereit – jetzt auf Senden tippen.", false);
          };
          mediaRecorder.start();
          recordBtn.textContent = "⏹️ Aufnahme stoppen";
          recordBtn.className = "btn btn-danger";
          setFb(voiceFeedback, "Aufnahme läuft …", false);
        } catch (err) {
          setFb(voiceFeedback, "Mikrofon nicht verfügbar – nutze den Button darunter.", true);
        }
      });

      sendVoiceBtn.addEventListener("click", () => {
        if (!recordedBlob) return;
        uploadAudio(recordedBlob, "aufnahme" + recordedExt);
      });
    }
  },
};
