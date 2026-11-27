import type {
  AlarmTelemetry,
  AlbumStatisticsEntry,
  AnnouncementTelemetry,
  DeviceStatus,
  JoniBoxConfig,
  LibraryStatisticsOverview,
  NextAlarmTelemetry,
  PlaybackTelemetry,
  TrackStatisticsItem,
  VolumeTelemetry,
  WifiTelemetry
} from '../../shared/types'

function asObj(val: unknown): Record<string, unknown> {
  return val && typeof val === 'object' && !Array.isArray(val)
    ? (val as Record<string, unknown>)
    : {}
}

function asInt(val: unknown, fallback = 0): number {
  if (typeof val === 'boolean' || val === null || val === undefined) return fallback
  const n = Number(val)
  return Number.isFinite(n) ? Math.trunc(n) : fallback
}

function asOptInt(val: unknown): number | null {
  if (typeof val === 'boolean' || val === null || val === undefined) return null
  const n = Number(val)
  return Number.isFinite(n) ? Math.trunc(n) : null
}

function asFloat(val: unknown, fallback = 0): number {
  if (typeof val === 'boolean' || val === null || val === undefined) return fallback
  const n = Number(val)
  return Number.isFinite(n) ? n : fallback
}

function asStr(val: unknown, fallback = ''): string {
  if (val === null || val === undefined) return fallback
  return String(val)
}

function asOptStr(val: unknown): string | null {
  if (val === null || val === undefined) return null
  const s = String(val).trim()
  return s.length > 0 ? s : null
}

function asBool(val: unknown, fallback = false): boolean {
  if (typeof val === 'boolean') return val
  if (typeof val === 'number') return val !== 0
  if (typeof val === 'string') {
    const low = val.trim().toLowerCase()
    if (['true', '1', 'yes', 'ja'].includes(low)) return true
    if (['false', '0', 'no', 'nein', ''].includes(low)) return false
  }
  return fallback
}

export function parseDeviceStatus(rawData: unknown): DeviceStatus {
  const raw = asObj(rawData)
  const mediaType = asStr(raw.media_type, 'album').trim().toLowerCase() || 'album'
  const isLive = asBool(raw.is_live, false) || mediaType === 'radio'

  const playbackRaw = asObj(raw.playback)
  const pSrc = Object.keys(playbackRaw).length > 0 ? { ...raw, ...playbackRaw } : raw
  const playback: PlaybackTelemetry = {
    track_title: asStr(pSrc.track_title, ''),
    track_artist: asStr(pSrc.track_artist, ''),
    track_album: asStr(pSrc.track_album, ''),
    time_pos: Math.max(0, asFloat(pSrc.time_pos, 0)),
    duration: Math.max(0, asFloat(pSrc.duration, 0)),
    track_index: Math.max(0, asInt(pSrc.track_index, 0)),
    media_type: asStr(pSrc.media_type, mediaType).trim().toLowerCase() || mediaType,
    is_live: asBool(pSrc.is_live, isLive) || mediaType === 'radio',
    radio_state: asOptStr(pSrc.radio_state),
    station_name: asStr(pSrc.station_name, ''),
    station_index: Math.max(0, asInt(pSrc.station_index, 0)),
    station_count: Math.max(0, asInt(pSrc.station_count, 0))
  }

  const volumeRaw = asObj(raw.volume)
  const vSrc = Object.keys(volumeRaw).length > 0 ? volumeRaw : raw
  const volume: VolumeTelemetry = {
    virtual_volume: Math.max(0, Math.min(100, asInt(vSrc.virtual_volume, 35))),
    real_volume: Math.max(0, Math.min(100, asFloat(vSrc.real_volume, 21))),
    max_hardware_limit: Math.max(1, Math.min(100, asInt(vSrc.max_hardware_limit, 60)))
  }

  const wifiRaw = asObj(raw.wifi)
  const rawSigPct = asOptInt(wifiRaw.signal_percent)
  const wifi: WifiTelemetry = {
    connected: Boolean(wifiRaw.connected),
    ssid: asOptStr(wifiRaw.ssid),
    signal_dbm: asOptInt(wifiRaw.signal_dbm),
    signal_percent: rawSigPct !== null ? Math.max(0, Math.min(100, rawSigPct)) : null,
    ip_address: asStr(wifiRaw.ip_address, '127.0.0.1'),
    hostname: asStr(wifiRaw.hostname, '')
  }

  const sysRaw = asObj(raw.system)
  const annRaw = asObj(raw.announcement)
  const alarmRaw = asObj(raw.alarm)
  const nextRaw = asObj(alarmRaw.next_alarm)
  const nextAlarm: NextAlarmTelemetry | null = nextRaw.time
    ? {
        id: asStr(nextRaw.id, ''),
        label: asStr(nextRaw.label, 'Wecker'),
        time: asStr(nextRaw.time, ''),
        in_seconds: Math.max(0, asInt(nextRaw.in_seconds, 0))
      }
    : null

  const alarm: AlarmTelemetry = {
    state: asStr(alarmRaw.state, 'idle') || 'idle',
    active_alarm_id: asOptStr(alarmRaw.active_alarm_id),
    label: asStr(alarmRaw.label, ''),
    time: asStr(alarmRaw.time, ''),
    sound: asStr(alarmRaw.sound, ''),
    snooze_count: Math.max(0, asInt(alarmRaw.snooze_count, 0)),
    max_snooze_count: Math.max(0, asInt(alarmRaw.max_snooze_count, 0)),
    snooze_minutes: Math.max(0, asInt(alarmRaw.snooze_minutes, 0)),
    snooze_until: asOptStr(alarmRaw.snooze_until),
    using_chime_fallback: asBool(alarmRaw.using_chime_fallback, false),
    next_alarm: nextAlarm
  }

  const announcement: AnnouncementTelemetry = {
    active: asBool(annRaw.active, false),
    text: asStr(annRaw.text, ''),
    icon: asStr(annRaw.icon, ''),
    phase: asOptStr(annRaw.phase)
  }

  return {
    status: asStr(raw.status, 'ok'),
    device_name: asStr(raw.device_name, 'JoniBox') || 'JoniBox',
    screen_mode: asStr(raw.screen_mode, 'idle'),
    is_playing: Boolean(raw.is_playing),
    is_bedtime: Boolean(raw.is_bedtime),
    is_sleeping: Boolean(raw.is_sleeping),
    tag_present: Boolean(raw.tag_present),
    current_tag: asOptStr(raw.current_tag),
    last_unknown_tag: asOptStr(raw.last_unknown_tag),
    error_message: asOptStr(raw.error_message),
    playback,
    volume,
    wifi,
    system: {
      uptime_seconds: Math.max(0, asInt(sysRaw.uptime_seconds, 0)),
      platform: asStr(sysRaw.platform, ''),
      library_album_count: Math.max(0, asInt(sysRaw.library_album_count, 0))
    },
    announcement,
    alarm,
    media_type: mediaType,
    is_live: isLive,
    radio_state: asOptStr(raw.radio_state),
    radio_error_message: asOptStr(raw.radio_error_message),
    station_name: asStr(raw.station_name, ''),
    station_index: Math.max(0, asInt(raw.station_index, 0)),
    station_count: Math.max(0, asInt(raw.station_count, 0))
  }
}

export function parseLibraryStatistics(rawData: unknown): LibraryStatisticsOverview {
  const raw = asObj(rawData)
  const rawAlbums = Array.isArray(raw.albums) ? raw.albums : []

  const albums: AlbumStatisticsEntry[] = rawAlbums
    .filter((item) => item && typeof item === 'object')
    .map((item) => {
      const a = item as Record<string, unknown>
      const tracks: TrackStatisticsItem[] = []
      if (Array.isArray(a.tracks)) {
        for (const t of a.tracks) {
          if (t && typeof t === 'object') {
            const to = t as Record<string, unknown>
            tracks.push({
              track_index: Math.max(0, asInt(to.track_index, 0)),
              filename: asStr(to.filename, ''),
              play_count: Math.max(0, asInt(to.play_count, 0)),
              completed_count: Math.max(0, asInt(to.completed_count, 0)),
              skipped_count: Math.max(0, asInt(to.skipped_count, 0)),
              aborted_count: Math.max(0, asInt(to.aborted_count, 0)),
              total_listen_seconds: Math.max(0, asFloat(to.total_listen_seconds, 0)),
              last_played_at: asOptStr(to.last_played_at)
            })
          }
        }
      } else if (a.tracks && typeof a.tracks === 'object') {
        for (const [filename, val] of Object.entries(a.tracks as Record<string, unknown>)) {
          const to = asObj(val)
          tracks.push({
            track_index: Math.max(0, asInt(to.track_index, 0)),
            filename: asOptStr(to.filename) ?? filename,
            play_count: Math.max(0, asInt(to.play_count, 0)),
            completed_count: Math.max(0, asInt(to.completed_count, 0)),
            skipped_count: Math.max(0, asInt(to.skipped_count, 0)),
            aborted_count: Math.max(0, asInt(to.aborted_count, 0)),
            total_listen_seconds: Math.max(0, asFloat(to.total_listen_seconds, 0)),
            last_played_at: asOptStr(to.last_played_at)
          })
        }
      }
      tracks.sort((x, y) => x.track_index - y.track_index || x.filename.localeCompare(y.filename))

      const statsObj = asObj(a.album_stats)
      const folder = asStr(a.folder, '')
      const id = asStr(a.id, '') || folder || asStr(a.tag_id, '')
      const mediaType = asStr(a.media_type ?? a.type, 'album').trim().toLowerCase() || 'album'
      const stationCount = Math.max(0, asInt(a.station_count, 0))
      let trackCount = Math.max(0, asInt(a.track_count, tracks.length))
      if (trackCount === 0 && tracks.length > 0 && mediaType !== 'radio') {
        trackCount = tracks.length
      }

      return {
        id,
        folder,
        tag_id: asStr(a.tag_id, ''),
        titel: asStr(a.titel, '') || folder || id,
        interpret: asStr(a.interpret, ''),
        audiobook: asBool(a.audiobook, false),
        track_count: trackCount,
        album_stats: {
          play_count: Math.max(0, asInt(statsObj.play_count, 0)),
          completed_count: Math.max(0, asInt(statsObj.completed_count, 0)),
          total_listen_seconds: Math.max(0, asFloat(statsObj.total_listen_seconds, 0)),
          first_played_at: asOptStr(statsObj.first_played_at),
          last_played_at: asOptStr(statsObj.last_played_at)
        },
        tracks,
        media_type: mediaType,
        station_count: stationCount
      }
    })

  const summary = asObj(raw.summary)
  if (Object.keys(summary).length > 0) {
    return {
      total_albums: Math.max(0, asInt(summary.total_albums, albums.length)),
      albums_played: Math.max(0, asInt(summary.albums_played, 0)),
      total_album_plays: Math.max(0, asInt(summary.total_album_plays, 0)),
      total_album_completions: Math.max(0, asInt(summary.total_album_completions, 0)),
      total_listen_seconds: Math.max(0, asFloat(summary.total_listen_seconds, 0)),
      total_track_plays: Math.max(0, asInt(summary.total_track_plays, 0)),
      total_track_completions: Math.max(0, asInt(summary.total_track_completions, 0)),
      total_track_skips: Math.max(0, asInt(summary.total_track_skips, 0)),
      total_track_aborts: Math.max(0, asInt(summary.total_track_aborts, 0)),
      albums
    }
  }

  return {
    total_albums: albums.length,
    albums_played: albums.filter((a) => a.album_stats.play_count > 0).length,
    total_album_plays: albums.reduce((sum, a) => sum + a.album_stats.play_count, 0),
    total_album_completions: albums.reduce((sum, a) => sum + a.album_stats.completed_count, 0),
    total_listen_seconds: Math.round(
      albums.reduce((sum, a) => sum + a.album_stats.total_listen_seconds, 0) * 100
    ) / 100,
    total_track_plays: albums.reduce(
      (sum, a) => sum + a.tracks.reduce((ts, t) => ts + t.play_count, 0),
      0
    ),
    total_track_completions: albums.reduce(
      (sum, a) => sum + a.tracks.reduce((ts, t) => ts + t.completed_count, 0),
      0
    ),
    total_track_skips: albums.reduce(
      (sum, a) => sum + a.tracks.reduce((ts, t) => ts + t.skipped_count, 0),
      0
    ),
    total_track_aborts: albums.reduce(
      (sum, a) => sum + a.tracks.reduce((ts, t) => ts + t.aborted_count, 0),
      0
    ),
    albums
  }
}

export function parseConfig(rawData: unknown): JoniBoxConfig {
  const raw = asObj(rawData)
  const vol = asObj(raw.volume)
  const pb = asObj(raw.playback)
  const disp = asObj(raw.display)
  const lim = asObj(raw.usage_limits)
  const net = asObj(raw.network)
  const radio = asObj(raw.radio)
  const ann = asObj(raw.announcement)
  const norm = asObj(raw.audio_normalization)

  const validTts = new Set(['auto', 'piper', 'pico2wave', 'espeak-ng', 'chime_only'])
  const rawEngine = asStr(ann.tts_engine, 'auto').trim().toLowerCase()
  const ttsEngine = (validTts.has(rawEngine) ? rawEngine : 'auto') as JoniBoxConfig['announcement']['tts_engine']
  const rawMode = asStr(norm.mode, 'album').trim().toLowerCase()

  return {
    version: Math.max(1, asInt(raw.version, 1)),
    device_name: asStr(raw.device_name, 'JoniBox').trim() || 'JoniBox',
    volume: {
      max_hardware_limit: Math.max(1, Math.min(100, asInt(vol.max_hardware_limit, 60))),
      current_virtual_volume: Math.max(0, Math.min(100, asInt(vol.current_virtual_volume, 40))),
      startup_volume: Math.max(0, Math.min(100, asInt(vol.startup_volume, 35)))
    },
    playback: {
      grace_period_seconds: Math.max(1, asInt(pb.grace_period_seconds, 10)),
      seek_step_seconds: Math.max(1, asInt(pb.seek_step_seconds, 15))
    },
    display: {
      idle_timeout_seconds: Math.max(10, asInt(disp.idle_timeout_seconds, 300)),
      sleep_mode_enabled: asBool(disp.sleep_mode_enabled, true),
      day_mascot_start: asStr(disp.day_mascot_start, '08:00') || '08:00',
      day_mascot_end: asStr(disp.day_mascot_end, '17:00') || '17:00',
      ambient_ui_enabled: asBool(disp.ambient_ui_enabled, true)
    },
    usage_limits: {
      enabled: asBool(lim.enabled, false),
      morning_start: asStr(lim.morning_start, '07:00') || '07:00',
      evening_end: asStr(lim.evening_end, '20:00') || '20:00',
      weekend_morning_start: asStr(lim.weekend_morning_start, '08:00') || '08:00',
      weekend_evening_end: asStr(lim.weekend_evening_end, '21:00') || '21:00'
    },
    network: {
      api_port: Math.max(1, Math.min(65535, asInt(net.api_port, 8080))),
      api_token: asStr(net.api_token, '')
    },
    radio: {
      enabled: asBool(radio.enabled, true),
      reconnect_attempts: Math.max(0, Math.min(10, asInt(radio.reconnect_attempts, 3))),
      reconnect_delay_seconds: Math.max(1, Math.min(30, asInt(radio.reconnect_delay_seconds, 3))),
      connect_timeout_seconds: Math.max(2, Math.min(60, asInt(radio.connect_timeout_seconds, 10)))
    },
    announcement: {
      enabled: asBool(ann.enabled, true),
      min_volume: Math.max(0, Math.min(100, asInt(ann.min_volume, 60))),
      chime_enabled: asBool(ann.chime_enabled, true),
      display_hold_seconds: Math.max(1, Math.min(60, asInt(ann.display_hold_seconds, 6))),
      tts_engine: ttsEngine,
      piper_model: asStr(ann.piper_model, '/home/jonibox/assets/piper/de_DE-thorsten-medium.onnx'),
      piper_length_scale: Math.max(0.5, Math.min(2.0, asFloat(ann.piper_length_scale, 1.0)))
    },
    audio_normalization: {
      enabled: asBool(norm.enabled, true),
      mode: rawMode === 'track' ? 'track' : 'album',
      target_lufs: Math.max(-30, Math.min(-8, asFloat(norm.target_lufs, -18))),
      preamp_db: Math.max(-15, Math.min(15, asFloat(norm.preamp_db, 0))),
      untagged_fallback_db: Math.max(-15, Math.min(15, asFloat(norm.untagged_fallback_db, -3))),
      radio_leveling_enabled: asBool(norm.radio_leveling_enabled, true),
      radio_gain_db: Math.max(-15, Math.min(6, asFloat(norm.radio_gain_db, -4))),
      prevent_clipping: asBool(norm.prevent_clipping, true)
    }
  }
}
