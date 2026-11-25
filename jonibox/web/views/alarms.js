/* Smartphone-style alarm clock management tab (unlimited alarms, weekdays, local MP3s). */

import { api } from "/web/api.js";

const DAY_LABELS = ["Mo", "Di", "Mi", "Do", "Fr", "Sa", "So"];

export const alarmsView = {
  id: "alarms",
  icon: "⏰",
  label: "Wecker",

  async mount(container, ctx) {
    container.innerHTML = `
      <div class="card">
        <div style="display:flex; justify-content:space-between; align-items:center; gap:10px;">
          <h2 style="margin:0;">⏰ Wecker</h2>
          <button id="newAlarmBtn" type="button" class="btn btn-primary btn-sm">+ Neuer Wecker</button>
        </div>
        <p class="hint" style="margin-top:6px;">
          Lokale Wecktöne werden aus dem Ordner <code>Alarms/</code> geladen (mit Gong-Fallback, falls leer).
        </p>
        <div id="alarmsFeedback" class="feedback"></div>
        <div id="alarmsList" style="display:flex; flex-direction:column; gap:10px; margin-top:10px;"></div>
      </div>

      <div id="alarmEditorModal" class="modal-backdrop hidden">
        <div class="modal-sheet">
          <div style="display:flex; justify-content:space-between; align-items:center;">
            <h2 id="editorTitle" style="margin:0;">Neuer Wecker</h2>
            <button id="closeEditorBtn" type="button" class="btn btn-secondary btn-sm">✕</button>
          </div>

          <div style="margin-top:12px;">
            <label class="hint">Uhrzeit</label>
            <input id="edTime" type="time" value="07:00" style="font-size:1.35rem; font-weight:700;" />
          </div>

          <div style="margin-top:10px;">
            <label class="hint">Bezeichnung</label>
            <input id="edLabel" type="text" maxlength="60" placeholder="z. B. Schultag" />
          </div>

          <div style="margin-top:12px;">
            <label class="hint">Wiederholung</label>
            <div class="chip-row" style="margin-top:6px;">
              <button type="button" class="chip" data-preset="once">Einmalig</button>
              <button type="button" class="chip" data-preset="daily">Täglich</button>
              <button type="button" class="chip" data-preset="weekdays">Mo–Fr</button>
              <button type="button" class="chip" data-preset="weekend">Wochenende</button>
            </div>
            <div id="dayPills" style="display:flex; justify-content:space-between; gap:4px; margin-top:10px;"></div>
          </div>

          <div style="margin-top:12px;">
            <label class="hint">Weckton (Alarms/)</label>
            <select id="edSound"></select>
          </div>

          <div style="margin-top:12px;">
            <label class="hint">Ziel-Lautstärke: <strong id="edVolVal">55%</strong></label>
            <input id="edVol" type="range" min="5" max="100" step="5" value="55" />
          </div>

          <div style="margin-top:10px;">
            <label class="hint">Sanftes Einblenden: <strong id="edFadeVal">30 s</strong></label>
            <input id="edFade" type="range" min="0" max="120" step="5" value="30" />
          </div>

          <div class="grid-2" style="margin-top:10px;">
            <div>
              <label class="hint">Schlummern (Min)</label>
              <input id="edSnooze" type="number" min="1" max="30" value="5" />
            </div>
            <div>
              <label class="hint">Max. Schlummern</label>
              <input id="edMaxSnooze" type="number" min="0" max="10" value="3" />
            </div>
          </div>

          <div style="margin-top:10px;">
            <label class="hint">Auto-Stopp nach (Minuten)</label>
            <input id="edAutoStop" type="number" min="1" max="60" value="15" />
          </div>

          <label class="toggle-row">
            <span>Auch während Schlafenszeit klingeln</span>
            <input id="edBypassBedtime" type="checkbox" checked />
          </label>

          <div id="editorFeedback" class="feedback"></div>

          <div class="row" style="margin-top:14px;">
            <button id="saveAlarmBtn" type="button" class="btn btn-success">✓ Speichern</button>
          </div>
        </div>
      </div>
    `;

    const alarmsList = document.getElementById("alarmsList");
    const alarmsFeedback = document.getElementById("alarmsFeedback");
    const modal = document.getElementById("alarmEditorModal");
    const editorTitle = document.getElementById("editorTitle");
    const edTime = document.getElementById("edTime");
    const edLabel = document.getElementById("edLabel");
    const dayPills = document.getElementById("dayPills");
    const edSound = document.getElementById("edSound");
    const edVol = document.getElementById("edVol");
    const edVolVal = document.getElementById("edVolVal");
    const edFade = document.getElementById("edFade");
    const edFadeVal = document.getElementById("edFadeVal");
    const edSnooze = document.getElementById("edSnooze");
    const edMaxSnooze = document.getElementById("edMaxSnooze");
    const edAutoStop = document.getElementById("edAutoStop");
    const edBypassBedtime = document.getElementById("edBypassBedtime");
    const editorFeedback = document.getElementById("editorFeedback");

    let availableSounds = [];
    let editingId = null;
    let selectedDays = new Set([0, 1, 2, 3, 4]);

    function setFb(el, msg, isErr) {
      el.textContent = msg || "";
      el.className = "feedback " + (msg ? (isErr ? "err" : "ok") : "");
    }

    function renderDayPills() {
      dayPills.innerHTML = "";
      DAY_LABELS.forEach((lbl, idx) => {
        const btn = document.createElement("button");
        btn.type = "button";
        btn.className = "day-pill" + (selectedDays.has(idx) ? " active" : "");
        btn.textContent = lbl;
        btn.addEventListener("click", () => {
          if (selectedDays.has(idx)) selectedDays.delete(idx);
          else selectedDays.add(idx);
          renderDayPills();
        });
        dayPills.appendChild(btn);
      });
    }

    modal.querySelectorAll("[data-preset]").forEach((btn) => {
      btn.addEventListener("click", () => {
        const preset = btn.dataset.preset;
        if (preset === "once") selectedDays = new Set();
        else if (preset === "daily") selectedDays = new Set([0, 1, 2, 3, 4, 5, 6]);
        else if (preset === "weekdays") selectedDays = new Set([0, 1, 2, 3, 4]);
        else if (preset === "weekend") selectedDays = new Set([5, 6]);
        renderDayPills();
      });
    });

    edVol.addEventListener("input", () => { edVolVal.textContent = `${edVol.value}%`; });
    edFade.addEventListener("input", () => { edFadeVal.textContent = `${edFade.value} s`; });

    function populateSoundDropdown(currentSound) {
      edSound.innerHTML = "";
      if (!availableSounds.length) {
        const opt = document.createElement("option");
        opt.value = "";
        opt.textContent = "Standard-Gong (Alarms/ noch leer)";
        edSound.appendChild(opt);
      } else {
        availableSounds.forEach((s) => {
          const opt = document.createElement("option");
          opt.value = s.filename;
          opt.textContent = `🎵 ${s.label} (${s.filename})`;
          edSound.appendChild(opt);
        });
      }
      if (currentSound) {
        edSound.value = currentSound;
      }
    }

    function openEditor(alarm) {
      editingId = alarm ? alarm.id : null;
      editorTitle.textContent = alarm ? "Wecker bearbeiten" : "Neuer Wecker";
      edTime.value = alarm ? alarm.time : "07:00";
      edLabel.value = alarm ? alarm.label : "Schultag";
      selectedDays = new Set(alarm ? alarm.weekdays || [] : [0, 1, 2, 3, 4]);
      renderDayPills();
      populateSoundDropdown(alarm ? alarm.sound : "");
      edVol.value = String(alarm ? alarm.target_volume : 55);
      edVolVal.textContent = `${edVol.value}%`;
      edFade.value = String(alarm ? alarm.fade_in_seconds : 30);
      edFadeVal.textContent = `${edFade.value} s`;
      edSnooze.value = String(alarm ? alarm.snooze_minutes : 5);
      edMaxSnooze.value = String(alarm ? alarm.max_snooze_count : 3);
      edAutoStop.value = String(alarm ? alarm.auto_stop_minutes : 15);
      edBypassBedtime.checked = alarm ? alarm.bypass_bedtime !== false : true;
      setFb(editorFeedback, "", false);
      modal.classList.remove("hidden");
    }

    document.getElementById("newAlarmBtn").addEventListener("click", () => openEditor(null));
    document.getElementById("closeEditorBtn").addEventListener("click", () => modal.classList.add("hidden"));

    async function loadAlarms() {
      try {
        const [alarmsRes, soundsRes] = await Promise.all([api.getAlarms(), api.getAlarmSounds()]);
        availableSounds = soundsRes.sounds || [];
        const alarms = alarmsRes.alarms || [];
        alarmsList.innerHTML = "";

        if (!alarms.length) {
          alarmsList.innerHTML = `<div class="hint">Noch keine Wecker angelegt. Tippe oben auf „+ Neuer Wecker“.</div>`;
          return;
        }

        alarms.forEach((alarm) => {
          const card = document.createElement("div");
          card.className = "alarm-card";
          card.innerHTML = `
            <div class="alarm-card-top">
              <div>
                <div class="alarm-time">${alarm.time}</div>
                <div style="font-weight:600;"></div>
                <div class="alarm-meta"></div>
              </div>
              <label class="switch">
                <input type="checkbox" ${alarm.enabled ? "checked" : ""} />
                <span class="slider"></span>
              </label>
            </div>
            <div class="row" style="margin-top:2px;">
              <button type="button" class="btn btn-secondary btn-sm" data-act="test">▶ Anhören</button>
              <button type="button" class="btn btn-secondary btn-sm" data-act="edit">✏️ Bearbeiten</button>
              <button type="button" class="btn btn-danger btn-sm" data-act="del">🗑️</button>
            </div>
          `;
          card.querySelector(".alarm-card-top > div > div:nth-child(2)").textContent = alarm.label;
          card.querySelector(".alarm-meta").textContent =
            `${alarm.repeat_summary || "Einmalig"} • 🎵 ${alarm.sound_label || "Standard-Gong"} • 🔊 ${alarm.target_volume}%`;

          const toggleInput = card.querySelector('input[type="checkbox"]');
          toggleInput.addEventListener("change", async () => {
            try {
              await api.toggleAlarm(alarm.id, toggleInput.checked);
              setFb(alarmsFeedback, `Wecker „${alarm.label}“ ${toggleInput.checked ? "aktiviert" : "deaktiviert"}.`, false);
              ctx.refreshStatus();
            } catch (err) {
              toggleInput.checked = !toggleInput.checked;
              setFb(alarmsFeedback, "✗ " + err.message, true);
            }
          });

          card.querySelector('[data-act="test"]').addEventListener("click", async () => {
            try {
              await api.testAlarm(alarm.id);
              setFb(alarmsFeedback, `▶ Testwecker „${alarm.label}“ gestartet!`, false);
              ctx.refreshStatus();
            } catch (err) {
              setFb(alarmsFeedback, "✗ " + err.message, true);
            }
          });

          card.querySelector('[data-act="edit"]').addEventListener("click", () => openEditor(alarm));

          card.querySelector('[data-act="del"]').addEventListener("click", async () => {
            try {
              await api.deleteAlarm(alarm.id);
              setFb(alarmsFeedback, `Wecker „${alarm.label}“ gelöscht.`, false);
              await loadAlarms();
              ctx.refreshStatus();
            } catch (err) {
              setFb(alarmsFeedback, "✗ " + err.message, true);
            }
          });

          alarmsList.appendChild(card);
        });
      } catch (err) {
        setFb(alarmsFeedback, "✗ " + err.message, true);
      }
    }

    document.getElementById("saveAlarmBtn").addEventListener("click", async () => {
      const payload = {
        time: edTime.value || "07:00",
        label: edLabel.value.trim() || "Wecker",
        weekdays: Array.from(selectedDays).sort((a, b) => a - b),
        sound: edSound.value || "",
        target_volume: Number(edVol.value),
        fade_in_seconds: Number(edFade.value),
        snooze_minutes: Number(edSnooze.value) || 5,
        max_snooze_count: Number(edMaxSnooze.value),
        auto_stop_minutes: Number(edAutoStop.value) || 15,
        bypass_bedtime: Boolean(edBypassBedtime.checked),
        enabled: true,
      };
      try {
        if (editingId) {
          await api.updateAlarm(editingId, payload);
        } else {
          await api.createAlarm(payload);
        }
        modal.classList.add("hidden");
        setFb(alarmsFeedback, "✓ Wecker gespeichert!", false);
        await loadAlarms();
        ctx.refreshStatus();
      } catch (err) {
        setFb(editorFeedback, "✗ " + err.message, true);
      }
    });

    await loadAlarms();
  },
};
