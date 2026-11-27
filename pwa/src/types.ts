export interface DeviceStatus {
  status: string
  device_name: string
  screen_mode: string
  is_playing: boolean
  is_bedtime: boolean
  is_sleeping: boolean
  tag_present: boolean
  current_tag: string | null
  last_unknown_tag: string | null
  error_message: string | null
  media_type?: string
  is_live?: boolean
  radio_state?: string | null
  station_name?: string
  playback?: {
    track_title?: string
    track_artist?: string
    track_album?: string
    time_pos?: number
    duration?: number
    is_live?: boolean
    station_name?: string
  }
  volume?: {
    virtual_volume?: number
    real_volume?: number
    max_hardware_limit?: number
  }
  wifi?: {
    connected?: boolean
    ssid?: string | null
    ip_address?: string
  }
  system?: {
    uptime_seconds?: number
    library_album_count?: number
  }
  announcement?: {
    active?: boolean
    text?: string
    icon?: string
  }
  alarm?: {
    state?: string
    label?: string
    time?: string
    snooze_minutes?: number
  }
}

export interface AnnouncementPreset {
  id: string
  label: string
  text: string
  icon: string
}

export interface AlarmItem {
  id: string
  time: string
  label: string
  enabled: boolean
  weekdays: number[]
  repeat_summary?: string
  sound: string
  sound_label?: string
  target_volume: number
  fade_in_seconds: number
  snooze_minutes: number
  max_snooze_count: number
  auto_stop_minutes: number
  bypass_bedtime?: boolean
}

export interface AlarmSound {
  id: string
  name: string
  label?: string
  filename: string
}

export interface LibraryAlbum {
  id: string
  folder: string
  tag_id: string
  titel: string
  interpret: string
  audiobook: boolean
  media_type: string
  has_cover: boolean
  cover_url: string | null
  track_count: number
  station_count: number
  saved_track_index: number
  saved_time_pos: number
}

export interface AlbumStatisticsResponse {
  album_stats?: {
    play_count?: number
    completed_count?: number
    total_listen_seconds?: number
  }
}

export interface JoniBoxSettings {
  volume?: {
    max_hardware_limit?: number
  }
  usage_limits?: {
    enabled?: boolean
    morning_start?: string
    evening_end?: string
  }
  radio?: {
    enabled?: boolean
  }
  audio_normalization?: {
    enabled?: boolean
    mode?: 'album' | 'track'
    radio_leveling_enabled?: boolean
  }
  display?: {
    ambient_ui_enabled?: boolean
  }
  announcement?: {
    enabled?: boolean
    chime_enabled?: boolean
    min_volume?: number
    tts_engine?: string
    piper_length_scale?: number
  }
}

export interface BackupPreviewResponse {
  snapshot_meta?: { created_at?: string }
  matched_albums?: unknown[]
  radio_tiles?: unknown[]
  missing_audio_albums?: unknown[]
  alarms?: { snapshot_count?: number }
  config?: { changes?: string[] }
  restored?: {
    albums?: number
    radio_tiles?: number
    statistics?: number
  }
}

export interface SetupStatusResponse {
  ca_available: boolean
  https_active?: boolean
}
