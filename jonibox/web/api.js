/* API client, token persistence, and typed endpoint helpers for JoniBox PWA. */

const TOKEN_KEY = "jonibox_api_token";
let onAuthRequiredHandler = null;
let onNetworkErrorHandler = null;
let onOnlineRecoveredHandler = null;

export function captureTokenFromUrl() {
  const params = new URLSearchParams(window.location.search);
  const urlToken = params.get("token");
  if (urlToken) {
    localStorage.setItem(TOKEN_KEY, urlToken.trim());
    params.delete("token");
    const cleanQuery = params.toString();
    const cleanUrl =
      window.location.pathname +
      (cleanQuery ? "?" + cleanQuery : "") +
      window.location.hash;
    window.history.replaceState({}, "", cleanUrl);
  }
}

export function getToken() {
  return (localStorage.getItem(TOKEN_KEY) || "").trim();
}

export function setToken(token) {
  localStorage.setItem(TOKEN_KEY, String(token || "").trim());
}

export function setApiCallbacks({ onAuthRequired, onNetworkError, onOnlineRecovered }) {
  onAuthRequiredHandler = onAuthRequired || null;
  onNetworkErrorHandler = onNetworkError || null;
  onOnlineRecoveredHandler = onOnlineRecovered || null;
}

export function authHeaders(extra = {}) {
  const headers = Object.assign({}, extra);
  const token = getToken();
  if (token) {
    headers["X-API-Token"] = token;
  }
  return headers;
}

export async function apiFetch(url, options = {}) {
  const opts = Object.assign({}, options);
  opts.headers = authHeaders(opts.headers);

  let resp;
  try {
    resp = await fetch(url, opts);
  } catch (err) {
    if (onNetworkErrorHandler) onNetworkErrorHandler(err);
    throw new Error("JoniBox nicht erreichbar.");
  }

  if (onOnlineRecoveredHandler) onOnlineRecoveredHandler();

  if (resp.status === 401) {
    if (onAuthRequiredHandler) onAuthRequiredHandler(true);
    const err = new Error("API-Token erforderlich oder ungültig.");
    err.status = 401;
    err.data = {};
    throw err;
  }

  const data = await resp.json().catch(() => ({}));
  if (!resp.ok) {
    const err = new Error(data.detail || `HTTP ${resp.status}`);
    err.status = resp.status;
    err.data = data;
    throw err;
  }
  if (onAuthRequiredHandler) onAuthRequiredHandler(false);
  return data;
}

export function buildCoverUrl(albumId, coverUrlOrVersion = "") {
  const basePath = `/api/library/${encodeURIComponent(albumId)}/cover`;
  const params = new URLSearchParams();
  const raw = String(coverUrlOrVersion || "").trim();
  if (raw) {
    const qIdx = raw.indexOf("?");
    if (qIdx >= 0) {
      const parsed = new URLSearchParams(raw.slice(qIdx + 1));
      const v = parsed.get("v");
      if (v) params.set("v", v);
    } else {
      params.set("v", raw);
    }
  }
  const token = getToken();
  if (token) {
    params.set("token", token);
  }
  const qs = params.toString();
  return qs ? `${basePath}?${qs}` : basePath;
}

export const api = {
  getStatus: () => apiFetch("/api/status"),
  getLastUnknownTag: () => apiFetch("/api/status/last-unknown-tag"),
  getSettings: () => apiFetch("/api/settings"),
  updateSettings: (payload) =>
    apiFetch("/api/settings", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(payload),
    }),
  getLibrary: () => apiFetch("/api/library"),
  rescanLibrary: () => apiFetch("/api/library/rescan", { method: "POST" }),
  getAlbumStatistics: (albumId) =>
    apiFetch(`/api/library/${encodeURIComponent(albumId)}/statistics`),
  updateAlbum: (albumId, payload) =>
    apiFetch(`/api/library/${encodeURIComponent(albumId)}`, {
      method: "PATCH",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(payload),
    }),
  uploadAlbumCover: (albumId, file) => {
    const formData = new FormData();
    formData.append("file", file);
    return apiFetch(`/api/library/${encodeURIComponent(albumId)}/cover`, {
      method: "PUT",
      body: formData,
    });
  },
  resetAlbumProgress: (albumId) =>
    apiFetch(`/api/library/${encodeURIComponent(albumId)}/reset-progress`, {
      method: "POST",
    }),
  deleteAlbum: (albumId) =>
    apiFetch(`/api/library/${encodeURIComponent(albumId)}`, { method: "DELETE" }),
  getPresets: () => apiFetch("/api/announce/presets"),
  sendTts: (payload) =>
    apiFetch("/api/announce/tts", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(payload),
    }),
  sendAudio: (formData) =>
    apiFetch("/api/announce/audio", {
      method: "POST",
      body: formData,
    }),
  dismissAnnouncement: () => apiFetch("/api/announce/dismiss", { method: "POST" }),
  getAlarms: () => apiFetch("/api/alarms"),
  getAlarmSounds: () => apiFetch("/api/alarms/sounds"),
  createAlarm: (payload) =>
    apiFetch("/api/alarms", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(payload),
    }),
  updateAlarm: (alarmId, payload) =>
    apiFetch(`/api/alarms/${encodeURIComponent(alarmId)}`, {
      method: "PUT",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(payload),
    }),
  deleteAlarm: (alarmId) =>
    apiFetch(`/api/alarms/${encodeURIComponent(alarmId)}`, { method: "DELETE" }),
  toggleAlarm: (alarmId, enabled) =>
    apiFetch(`/api/alarms/${encodeURIComponent(alarmId)}/toggle`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(enabled === undefined ? {} : { enabled: Boolean(enabled) }),
    }),
  testAlarm: (alarmId) =>
    apiFetch(`/api/alarms/${encodeURIComponent(alarmId)}/test`, { method: "POST" }),
  snoozeAlarm: () => apiFetch("/api/alarms/snooze", { method: "POST" }),
  dismissAlarm: () => apiFetch("/api/alarms/dismiss", { method: "POST" }),
  restartPlayer: () => apiFetch("/api/system/restart-player", { method: "POST" }),
  rebootDevice: () => apiFetch("/api/system/reboot", { method: "POST" }),
  downloadBackupSnapshot: async () => {
    let resp;
    try {
      resp = await fetch("/api/backup/snapshot", { headers: authHeaders() });
    } catch (err) {
      if (onNetworkErrorHandler) onNetworkErrorHandler(err);
      throw new Error("JoniBox nicht erreichbar.");
    }
    if (resp.status === 401) {
      if (onAuthRequiredHandler) onAuthRequiredHandler(true);
      throw new Error("API-Token erforderlich oder ungültig.");
    }
    if (!resp.ok) {
      const data = await resp.json().catch(() => ({}));
      throw new Error(data.detail || `HTTP ${resp.status}`);
    }
    const cd = resp.headers.get("Content-Disposition") || "";
    const match = cd.match(/filename="?([^";]+)"?/i);
    const filename = match ? match[1] : "jonibox-snapshot.zip";
    const blob = await resp.blob();
    return { blob, filename };
  },
  restoreBackupSnapshot: (file, options = {}) => {
    const formData = new FormData();
    formData.append("file", file);
    formData.append("restore_config", String(options.restore_config !== false));
    formData.append("restore_alarms", String(options.restore_alarms !== false));
    formData.append("restore_library_metadata", String(options.restore_library_metadata !== false));
    formData.append("restore_statistics", String(options.restore_statistics !== false));
    formData.append("dry_run", String(Boolean(options.dry_run)));
    return apiFetch("/api/backup/restore", {
      method: "POST",
      body: formData,
    });
  },
  getSetupStatus: async () => {
    const resp = await fetch("/setup/status");
    return resp.json();
  },
};
