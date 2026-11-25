/* Library browse, search, quick-edit, and smartphone NFC tagging tab for JoniBox PWA. */

import { api, buildCoverUrl } from "/web/api.js";

function formatMinutesDe(seconds) {
  const total = Math.max(0, Math.round(Number(seconds || 0)));
  if (total < 60) return `${total} Sek.`;
  const mins = Math.round(total / 60);
  if (mins < 60) return `${mins} Min.`;
  const hrs = Math.floor(mins / 60);
  const rem = mins % 60;
  return rem ? `${hrs} Std. ${rem} Min.` : `${hrs} Std.`;
}

function formatProgressTime(seconds) {
  const total = Math.max(0, Math.floor(Number(seconds || 0)));
  const mins = Math.floor(total / 60);
  const secs = total % 60;
  return `${String(mins).padStart(2, "0")}:${String(secs).padStart(2, "0")}`;
}

export const libraryView = {
  id: "library",
  icon: "📚",
  label: "Bib.",

  async mount(container, ctx) {
    container.innerHTML = `
      <div class="card">
        <div style="display:flex; justify-content:space-between; align-items:center; gap:10px;">
          <h2 style="margin:0;">📚 Bibliothek</h2>
          <button id="libRescanBtn" type="button" class="btn btn-secondary btn-sm">↻ Neu einlesen</button>
        </div>
        <input id="libSearch" type="search" placeholder="Suchen nach Titel, Interpret oder Kachel-ID …" style="margin-top:10px;" />
        <div class="chip-row" style="margin-top:10px;">
          <button type="button" class="chip active" data-filter="all">Alle</button>
          <button type="button" class="chip" data-filter="unassigned" id="chipUnassigned">⚠️ Ohne Kachel (0)</button>
          <button type="button" class="chip" data-filter="album">🎵 Alben</button>
          <button type="button" class="chip" data-filter="audiobook">📖 Hörbücher</button>
          <button type="button" class="chip" data-filter="radio">📻 Radio</button>
        </div>
        <div id="libUnassignedBanner" class="unassigned-banner hidden"></div>
        <div id="libFeedback" class="feedback"></div>
        <div id="libList" style="display:flex; flex-direction:column; gap:10px; margin-top:10px;"></div>
      </div>
    `;

    const libSearch = document.getElementById("libSearch");
    const libList = document.getElementById("libList");
    const libFeedback = document.getElementById("libFeedback");
    const chipUnassigned = document.getElementById("chipUnassigned");
    const unassignedBanner = document.getElementById("libUnassignedBanner");

    let allAlbums = [];
    let activeFilter = "all";
    let activeModal = null;
    let activeNfcAbort = null;
    let activeBoxPollTimer = null;

    function stopActiveScanners() {
      if (activeNfcAbort) {
        try {
          activeNfcAbort.abort();
        } catch (_err) {
          // Ignore abort errors.
        }
        activeNfcAbort = null;
      }
      if (activeBoxPollTimer) {
        clearInterval(activeBoxPollTimer);
        activeBoxPollTimer = null;
      }
    }

    function closeModal() {
      stopActiveScanners();
      if (activeModal) {
        activeModal.remove();
        activeModal = null;
      }
    }

    function updateUnassignedIndicators() {
      const unassignedCount = allAlbums.filter((alb) => !alb.tag_id).length;
      chipUnassigned.textContent = `⚠️ Ohne Kachel (${unassignedCount})`;
      if (unassignedCount > 0 && activeFilter !== "unassigned") {
        unassignedBanner.classList.remove("hidden");
        unassignedBanner.innerHTML = `
          <span>⚠️ ${unassignedCount} ${unassignedCount === 1 ? "Upload wartet" : "Uploads warten"} noch auf eine NFC-Kachel</span>
          <span class="pill pill-warn">Anzeigen →</span>
        `;
      } else {
        unassignedBanner.classList.add("hidden");
        unassignedBanner.innerHTML = "";
      }
    }

    function setFilter(nextFilter) {
      activeFilter = nextFilter;
      container.querySelectorAll("[data-filter]").forEach((c) => {
        c.classList.toggle("active", c.dataset.filter === activeFilter);
      });
      updateUnassignedIndicators();
      renderList();
    }

    unassignedBanner.addEventListener("click", () => setFilter("unassigned"));

    function renderList() {
      const q = libSearch.value.trim().toLowerCase();
      const filtered = allAlbums.filter((alb) => {
        if (activeFilter === "unassigned" && alb.tag_id) return false;
        if (activeFilter === "radio" && alb.media_type !== "radio") return false;
        if (activeFilter === "audiobook" && (!alb.audiobook || alb.media_type === "radio")) return false;
        if (activeFilter === "album" && (alb.audiobook || alb.media_type === "radio")) return false;
        if (!q) return true;
        return (
          (alb.titel || "").toLowerCase().includes(q) ||
          (alb.interpret || "").toLowerCase().includes(q) ||
          (alb.tag_id || "").toLowerCase().includes(q)
        );
      });

      libList.innerHTML = "";
      if (!filtered.length) {
        libList.innerHTML = `<div class="hint">Keine passenden Kacheln gefunden.</div>`;
        return;
      }

      filtered.forEach((alb) => {
        const albumId = alb.id || alb.folder;
        const isRadio = alb.media_type === "radio";
        const typeIcon = isRadio ? "📻" : alb.audiobook ? "📖" : "🎵";
        const badge = isRadio ? "📻 Radio" : alb.audiobook ? "📖 Hörbuch" : "🎵 Album";
        const countInfo = isRadio
          ? `${Math.max(1, alb.station_count || 1)} Sender`
          : `${alb.track_count || 0} Titel`;
        const hasProgress =
          !isRadio &&
          alb.audiobook &&
          (Number(alb.saved_track_index || 0) > 0 || Number(alb.saved_time_pos || 0) > 0);
        const progressText = hasProgress
          ? ` • 🔖 Kapitel ${Number(alb.saved_track_index || 0) + 1} (${formatProgressTime(alb.saved_time_pos)})`
          : "";

        const card = document.createElement("div");
        card.className = "alarm-card lib-card";

        const thumbHtml = alb.has_cover
          ? `<img class="lib-thumb" alt="Cover" loading="lazy" />`
          : `<div class="lib-thumb-placeholder">${typeIcon}</div>`;

        card.innerHTML = `
          <div class="lib-card-main">
            ${thumbHtml}
            <div class="lib-meta">
              <div style="display:flex; justify-content:space-between; align-items:flex-start; gap:8px;">
                <div class="lib-title"></div>
                <span class="pill pill-info">${badge}</span>
              </div>
              <div class="hint"></div>
              <div class="alarm-meta" style="margin-top:4px;"></div>
            </div>
          </div>
          <div class="lib-actions">
            <span class="pill ${alb.tag_id ? "" : "pill-warn"}">${alb.tag_id ? "🏷️ " + alb.tag_id : "⚠️ Keine Kachel"}</span>
            ${!alb.tag_id ? '<button type="button" class="btn btn-warm btn-sm row-auto" data-assign="1">📡 Zuweisen</button>' : ""}
            <button type="button" class="btn btn-secondary btn-sm row-auto" data-edit="1">✏️ Bearbeiten</button>
          </div>
        `;

        card.querySelector(".lib-title").textContent = alb.titel || alb.folder;
        card.querySelector(".hint").textContent = alb.interpret || "";
        card.querySelector(".alarm-meta").textContent = countInfo + progressText;

        const thumbImg = card.querySelector("img.lib-thumb");
        if (thumbImg) {
          thumbImg.src = buildCoverUrl(albumId, alb.cover_url || "");
          thumbImg.addEventListener("error", () => {
            const ph = document.createElement("div");
            ph.className = "lib-thumb-placeholder";
            ph.textContent = typeIcon;
            thumbImg.replaceWith(ph);
          });
        }

        const assignBtn = card.querySelector('[data-assign="1"]');
        if (assignBtn) {
          assignBtn.addEventListener("click", (ev) => {
            ev.stopPropagation();
            openEditModal(alb, { autoStartNfc: true });
          });
        }

        const editBtn = card.querySelector('[data-edit="1"]');
        editBtn.addEventListener("click", (ev) => {
          ev.stopPropagation();
          openEditModal(alb);
        });

        card.addEventListener("click", () => openEditModal(alb));
        libList.appendChild(card);
      });
    }

    function openEditModal(alb, options = {}) {
      closeModal();
      const albumId = alb.id || alb.folder;
      const isRadio = alb.media_type === "radio";
      const typeIcon = isRadio ? "📻" : alb.audiobook ? "📖" : "🎵";
      const supportsWebNfc = "NDEFReader" in window;

      const backdrop = document.createElement("div");
      backdrop.className = "modal-backdrop";
      backdrop.innerHTML = `
        <div class="modal-sheet" role="dialog" aria-modal="true">
          <div class="modal-header">
            <h2 style="margin:0;">✏️ Kachel bearbeiten</h2>
            <button id="editCloseBtn" type="button" class="btn btn-secondary btn-sm row-auto">✕</button>
          </div>

          <div class="edit-cover-row">
            ${
              alb.has_cover
                ? '<img id="editCoverImg" class="edit-cover-preview" alt="Cover" />'
                : `<div id="editCoverPlaceholder" class="lib-thumb-placeholder" style="width:72px;height:72px;flex:0 0 72px;">${typeIcon}</div>`
            }
            <div style="flex:1; min-width:0;">
              <div style="font-weight:700; word-break:break-word;" id="editHeaderTitle"></div>
              <label class="file-label" style="margin-top:6px; padding:8px 10px; font-size:0.88rem;">
                📷 Cover ändern
                <input id="editCoverInput" type="file" accept="image/*" />
              </label>
            </div>
          </div>

          <label class="hint" style="display:block; margin-top:8px;">Titel</label>
          <input id="editTitelInput" type="text" style="margin-top:4px;" />

          <label class="hint" style="display:block; margin-top:8px;">${isRadio ? "Untertitel / Senderinfo" : "Interpret / Sprecher"}</label>
          <input id="editInterpretInput" type="text" style="margin-top:4px;" />

          ${
            !isRadio
              ? `
                <div class="toggle-row" style="margin-top:12px;">
                  <span>📖 Als Hörbuch markieren (Fortschritt speichern)</span>
                  <label class="switch">
                    <input id="editAudiobookToggle" type="checkbox" />
                    <span class="slider"></span>
                  </label>
                </div>
              `
              : ""
          }

          <div class="nfc-panel">
            <div style="display:flex; justify-content:space-between; align-items:center; gap:8px;">
              <strong>📡 NFC-Kachel zuweisen</strong>
              <button id="editClearTagBtn" type="button" class="btn btn-secondary btn-sm row-auto">✕ Lösen</button>
            </div>
            <div class="row" style="margin-top:8px;">
              <input id="editTagInput" type="text" placeholder="Noch keine Kachel zugewiesen (oder UID/Hex eingeben)" />
            </div>
            <div class="row" style="margin-top:8px; flex-wrap:wrap;">
              ${
                supportsWebNfc
                  ? '<button id="editWebNfcBtn" type="button" class="btn btn-primary btn-sm">📱 Kachel ans Handy halten</button>'
                  : ""
              }
              <button id="editBoxTapBtn" type="button" class="btn btn-warm btn-sm">⚡ Kachel auf JoniBox legen</button>
            </div>
            <div id="editNfcStatus" class="nfc-status-box">
              ${
                supportsWebNfc
                  ? "Tipp: Halte eine leere NFC-Kachel direkt an die Rückseite deines Handys."
                  : "Hinweis: Auf diesem Gerät (z. B. iPhone) Kachel auf die JoniBox legen oder Seriennummer einfügen."
              }
            </div>
          </div>

          <div id="editStatsBox" class="stats-summary-box">📊 Lade Hörstatistik …</div>

          ${
            !isRadio
              ? `<button id="editResetProgressBtn" type="button" class="btn btn-secondary btn-sm" style="width:100%; margin-top:10px;">↺ Hörbuch-Fortschritt zurücksetzen</button>`
              : ""
          }

          <div id="editModalFeedback" class="feedback"></div>

          <div class="row" style="margin-top:12px;">
            <button id="editDeleteBtn" type="button" class="btn btn-danger row-auto">🗑️ Löschen</button>
            <button id="editSaveBtn" type="button" class="btn btn-success">💾 Speichern</button>
          </div>
        </div>
      `;

      document.body.appendChild(backdrop);
      activeModal = backdrop;

      const titleInput = backdrop.querySelector("#editTitelInput");
      const interpretInput = backdrop.querySelector("#editInterpretInput");
      const audiobookToggle = backdrop.querySelector("#editAudiobookToggle");
      const tagInput = backdrop.querySelector("#editTagInput");
      const nfcStatus = backdrop.querySelector("#editNfcStatus");
      const modalFeedback = backdrop.querySelector("#editModalFeedback");
      const statsBox = backdrop.querySelector("#editStatsBox");
      const boxTapBtn = backdrop.querySelector("#editBoxTapBtn");
      const webNfcBtn = backdrop.querySelector("#editWebNfcBtn");
      const coverInput = backdrop.querySelector("#editCoverInput");

      backdrop.querySelector("#editHeaderTitle").textContent = alb.titel || alb.folder;
      titleInput.value = alb.titel || "";
      interpretInput.value = alb.interpret || "";
      if (audiobookToggle) audiobookToggle.checked = Boolean(alb.audiobook);
      tagInput.value = alb.tag_id || "";

      const coverImg = backdrop.querySelector("#editCoverImg");
      if (coverImg) {
        coverImg.src = buildCoverUrl(albumId, alb.cover_url || "");
      }

      backdrop.addEventListener("click", (ev) => {
        if (ev.target === backdrop) closeModal();
      });
      backdrop.querySelector("#editCloseBtn").addEventListener("click", closeModal);
      backdrop.querySelector("#editClearTagBtn").addEventListener("click", () => {
        stopActiveScanners();
        tagInput.value = "";
        nfcStatus.textContent = "NFC-Zuordnung im Formular geleert. Mit „Speichern“ übernehmen.";
      });

      api
        .getAlbumStatistics(albumId)
        .then((statsRes) => {
          const aStats = statsRes.album_stats || {};
          const plays = Number(aStats.play_count || 0);
          const listen = formatMinutesDe(aStats.total_listen_seconds || 0);
          statsBox.textContent = `📊 ${plays}x gestartet • ${listen} gehört`;
        })
        .catch(() => {
          statsBox.textContent = "📊 Statistik aktuell nicht verfügbar.";
        });

      async function startWebNfcScan() {
        stopActiveScanners();
        if (!window.isSecureContext) {
          nfcStatus.innerHTML =
            '⚠️ Web NFC benötigt eine vertrauenswürdige HTTPS-Verbindung (<a href="/setup" style="color:#93c5fd;">Zertifikat einrichten</a>) oder nutze „⚡ Kachel auf JoniBox legen“.';
          return;
        }
        try {
          const ndef = new window.NDEFReader();
          activeNfcAbort = new AbortController();
          if (webNfcBtn) webNfcBtn.textContent = "📡 Bitte Kachel ans Handy halten …";
          nfcStatus.textContent = "Warte auf NFC-Kachel am Smartphone …";

          ndef.onreading = (event) => {
            const serial = String(event.serialNumber || "").trim();
            if (!serial) {
              nfcStatus.textContent = "⚠️ Kachel erkannt, aber keine Seriennummer gelesen.";
              return;
            }
            tagInput.value = serial;
            nfcStatus.textContent = `✓ NFC-Seriennummer gelesen: ${serial} (wird beim Speichern umgerechnet)`;
            if (webNfcBtn) webNfcBtn.textContent = "📱 Kachel ans Handy halten";
            stopActiveScanners();
          };
          ndef.onreadingerror = () => {
            nfcStatus.textContent = "⚠️ Kachel konnte nicht gelesen werden – bitte erneut anhalten.";
          };

          await ndef.scan({ signal: activeNfcAbort.signal });
        } catch (err) {
          if (err && err.name === "AbortError") return;
          if (webNfcBtn) webNfcBtn.textContent = "📱 Kachel ans Handy halten";
          nfcStatus.textContent = `⚠️ Web NFC nicht gestartet: ${err.message || err}`;
          stopActiveScanners();
        }
      }

      async function toggleBoxTapPoll() {
        if (activeBoxPollTimer) {
          stopActiveScanners();
          boxTapBtn.textContent = "⚡ Kachel auf JoniBox legen";
          nfcStatus.textContent = "JoniBox-Abfrage gestoppt.";
          return;
        }
        stopActiveScanners();
        boxTapBtn.textContent = "⏳ Warte auf Kachel auf Box (Abbrechen)";
        nfcStatus.textContent = "Lege jetzt die neue Kachel auf die JoniBox …";

        let baselineTag = null;
        try {
          const initial = await api.getLastUnknownTag();
          if (initial && initial.tag_id && !alb.tag_id) {
            tagInput.value = initial.tag_id;
            nfcStatus.textContent = `✓ Zuletzt gescannte Kachel übernommen: ${initial.tag_id}`;
            boxTapBtn.textContent = "⚡ Kachel auf JoniBox legen";
            return;
          }
          baselineTag = initial ? initial.tag_id : null;
        } catch (_err) {
          baselineTag = null;
        }

        let attempts = 0;
        activeBoxPollTimer = setInterval(async () => {
          attempts += 1;
          if (attempts > 75) {
            stopActiveScanners();
            boxTapBtn.textContent = "⚡ Kachel auf JoniBox legen";
            nfcStatus.textContent = "Zeitüberschreitung beim Warten auf die JoniBox.";
            return;
          }
          try {
            const res = await api.getLastUnknownTag();
            const found = res && res.tag_id ? String(res.tag_id).trim() : "";
            if (found && (found !== baselineTag || attempts >= 1)) {
              tagInput.value = found;
              nfcStatus.textContent = `✓ Kachel von JoniBox übernommen: ${found}`;
              boxTapBtn.textContent = "⚡ Kachel auf JoniBox legen";
              stopActiveScanners();
            }
          } catch (_err) {
            // Keep polling on brief hiccup.
          }
        }, 800);
      }

      if (webNfcBtn) {
        webNfcBtn.addEventListener("click", startWebNfcScan);
      }
      boxTapBtn.addEventListener("click", toggleBoxTapPoll);

      coverInput.addEventListener("change", async () => {
        const file = coverInput.files && coverInput.files[0];
        if (!file) return;
        modalFeedback.textContent = "Lade Cover hoch …";
        modalFeedback.className = "feedback";
        try {
          const res = await api.uploadAlbumCover(albumId, file);
          const updated = res.album || {};
          const previewUrl = buildCoverUrl(albumId, updated.cover_url || String(Date.now()));
          const existingImg = backdrop.querySelector("#editCoverImg");
          if (existingImg) {
            existingImg.src = previewUrl;
          } else {
            const ph = backdrop.querySelector("#editCoverPlaceholder");
            if (ph) {
              const img = document.createElement("img");
              img.id = "editCoverImg";
              img.className = "edit-cover-preview";
              img.alt = "Cover";
              img.src = previewUrl;
              ph.replaceWith(img);
            }
          }
          modalFeedback.textContent = "✓ Cover aktualisiert!";
          modalFeedback.className = "feedback ok";
          await loadLibrary();
        } catch (err) {
          modalFeedback.textContent = "✗ " + err.message;
          modalFeedback.className = "feedback err";
        }
      });

      const resetProgBtn = backdrop.querySelector("#editResetProgressBtn");
      if (resetProgBtn) {
        resetProgBtn.addEventListener("click", async () => {
          if (!window.confirm(`Hörbuch-Fortschritt für „${alb.titel || alb.folder}“ auf Anfang zurücksetzen?`)) {
            return;
          }
          try {
            await api.resetAlbumProgress(albumId);
            modalFeedback.textContent = "✓ Fortschritt auf Track 1 (00:00) zurückgesetzt.";
            modalFeedback.className = "feedback ok";
            await loadLibrary();
            ctx.refreshStatus();
          } catch (err) {
            modalFeedback.textContent = "✗ " + err.message;
            modalFeedback.className = "feedback err";
          }
        });
      }

      backdrop.querySelector("#editSaveBtn").addEventListener("click", async () => {
        const payload = {
          titel: titleInput.value.trim(),
          interpret: interpretInput.value.trim(),
          tag_id: tagInput.value.trim(),
        };
        if (audiobookToggle) {
          payload.audiobook = Boolean(audiobookToggle.checked);
        }
        if (!payload.titel) {
          modalFeedback.textContent = "✗ Bitte einen Titel eingeben.";
          modalFeedback.className = "feedback err";
          return;
        }
        modalFeedback.textContent = "Speichere …";
        modalFeedback.className = "feedback";
        try {
          await api.updateAlbum(albumId, payload);
          closeModal();
          libFeedback.textContent = `✓ „${payload.titel}“ gespeichert.`;
          libFeedback.className = "feedback ok";
          await loadLibrary();
          ctx.refreshStatus();
        } catch (err) {
          if (err.status === 409) {
            const conflictTitle = (err.data && err.data.conflict_titel) || "einem anderen Album";
            if (
              window.confirm(
                `Diese NFC-Kachel ist bereits „${conflictTitle}“ zugewiesen. Zuordnung dort lösen und hier zuweisen?`
              )
            ) {
              try {
                await api.updateAlbum(albumId, { ...payload, force_reassign: true });
                closeModal();
                libFeedback.textContent = `✓ „${payload.titel}“ gespeichert und Kachel neu zugewiesen.`;
                libFeedback.className = "feedback ok";
                await loadLibrary();
                ctx.refreshStatus();
                return;
              } catch (retryErr) {
                modalFeedback.textContent = "✗ " + retryErr.message;
                modalFeedback.className = "feedback err";
                return;
              }
            }
          }
          modalFeedback.textContent = "✗ " + err.message;
          modalFeedback.className = "feedback err";
        }
      });

      backdrop.querySelector("#editDeleteBtn").addEventListener("click", async () => {
        if (!window.confirm(`„${alb.titel || alb.folder}“ wirklich von der JoniBox löschen?`)) return;
        try {
          await api.deleteAlbum(albumId);
          closeModal();
          libFeedback.textContent = `✓ „${alb.titel || alb.folder}“ gelöscht.`;
          libFeedback.className = "feedback ok";
          await loadLibrary();
          ctx.refreshStatus();
        } catch (err) {
          modalFeedback.textContent = "✗ " + err.message;
          modalFeedback.className = "feedback err";
        }
      });

      if (options.autoStartNfc && supportsWebNfc && window.isSecureContext) {
        startWebNfcScan();
      }
    }

    async function loadLibrary() {
      try {
        const res = await api.getLibrary();
        allAlbums = res.albums || [];
        updateUnassignedIndicators();
        renderList();
      } catch (err) {
        libFeedback.textContent = "✗ " + err.message;
        libFeedback.className = "feedback err";
      }
    }

    container.querySelectorAll("[data-filter]").forEach((chip) => {
      chip.addEventListener("click", () => setFilter(chip.dataset.filter));
    });

    libSearch.addEventListener("input", renderList);

    document.getElementById("libRescanBtn").addEventListener("click", async () => {
      try {
        await api.rescanLibrary();
        libFeedback.textContent = "✓ Bibliothek neu eingelesen.";
        libFeedback.className = "feedback ok";
        await loadLibrary();
        ctx.refreshStatus();
      } catch (err) {
        libFeedback.textContent = "✗ " + err.message;
        libFeedback.className = "feedback err";
      }
    });

    this.unmount = () => {
      closeModal();
    };

    await loadLibrary();
  },
};
