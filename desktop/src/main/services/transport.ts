import fs from 'fs'
import fsp from 'fs/promises'
import path from 'path'
import archiver from 'archiver'
import { normalizeTagId } from '../../shared/nfcUtils'
import type {
  AlarmSound,
  AlarmsResponse,
  AnnouncementPreset,
  BackupRestoreOptions,
  BackupRestorePreview,
  ConnectionHealth,
  DeviceStatus,
  JoniBoxConfig,
  LibraryAlbum,
  LibraryStatisticsOverview,
  UpdateAlbumPayload
} from '../../shared/types'
import { parseConfig, parseDeviceStatus, parseLibraryStatistics } from './parsers'

export class TransportError extends Error {
  statusCode: number | null
  payload: Record<string, unknown> | null

  constructor(
    message: string,
    statusCode: number | null = null,
    payload: Record<string, unknown> | null = null
  ) {
    super(message)
    this.name = 'TransportError'
    this.statusCode = statusCode
    this.payload = payload
  }
}

export function normalizeHostPort(host: string, port = 8080): [string, number] {
  const clampedPort = Math.max(1, Math.min(65535, Math.trunc(port || 8080)))
  const raw = String(host || '').trim()
  if (!raw) return ['jonibox.local', clampedPort]

  try {
    const parsed = new URL(raw.includes('://') ? raw : `http://${raw}`)
    const parsedHost = (parsed.hostname || '').trim() || raw.replace(/^\/+|\/+$/g, '')
    const parsedPort = parsed.port ? parseInt(parsed.port, 10) : clampedPort
    const cleanPort = Number.isFinite(parsedPort)
      ? Math.max(1, Math.min(65535, parsedPort))
      : clampedPort
    return [parsedHost, cleanPort]
  } catch {
    return [raw.replace(/^\/+|\/+$/g, '') || 'jonibox.local', clampedPort]
  }
}

const ZIP_STORE_EXTENSIONS = new Set([
  '.mp3',
  '.m4a',
  '.m4b',
  '.ogg',
  '.opus',
  '.flac',
  '.aac',
  '.jpg',
  '.jpeg',
  '.png',
  '.webp'
])

export class LocalNetworkTransport {
  host: string
  port: number
  apiToken: string
  timeoutMs: number
  smbShareRoot: string | null
  useHttps: boolean
  lastError: string | null = null
  lastErrorStatusCode: number | null = null
  lastKnownIp: string | null = null
  private fetchImpl: typeof fetch

  constructor(options?: {
    host?: string
    port?: number
    apiToken?: string
    timeoutMs?: number
    smbShareRoot?: string | null
    useHttps?: boolean
    fetchImpl?: typeof fetch
  }) {
    const [h, p] = normalizeHostPort(options?.host ?? 'jonibox.local', options?.port ?? 8080)
    this.host = h
    this.port = p
    this.apiToken = String(options?.apiToken ?? '').trim()
    this.timeoutMs = Math.max(200, options?.timeoutMs ?? 3000)
    this.smbShareRoot = options?.smbShareRoot ?? null
    this.useHttps = Boolean(options?.useHttps)
    this.fetchImpl = options?.fetchImpl ?? globalThis.fetch
  }

  get baseUrl(): string {
    const scheme = this.useHttps ? 'https' : 'http'
    if ((this.useHttps && this.port === 443) || (!this.useHttps && this.port === 80)) {
      return `${scheme}://${this.host}`
    }
    return `${scheme}://${this.host}:${this.port}`
  }

  configure(params: {
    host?: string
    port?: number
    apiToken?: string
    smbShareRoot?: string | null
    useHttps?: boolean
  }): void {
    if (params.host !== undefined || params.port !== undefined) {
      const [newHost, newPort] = normalizeHostPort(
        params.host ?? this.host,
        params.port ?? this.port
      )
      if (newHost !== this.host) this.lastKnownIp = null
      this.host = newHost
      this.port = newPort
    }
    if (params.apiToken !== undefined) {
      this.apiToken = String(params.apiToken || '').trim()
    }
    if (params.smbShareRoot !== undefined) {
      this.smbShareRoot = params.smbShareRoot || null
    }
    if (params.useHttps !== undefined) {
      this.useHttps = Boolean(params.useHttps)
    }
  }

  private buildHeaders(extra?: Record<string, string>): Record<string, string> {
    const headers: Record<string, string> = { ...(extra ?? {}) }
    if (this.apiToken) {
      headers['Authorization'] = `Bearer ${this.apiToken}`
      headers['X-API-Token'] = this.apiToken
    }
    return headers
  }

  private async requestJson(
    method: string,
    apiPath: string,
    options?: {
      jsonBody?: unknown
      body?: BodyInit
      headers?: Record<string, string>
      timeoutMs?: number
    }
  ): Promise<Record<string, unknown>> {
    const url = `${this.baseUrl}${apiPath}`
    const timeout = Math.max(200, options?.timeoutMs ?? this.timeoutMs)
    const headers = this.buildHeaders(options?.headers)
    let body: BodyInit | undefined = options?.body
    if (options?.jsonBody !== undefined) {
      headers['Content-Type'] = 'application/json'
      body = JSON.stringify(options.jsonBody)
    }

    let response: Response
    try {
      response = await this.fetchImpl(url, {
        method,
        headers,
        body,
        signal: AbortSignal.timeout(timeout)
      })
    } catch (err) {
      this.lastError = `Verbindung zu ${this.baseUrl} fehlgeschlagen: ${err instanceof Error ? err.message : String(err)}`
      this.lastErrorStatusCode = null
      throw new TransportError(this.lastError)
    }

    if (response.status === 401) {
      this.lastError = 'API-Token erforderlich oder ungültig (HTTP 401).'
      this.lastErrorStatusCode = 401
      throw new TransportError(this.lastError, 401)
    }

    if (!response.ok) {
      const text = await response.text().catch(() => '')
      let detail = text.trim() || response.statusText || 'Unbekannter Fehler'
      let parsedErr: Record<string, unknown> | null = null
      try {
        const parsed = JSON.parse(text)
        if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
          parsedErr = parsed as Record<string, unknown>
          if ('detail' in parsedErr) {
            detail = String(parsedErr.detail)
          }
        }
      } catch {
        // non-JSON error body
      }
      this.lastError = `HTTP ${response.status}: ${detail}`
      this.lastErrorStatusCode = response.status
      throw new TransportError(this.lastError, response.status, parsedErr)
    }

    let payload: unknown
    try {
      payload = await response.json()
    } catch (err) {
      this.lastError = `Ungültige JSON-Antwort von ${url}: ${err instanceof Error ? err.message : String(err)}`
      this.lastErrorStatusCode = response.status
      throw new TransportError(this.lastError)
    }

    if (!payload || typeof payload !== 'object' || Array.isArray(payload)) {
      this.lastError = `Unerwartetes Antwortformat von ${url}.`
      this.lastErrorStatusCode = response.status
      throw new TransportError(this.lastError)
    }

    this.lastError = null
    this.lastErrorStatusCode = null
    return payload as Record<string, unknown>
  }

  private async postAction(apiPath: string): Promise<boolean> {
    try {
      await this.requestJson('POST', apiPath)
      return true
    } catch {
      return false
    }
  }

  async checkConnection(): Promise<ConnectionHealth> {
    const url = `${this.baseUrl}/api/status`
    const started = performance.now()
    let response: Response
    try {
      response = await this.fetchImpl(url, {
        method: 'GET',
        headers: this.buildHeaders(),
        signal: AbortSignal.timeout(this.timeoutMs)
      })
    } catch (err) {
      const msg = `Nicht erreichbar (${this.baseUrl}): ${err instanceof Error ? err.message : String(err)}`
      this.lastError = msg
      return {
        connected: false,
        host: this.host,
        port: this.port,
        ip_address: null,
        device_name: 'JoniBox',
        latency_ms: null,
        auth_required: false,
        error_message: msg,
        use_https: this.useHttps
      }
    }

    const latencyMs = Math.round((performance.now() - started) * 10) / 10
    if (response.status === 401) {
      const msg = 'API-Token erforderlich oder ungültig (401).'
      this.lastError = msg
      return {
        connected: false,
        host: this.host,
        port: this.port,
        ip_address: null,
        device_name: 'JoniBox',
        latency_ms: latencyMs,
        auth_required: true,
        error_message: msg,
        use_https: this.useHttps
      }
    }

    if (!response.ok) {
      const text = await response.text().catch(() => '')
      const msg = `HTTP ${response.status}: ${text || response.statusText}`
      this.lastError = msg
      return {
        connected: false,
        host: this.host,
        port: this.port,
        ip_address: null,
        device_name: 'JoniBox',
        latency_ms: latencyMs,
        auth_required: false,
        error_message: msg,
        use_https: this.useHttps
      }
    }

    let payload: unknown
    try {
      payload = await response.json()
    } catch {
      const msg = 'Ungültige Status-Antwort vom Gerät.'
      this.lastError = msg
      return {
        connected: false,
        host: this.host,
        port: this.port,
        ip_address: null,
        device_name: 'JoniBox',
        latency_ms: latencyMs,
        auth_required: false,
        error_message: msg,
        use_https: this.useHttps
      }
    }

    if (
      !payload ||
      typeof payload !== 'object' ||
      Array.isArray(payload) ||
      !('screen_mode' in payload)
    ) {
      const msg = 'Antwortendes Gerät ist keine kompatible JoniBox.'
      this.lastError = msg
      return {
        connected: false,
        host: this.host,
        port: this.port,
        ip_address: null,
        device_name: 'JoniBox',
        latency_ms: latencyMs,
        auth_required: false,
        error_message: msg,
        use_https: this.useHttps
      }
    }

    const obj = payload as Record<string, unknown>
    const wifi = obj.wifi && typeof obj.wifi === 'object' ? (obj.wifi as Record<string, unknown>) : {}
    const ipRaw = wifi.ip_address ? String(wifi.ip_address).trim() : ''
    if (ipRaw && ipRaw !== '127.0.0.1' && ipRaw !== '0.0.0.0') {
      this.lastKnownIp = ipRaw
    }
    const deviceName = String(obj.device_name || 'JoniBox').trim() || 'JoniBox'
    this.lastError = null
    this.lastErrorStatusCode = null

    return {
      connected: true,
      host: this.host,
      port: this.port,
      ip_address: ipRaw || null,
      device_name: deviceName,
      latency_ms: latencyMs,
      auth_required: false,
      error_message: null,
      use_https: this.useHttps
    }
  }

  async getStatusRaw(): Promise<Record<string, unknown>> {
    const payload = await this.requestJson('GET', '/api/status')
    const wifi =
      payload.wifi && typeof payload.wifi === 'object'
        ? (payload.wifi as Record<string, unknown>)
        : {}
    const ip = String(wifi.ip_address || '').trim()
    if (ip && ip !== '127.0.0.1' && ip !== '0.0.0.0') {
      this.lastKnownIp = ip
    }
    return payload
  }

  async getStatus(): Promise<DeviceStatus> {
    return parseDeviceStatus(await this.getStatusRaw())
  }

  async getSettings(): Promise<JoniBoxConfig> {
    return parseConfig(await this.requestJson('GET', '/api/settings'))
  }

  async updateSettings(settings: Record<string, unknown>): Promise<JoniBoxConfig> {
    const updated = await this.requestJson('POST', '/api/settings', { jsonBody: settings })
    return parseConfig(updated)
  }

  async getLastUnknownTag(): Promise<string | null> {
    const payload = await this.requestJson('GET', '/api/status/last-unknown-tag')
    const tag = payload.tag_id || payload.last_unknown_tag
    return tag ? String(tag).trim() : null
  }

  async getLibrary(): Promise<LibraryAlbum[]> {
    const payload = await this.requestJson('GET', '/api/library')
    const albums = Array.isArray(payload.albums) ? payload.albums : []
    return albums.filter((item): item is LibraryAlbum => Boolean(item && typeof item === 'object'))
  }

  async getAlbumCoverDataUrl(albumId: string): Promise<string | null> {
    const cleanId = encodeURIComponent(String(albumId || '').trim())
    if (!cleanId) return null
    const url = `${this.baseUrl}/api/library/${cleanId}/cover`
    try {
      const resp = await this.fetchImpl(url, {
        headers: this.buildHeaders(),
        signal: AbortSignal.timeout(this.timeoutMs)
      })
      if (!resp.ok) return null
      const buf = Buffer.from(await resp.arrayBuffer())
      if (buf.length === 0) return null
      const mime = resp.headers.get('content-type') || 'image/jpeg'
      return `data:${mime};base64,${buf.toString('base64')}`
    } catch {
      return null
    }
  }

  async updateAlbum(albumId: string, changes: UpdateAlbumPayload): Promise<Record<string, unknown>> {
    const cleanId = encodeURIComponent(String(albumId || '').trim())
    if (!cleanId) throw new TransportError('Ungültige Album-ID.')
    return this.requestJson('PATCH', `/api/library/${cleanId}`, {
      jsonBody: changes,
      timeoutMs: Math.max(this.timeoutMs, 8000)
    })
  }

  async uploadAlbumCoverBytes(
    albumId: string,
    imageBytes: Buffer,
    filename = 'cover.jpg'
  ): Promise<Record<string, unknown>> {
    const cleanId = encodeURIComponent(String(albumId || '').trim())
    if (!cleanId) throw new TransportError('Ungültige Album-ID.')
    const form = new FormData()
    form.append('file', new Blob([new Uint8Array(imageBytes)], { type: 'image/jpeg' }), filename || 'cover.jpg')
    return this.requestJson('PUT', `/api/library/${cleanId}/cover`, {
      body: form,
      timeoutMs: Math.max(this.timeoutMs, 12000)
    })
  }

  async deleteAlbum(albumId: string): Promise<boolean> {
    const cleanId = encodeURIComponent(String(albumId || '').trim())
    if (!cleanId) return false
    try {
      await this.requestJson('DELETE', `/api/library/${cleanId}`)
      return true
    } catch {
      return false
    }
  }

  async rescanLibrary(): Promise<boolean> {
    return this.postAction('/api/library/rescan')
  }

  async resetAlbumProgress(albumId: string): Promise<Record<string, unknown>> {
    const cleanId = encodeURIComponent(String(albumId || '').trim())
    if (!cleanId) throw new TransportError('Ungültige Album-ID.')
    return this.requestJson('POST', `/api/library/${cleanId}/reset-progress`)
  }

  async resetAlbumStatistics(albumId: string): Promise<Record<string, unknown>> {
    const cleanId = encodeURIComponent(String(albumId || '').trim())
    if (!cleanId) throw new TransportError('Ungültige Album-ID.')
    return this.requestJson('POST', `/api/library/${cleanId}/reset-statistics`)
  }

  async getStatistics(): Promise<LibraryStatisticsOverview> {
    return parseLibraryStatistics(await this.requestJson('GET', '/api/library/statistics'))
  }

  async getAlbumStatistics(albumId: string): Promise<Record<string, unknown>> {
    const cleanId = encodeURIComponent(String(albumId || '').trim())
    if (!cleanId) throw new TransportError('Ungültige Album-ID.')
    return this.requestJson('GET', `/api/library/${cleanId}/statistics`)
  }

  async getAnnouncementPresets(): Promise<AnnouncementPreset[]> {
    const payload = await this.requestJson('GET', '/api/announce/presets')
    const presets = Array.isArray(payload.presets) ? payload.presets : []
    return presets.filter(
      (item): item is AnnouncementPreset => Boolean(item && typeof item === 'object')
    )
  }

  async sendTtsAnnouncement(params: {
    text?: string
    icon?: string
    preset_id?: string
    resume_playback?: boolean
  }): Promise<Record<string, unknown>> {
    const body: Record<string, unknown> = {
      text: String(params.text ?? ''),
      icon: String(params.icon || '📢'),
      resume_playback: params.resume_playback ?? true
    }
    if (params.preset_id) body.preset_id = params.preset_id
    return this.requestJson('POST', '/api/announce/tts', {
      jsonBody: body,
      timeoutMs: Math.max(this.timeoutMs, 8000)
    })
  }

  async dismissAnnouncement(): Promise<boolean> {
    return this.postAction('/api/announce/dismiss')
  }

  async getAlarms(): Promise<AlarmsResponse> {
    const raw = await this.requestJson('GET', '/api/alarms')
    return {
      alarms: Array.isArray(raw.alarms) ? (raw.alarms as AlarmsResponse['alarms']) : [],
      runtime: (raw.runtime as AlarmsResponse['runtime']) ?? {
        state: 'idle',
        active_alarm_id: null,
        label: '',
        time: '',
        sound: '',
        snooze_count: 0,
        max_snooze_count: 0,
        snooze_minutes: 0,
        snooze_until: null,
        using_chime_fallback: false,
        next_alarm: null
      }
    }
  }

  async getAlarmSounds(): Promise<AlarmSound[]> {
    const payload = await this.requestJson('GET', '/api/alarms/sounds')
    const sounds = Array.isArray(payload.sounds) ? payload.sounds : []
    return sounds.filter((item): item is AlarmSound => Boolean(item && typeof item === 'object'))
  }

  async createAlarm(alarmData: Record<string, unknown>): Promise<Record<string, unknown>> {
    return this.requestJson('POST', '/api/alarms', { jsonBody: alarmData })
  }

  async updateAlarm(
    alarmId: string,
    alarmData: Record<string, unknown>
  ): Promise<Record<string, unknown>> {
    const cleanId = encodeURIComponent(String(alarmId || '').trim())
    return this.requestJson('PUT', `/api/alarms/${cleanId}`, { jsonBody: alarmData })
  }

  async deleteAlarm(alarmId: string): Promise<boolean> {
    const cleanId = encodeURIComponent(String(alarmId || '').trim())
    try {
      await this.requestJson('DELETE', `/api/alarms/${cleanId}`)
      return true
    } catch {
      return false
    }
  }

  async toggleAlarm(alarmId: string, enabled?: boolean): Promise<Record<string, unknown>> {
    const cleanId = encodeURIComponent(String(alarmId || '').trim())
    const body = enabled !== undefined ? { enabled: Boolean(enabled) } : {}
    return this.requestJson('POST', `/api/alarms/${cleanId}/toggle`, { jsonBody: body })
  }

  async testAlarm(alarmId: string): Promise<Record<string, unknown>> {
    const cleanId = encodeURIComponent(String(alarmId || '').trim())
    return this.requestJson('POST', `/api/alarms/${cleanId}/test`)
  }

  async snoozeAlarm(): Promise<boolean> {
    return this.postAction('/api/alarms/snooze')
  }

  async dismissAlarm(): Promise<boolean> {
    return this.postAction('/api/alarms/dismiss')
  }

  async rebootDevice(): Promise<boolean> {
    return this.postAction('/api/system/reboot')
  }

  async restartPlayer(): Promise<boolean> {
    return this.postAction('/api/system/restart-player')
  }

  async shutdownDevice(): Promise<boolean> {
    return this.postAction('/api/system/shutdown')
  }

  getWebappUrl(includeToken = true): string {
    const base = this.useHttps
      ? `https://${this.host}/`
      : `http://${this.host}${this.port === 80 ? '' : `:${this.port}`}/`
    if (includeToken && this.apiToken) {
      return `${base}?token=${encodeURIComponent(this.apiToken)}`
    }
    return base
  }

  getSetupUrl(): string {
    const portPart = this.port === 80 ? '' : `:${this.port}`
    return `http://${this.host}${portPart}/setup`
  }

  async downloadBackupSnapshot(includeSecrets = false): Promise<{ bytes: Buffer; filename: string }> {
    const url = `${this.baseUrl}/api/backup/snapshot?include_secrets=${includeSecrets ? 'true' : 'false'}`
    let resp: Response
    try {
      resp = await this.fetchImpl(url, {
        headers: this.buildHeaders(),
        signal: AbortSignal.timeout(Math.max(this.timeoutMs, 20000))
      })
    } catch (err) {
      throw new TransportError(
        `JoniBox nicht erreichbar: ${err instanceof Error ? err.message : String(err)}`
      )
    }
    if (!resp.ok) {
      throw new TransportError(`HTTP ${resp.status}`, resp.status)
    }
    const cd = resp.headers.get('content-disposition') || ''
    let filename = 'jonibox-snapshot.zip'
    const match = cd.match(/filename="?([^";]+)"?/i)
    if (match?.[1]) filename = match[1].trim()
    const bytes = Buffer.from(await resp.arrayBuffer())
    return { bytes, filename }
  }

  async restoreBackupSnapshot(
    zipBytes: Buffer,
    options: BackupRestoreOptions & { dry_run?: boolean }
  ): Promise<BackupRestorePreview> {
    const form = new FormData()
    form.append('file', new Blob([new Uint8Array(zipBytes)], { type: 'application/zip' }), 'jonibox-snapshot.zip')
    form.append('restore_config', options.restore_config ? 'true' : 'false')
    form.append('restore_alarms', options.restore_alarms ? 'true' : 'false')
    form.append('restore_library_metadata', options.restore_library_metadata ? 'true' : 'false')
    form.append('restore_statistics', options.restore_statistics ? 'true' : 'false')
    form.append('dry_run', options.dry_run ? 'true' : 'false')

    return (await this.requestJson('POST', '/api/backup/restore', {
      body: form,
      timeoutMs: Math.max(this.timeoutMs, 30000)
    })) as BackupRestorePreview
  }

  static async buildAlbumZipFile(
    folderPath: string,
    zipPath: string,
    folderName: string,
    cleanTagId: string
  ): Promise<string> {
    const absZip = path.resolve(zipPath)
    await fsp.mkdir(path.dirname(absZip), { recursive: true })
    const tmpZip = `${absZip}.part`

    const manifestPath = path.join(folderPath, 'album.json')
    let manifest: Record<string, unknown> = {}
    if (fs.existsSync(manifestPath)) {
      try {
        const parsed = JSON.parse(await fsp.readFile(manifestPath, 'utf8'))
        if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
          manifest = parsed
        }
      } catch {
        manifest = {}
      }
    }
    manifest.tag_id = cleanTagId
    if (!manifest.titel) manifest.titel = folderName
    if (!manifest.interpret) manifest.interpret = 'Unbekannter Künstler'

    await new Promise<void>((resolve, reject) => {
      const output = fs.createWriteStream(tmpZip)
      const archive = archiver('zip', { zlib: { level: 0 } })
      output.on('close', resolve)
      output.on('error', reject)
      archive.on('error', reject)
      archive.pipe(output)

      const entries = fs.readdirSync(folderPath, { withFileTypes: true }).sort((a, b) =>
        a.name.localeCompare(b.name)
      )
      for (const entry of entries) {
        if (!entry.isFile() || entry.name === 'album.json') continue
        const full = path.join(folderPath, entry.name)
        archive.file(full, {
          name: `${folderName}/${entry.name}`
        })
      }
      archive.append(JSON.stringify(manifest, null, 2) + '\n', {
        name: `${folderName}/album.json`
      })
      void archive.finalize()
    }).catch(async (err) => {
      await fsp.unlink(tmpZip).catch(() => {})
      throw err
    })

    await fsp.rename(tmpZip, absZip)
    return absZip
  }

  async uploadAlbumZipFile(
    zipPath: string,
    folderName = '',
    tagId = ''
  ): Promise<boolean> {
    const cleanTag = normalizeTagId(tagId)
    if (!zipPath || !fs.existsSync(zipPath)) {
      this.lastError = `Upload-ZIP nicht gefunden: ${zipPath}`
      return false
    }
    const resolvedFolder =
      String(folderName || '').trim() ||
      path.basename(zipPath, path.extname(zipPath)) ||
      'album'
    const stat = await fsp.stat(zipPath)
    const sizeMb = stat.size / (1024 * 1024)
    const uploadTimeoutMs = Math.max(this.timeoutMs, 45000, sizeMb * 2500)

    try {
      const bytes = await fsp.readFile(zipPath)
      const form = new FormData()
      form.append('file', new Blob([bytes], { type: 'application/zip' }), `${resolvedFolder}.zip`)
      form.append('tag_id', cleanTag)
      form.append('folder_name', resolvedFolder)
      await this.requestJson('POST', '/api/library/upload', {
        body: form,
        timeoutMs: uploadTimeoutMs
      })
      return true
    } catch {
      return false
    }
  }
}
