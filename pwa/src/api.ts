import type {
  AlarmItem,
  AlarmSound,
  AlbumStatisticsResponse,
  AnnouncementPreset,
  BackupPreviewResponse,
  DeviceStatus,
  JoniBoxSettings,
  LibraryAlbum,
  SetupStatusResponse
} from './types'

const TOKEN_KEY = 'jonibox_api_token'

export class ApiError extends Error {
  status: number
  data: Record<string, unknown>

  constructor(message: string, status = 0, data: Record<string, unknown> = {}) {
    super(message)
    this.name = 'ApiError'
    this.status = status
    this.data = data
  }
}

interface ApiCallbacks {
  onAuthRequired?: (required: boolean) => void
  onNetworkError?: () => void
  onOnlineRecovered?: () => void
}

let callbacks: ApiCallbacks = {}

export function setApiCallbacks(next: ApiCallbacks): void {
  callbacks = next
}

export function captureTokenFromUrl(): void {
  const params = new URLSearchParams(window.location.search)
  const urlToken = params.get('token')
  if (urlToken) {
    localStorage.setItem(TOKEN_KEY, urlToken.trim())
    params.delete('token')
    const cleanQuery = params.toString()
    const cleanUrl =
      window.location.pathname + (cleanQuery ? `?${cleanQuery}` : '') + window.location.hash
    window.history.replaceState({}, '', cleanUrl)
  }
}

export function getToken(): string {
  return (localStorage.getItem(TOKEN_KEY) || '').trim()
}

export function setToken(token: string): void {
  localStorage.setItem(TOKEN_KEY, String(token || '').trim())
}

export function authHeaders(extra: Record<string, string> = {}): Record<string, string> {
  const headers: Record<string, string> = { ...extra }
  const token = getToken()
  if (token) {
    headers['X-API-Token'] = token
  }
  return headers
}

export async function apiFetch<T = Record<string, unknown>>(
  url: string,
  options: RequestInit = {}
): Promise<T> {
  const headers = authHeaders((options.headers as Record<string, string>) || {})
  let resp: Response
  try {
    resp = await fetch(url, { ...options, headers })
  } catch {
    callbacks.onNetworkError?.()
    throw new ApiError('JoniBox nicht erreichbar.')
  }

  callbacks.onOnlineRecovered?.()

  if (resp.status === 401) {
    callbacks.onAuthRequired?.(true)
    throw new ApiError('API-Token erforderlich oder ungültig.', 401)
  }

  const data = (await resp.json().catch(() => ({}))) as Record<string, unknown>
  if (!resp.ok) {
    throw new ApiError(String(data.detail || `HTTP ${resp.status}`), resp.status, data)
  }

  callbacks.onAuthRequired?.(false)
  return data as T
}

export function buildCoverUrl(albumId: string, coverUrlOrVersion = ''): string {
  const basePath = `/api/library/${encodeURIComponent(albumId)}/cover`
  const params = new URLSearchParams()
  const raw = String(coverUrlOrVersion || '').trim()
  if (raw) {
    const qIdx = raw.indexOf('?')
    if (qIdx >= 0) {
      const v = new URLSearchParams(raw.slice(qIdx + 1)).get('v')
      if (v) params.set('v', v)
    } else {
      params.set('v', raw)
    }
  }
  const token = getToken()
  if (token) params.set('token', token)
  const qs = params.toString()
  return qs ? `${basePath}?${qs}` : basePath
}

export const api = {
  getStatus: () => apiFetch<DeviceStatus>('/api/status'),
  getLastUnknownTag: () => apiFetch<{ tag_id?: string | null }>('/api/status/last-unknown-tag'),
  getSettings: () => apiFetch<JoniBoxSettings>('/api/settings'),
  updateSettings: (payload: JoniBoxSettings) =>
    apiFetch<JoniBoxSettings>('/api/settings', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload)
    }),
  getLibrary: () => apiFetch<{ albums: LibraryAlbum[] }>('/api/library'),
  rescanLibrary: () => apiFetch('/api/library/rescan', { method: 'POST' }),
  getAlbumStatistics: (albumId: string) =>
    apiFetch<AlbumStatisticsResponse>(`/api/library/${encodeURIComponent(albumId)}/statistics`),
  updateAlbum: (albumId: string, payload: Record<string, unknown>) =>
    apiFetch(`/api/library/${encodeURIComponent(albumId)}`, {
      method: 'PATCH',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload)
    }),
  uploadAlbumCover: (albumId: string, file: File) => {
    const formData = new FormData()
    formData.append('file', file)
    return apiFetch(`/api/library/${encodeURIComponent(albumId)}/cover`, {
      method: 'PUT',
      body: formData
    })
  },
  resetAlbumProgress: (albumId: string) =>
    apiFetch(`/api/library/${encodeURIComponent(albumId)}/reset-progress`, { method: 'POST' }),
  deleteAlbum: (albumId: string) =>
    apiFetch(`/api/library/${encodeURIComponent(albumId)}`, { method: 'DELETE' }),
  getPresets: () => apiFetch<{ presets: AnnouncementPreset[] }>('/api/announce/presets'),
  sendTts: (payload: {
    text: string
    icon: string
    preset_id?: string | null
    resume_playback: boolean
  }) =>
    apiFetch('/api/announce/tts', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload)
    }),
  sendAudio: (formData: FormData) =>
    apiFetch('/api/announce/audio', {
      method: 'POST',
      body: formData
    }),
  dismissAnnouncement: () => apiFetch('/api/announce/dismiss', { method: 'POST' }),
  getAlarms: () => apiFetch<{ alarms: AlarmItem[] }>('/api/alarms'),
  getAlarmSounds: () => apiFetch<{ sounds: AlarmSound[] }>('/api/alarms/sounds'),
  createAlarm: (payload: Record<string, unknown>) =>
    apiFetch('/api/alarms', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload)
    }),
  updateAlarm: (alarmId: string, payload: Record<string, unknown>) =>
    apiFetch(`/api/alarms/${encodeURIComponent(alarmId)}`, {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload)
    }),
  deleteAlarm: (alarmId: string) =>
    apiFetch(`/api/alarms/${encodeURIComponent(alarmId)}`, { method: 'DELETE' }),
  toggleAlarm: (alarmId: string, enabled?: boolean) =>
    apiFetch(`/api/alarms/${encodeURIComponent(alarmId)}/toggle`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(enabled === undefined ? {} : { enabled: Boolean(enabled) })
    }),
  testAlarm: (alarmId: string) =>
    apiFetch(`/api/alarms/${encodeURIComponent(alarmId)}/test`, { method: 'POST' }),
  snoozeAlarm: () => apiFetch('/api/alarms/snooze', { method: 'POST' }),
  dismissAlarm: () => apiFetch('/api/alarms/dismiss', { method: 'POST' }),
  restartPlayer: () => apiFetch('/api/system/restart-player', { method: 'POST' }),
  rebootDevice: () => apiFetch('/api/system/reboot', { method: 'POST' }),
  downloadBackupSnapshot: async (): Promise<{ blob: Blob; filename: string }> => {
    let resp: Response
    try {
      resp = await fetch('/api/backup/snapshot', { headers: authHeaders() })
    } catch {
      callbacks.onNetworkError?.()
      throw new ApiError('JoniBox nicht erreichbar.')
    }
    if (resp.status === 401) {
      callbacks.onAuthRequired?.(true)
      throw new ApiError('API-Token erforderlich oder ungültig.', 401)
    }
    if (!resp.ok) {
      const data = (await resp.json().catch(() => ({}))) as Record<string, unknown>
      throw new ApiError(String(data.detail || `HTTP ${resp.status}`), resp.status, data)
    }
    const cd = resp.headers.get('Content-Disposition') || ''
    const match = cd.match(/filename="?([^";]+)"?/i)
    return { blob: await resp.blob(), filename: match?.[1] || 'jonibox-snapshot.zip' }
  },
  restoreBackupSnapshot: (
    file: File,
    options: {
      restore_config?: boolean
      restore_alarms?: boolean
      restore_library_metadata?: boolean
      restore_statistics?: boolean
      dry_run?: boolean
    } = {}
  ) => {
    const formData = new FormData()
    formData.append('file', file)
    formData.append('restore_config', String(options.restore_config !== false))
    formData.append('restore_alarms', String(options.restore_alarms !== false))
    formData.append('restore_library_metadata', String(options.restore_library_metadata !== false))
    formData.append('restore_statistics', String(options.restore_statistics !== false))
    formData.append('dry_run', String(Boolean(options.dry_run)))
    return apiFetch<BackupPreviewResponse>('/api/backup/restore', {
      method: 'POST',
      body: formData
    })
  },
  getSetupStatus: async (): Promise<SetupStatusResponse> => {
    const resp = await fetch('/setup/status')
    return (await resp.json()) as SetupStatusResponse
  }
}
