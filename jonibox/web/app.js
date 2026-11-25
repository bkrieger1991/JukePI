/* Plugin-style navigation shell and live status coordinator for JoniBox PWA. */

import { api, captureTokenFromUrl, setApiCallbacks, setToken } from "/web/api.js";
import { homeView } from "/web/views/home.js";
import { announceView } from "/web/views/announce.js";
import { alarmsView } from "/web/views/alarms.js";
import { libraryView } from "/web/views/library.js";
import { settingsView } from "/web/views/settings.js";

// Extensible route registry: adding future tabs only requires appending a view object here.
export const ROUTES = [homeView, announceView, alarmsView, libraryView, settingsView];

const state = {
  activeRoute: "home",
  mountedRoute: null,
  lastStatus: null,
};

const deviceTitle = document.getElementById("deviceTitle");
const connPill = document.getElementById("connPill");
const miniTrackText = document.getElementById("miniTrackText");
const miniModeBadge = document.getElementById("miniModeBadge");
const offlineBanner = document.getElementById("offlineBanner");
const retryConnBtn = document.getElementById("retryConnBtn");
const tokenBanner = document.getElementById("tokenBanner");
const tokenInput = document.getElementById("tokenInput");
const saveTokenBtn = document.getElementById("saveTokenBtn");
const globalAlertBar = document.getElementById("globalAlertBar");
const viewContainer = document.getElementById("viewContainer");
const bottomNav = document.getElementById("bottomNav");

function getCurrentRoute() {
  return ROUTES.find((r) => r.id === state.activeRoute) || ROUTES[0];
}

function renderNav() {
  bottomNav.innerHTML = "";
  ROUTES.forEach((route) => {
    const btn = document.createElement("button");
    btn.type = "button";
    btn.className = "nav-btn" + (route.id === state.activeRoute ? " active" : "");
    btn.dataset.route = route.id;
    btn.innerHTML = `<span class="nav-icon">${route.icon}</span><span class="nav-label">${route.label}</span>`;
    btn.addEventListener("click", () => navigateTo(route.id));
    bottomNav.appendChild(btn);
  });
}

export async function navigateTo(routeId) {
  if (state.mountedRoute && typeof state.mountedRoute.unmount === "function") {
    try {
      state.mountedRoute.unmount();
    } catch (_err) {
      // Ignore view cleanup errors during route switch.
    }
  }
  const target = ROUTES.find((r) => r.id === routeId) || ROUTES[0];
  state.activeRoute = target.id;
  state.mountedRoute = target;
  if (window.location.hash !== `#${target.id}`) {
    history.replaceState({}, "", `#${target.id}`);
  }
  renderNav();
  viewContainer.innerHTML = "";
  await target.mount(viewContainer, {
    lastStatus: state.lastStatus,
    refreshStatus: pollStatus,
    navigateTo,
  });
  if (state.lastStatus && target.onStatus) {
    target.onStatus(state.lastStatus);
  }
}

function renderGlobalAlerts(status) {
  const alarm = status.alarm || {};
  const ann = status.announcement || {};

  if (alarm.state === "ringing" || alarm.state === "snoozed") {
    globalAlertBar.classList.remove("hidden");
    const isSnoozed = alarm.state === "snoozed";
    const text = isSnoozed
      ? `💤 Wecker „${alarm.label || "Wecker"}“ schlummert (klingelt um ${alarm.snooze_until || "--:--"})`
      : `⏰ Wecker „${alarm.label || "Wecker"}“ klingelt gerade!`;
    globalAlertBar.innerHTML = `
      <div><strong>${text}</strong></div>
      <div class="row">
        ${!isSnoozed && alarm.snooze_count < alarm.max_snooze_count ? '<button id="globalSnoozeBtn" type="button" class="btn btn-secondary btn-sm">💤 Schlummern</button>' : ""}
        <button id="globalDismissAlarmBtn" type="button" class="btn btn-success btn-sm">☀️ Wecker aus</button>
      </div>
    `;
    const snoozeBtn = document.getElementById("globalSnoozeBtn");
    if (snoozeBtn) {
      snoozeBtn.addEventListener("click", async () => {
        await api.snoozeAlarm().catch(() => {});
        pollStatus();
      });
    }
    const dismissAlarmBtn = document.getElementById("globalDismissAlarmBtn");
    if (dismissAlarmBtn) {
      dismissAlarmBtn.addEventListener("click", async () => {
        await api.dismissAlarm().catch(() => {});
        pollStatus();
      });
    }
    return;
  }

  if (ann.active) {
    globalAlertBar.classList.remove("hidden");
    globalAlertBar.innerHTML = `
      <div><strong>${ann.icon || "📢"} Durchsage aktiv:</strong> ${ann.text || ""}</div>
      <div class="row">
        <button id="globalDismissAnnBtn" type="button" class="btn btn-danger btn-sm">✕ Durchsage beenden</button>
      </div>
    `;
    const dismissBtn = document.getElementById("globalDismissAnnBtn");
    if (dismissBtn) {
      dismissBtn.addEventListener("click", async () => {
        await api.dismissAnnouncement().catch(() => {});
        pollStatus();
      });
    }
    return;
  }

  globalAlertBar.classList.add("hidden");
  globalAlertBar.innerHTML = "";
}

function updateMiniPlayer(status) {
  deviceTitle.textContent = status.device_name || "JoniBox";
  connPill.textContent = "● Verbunden";
  connPill.className = "pill pill-ok";

  const pb = status.playback || {};
  if (status.is_bedtime) {
    miniModeBadge.textContent = "🛌 Schlafenszeit";
    miniModeBadge.className = "pill pill-warn";
    miniTrackText.textContent = "Wiedergabe pausiert (Ruhezeit)";
  } else if (status.is_playing) {
    miniModeBadge.textContent = pb.is_live ? "🔴 LIVE" : "▶ Wiedergabe";
    miniModeBadge.className = pb.is_live ? "pill pill-danger" : "pill pill-ok";
    miniTrackText.textContent =
      [pb.track_title, pb.track_artist || pb.track_album].filter(Boolean).join(" • ") ||
      "Wiedergabe läuft";
  } else {
    miniModeBadge.textContent = "🟢 Bereit";
    miniModeBadge.className = "pill pill-info";
    miniTrackText.textContent = pb.track_album || "Bereit für eine Kachel";
  }
}

export async function pollStatus() {
  try {
    const status = await api.getStatus();
    state.lastStatus = status;
    offlineBanner.classList.add("hidden");
    updateMiniPlayer(status);
    renderGlobalAlerts(status);
    const current = getCurrentRoute();
    if (current.onStatus) {
      current.onStatus(status);
    }
  } catch (err) {
    connPill.textContent = "⚠️ Getrennt";
    connPill.className = "pill pill-danger";
    if (!String(err.message || "").includes("API-Token")) {
      offlineBanner.classList.remove("hidden");
    }
  }
}

captureTokenFromUrl();

setApiCallbacks({
  onAuthRequired: (visible) => {
    if (visible) {
      tokenBanner.classList.remove("hidden");
    } else {
      tokenBanner.classList.add("hidden");
    }
  },
  onNetworkError: () => {
    offlineBanner.classList.remove("hidden");
  },
  onOnlineRecovered: () => {
    offlineBanner.classList.add("hidden");
  },
});

saveTokenBtn.addEventListener("click", () => {
  setToken(tokenInput.value);
  tokenBanner.classList.add("hidden");
  pollStatus();
  navigateTo(state.activeRoute);
});

retryConnBtn.addEventListener("click", () => {
  pollStatus();
});

if ("serviceWorker" in navigator) {
  navigator.serviceWorker.register("/sw.js", { scope: "/" }).catch(() => {});
}

const initialHash = (window.location.hash || "").replace(/^#/, "").trim();
const startRoute = ROUTES.some((r) => r.id === initialHash) ? initialHash : "home";
navigateTo(startRoute);
pollStatus();
setInterval(pollStatus, 2000);
