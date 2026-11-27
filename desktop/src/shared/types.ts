export interface ConnectionHealth {
  connected: boolean
  host: string
  port: number
  ip_address: string | null
  device_name: string
  latency_ms: number | null
  auth_required: boolean
  error_message: string | null
  use_https: boolean
}

export interface RadioStationEntry {
  name: string
  stream_url: string
  subtitle: string
}

export interface PlaybackTelemetry {
  track_title: string
  track_artist: string
  track_album: string
  time_pos: number
  duration: number
  track_index: number
  media_type: string
  is_live: boolean
  radio_state: string | null
  station_name: string
  station_index: number
  station_count: number
}

export interface VolumeTelemetry {
  virtual_volume: number
  real_volume: number
  max_hardware_limit: number
}

export interface WifiTelemetry {
  connected: boolean
  ssid: string | null
  signal_dbm: number | null
  signal_percent: number | null
  ip_address: string
  hostname: string
}

export interface SystemTelemetry {
  uptime_seconds: number
  platform: string
  library_album_count: number
}

export interface AnnouncementTelemetry {
  active: boolean
  text: string
  icon: string
  phase: string | null
}

export interface NextAlarmTelemetry {
  id: string
  label: string
  time: string
  in_seconds: number
}

export interface AlarmTelemetry {
  state: string
  active_alarm_id: string | null
  label: string
  time: string
  sound: string
  snooze_count: number
  max_snooze_count: number
  snooze_minutes: number
  snooze_until: string | null
  using_chime_fallback: boolean
  next_alarm: NextAlarmTelemetry | null
}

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
  playback: PlaybackTelemetry
  volume: VolumeTelemetry
  wifi: WifiTelemetry
  system: SystemTelemetry
  announcement: AnnouncementTelemetry
  alarm: AlarmTelemetry
  media_type: string
  is_live: boolean
  radio_state: string | null
  radio_error_message: string | null
  station_name: string
  station_index: number
  station_count: number
}

export interface VolumeConfig {
  max_hardware_limit: number
  current_virtual_volume: number
  startup_volume: number
}

export interface PlaybackConfig {
  grace_period_seconds: number
  seek_step_seconds: number
}

export interface DisplayConfig {
  idle_timeout_seconds: number
  sleep_mode_enabled: boolean
  day_mascot_start: string
  day_mascot_end: string
  ambient_ui_enabled: boolean
}

export interface UsageLimitsConfig {
  enabled: boolean
  morning_start: string
  evening_end: string
  weekend_morning_start: string
  weekend_evening_end: string
}

export interface NetworkConfig {
  api_port: number
  api_token: string
}

export interface RadioConfig {
  enabled: boolean
  reconnect_attempts: number
  reconnect_delay_seconds: number
  connect_timeout_seconds: number
}

export interface AnnouncementConfig {
  enabled: boolean
  min_volume: number
  chime_enabled: boolean
  display_hold_seconds: number
  tts_engine: 'auto' | 'piper' | 'pico2wave' | 'espeak-ng' | 'chime_only'
  piper_model: string
  piper_length_scale: number
}

export interface AudioNormalizationConfig {
  enabled: boolean
  mode: 'album' | 'track'
  target_lufs: number
  preamp_db: number
  untagged_fallback_db: number
  radio_leveling_enabled: boolean
  radio_gain_db: number
  prevent_clipping: boolean
}

export interface JoniBoxConfig {
  version: number
  device_name: string
  volume: VolumeConfig
  playback: PlaybackConfig
  display: DisplayConfig
  usage_limits: UsageLimitsConfig
  network: NetworkConfig
  radio: RadioConfig
  announcement: AnnouncementConfig
  audio_normalization: AudioNormalizationConfig
}

export interface LibraryTrackInfo {
  filename: string
  title: string
  track_number: number
  duration?: number
}

export interface LibraryAlbum {
  id: string
  folder: string
  tag_id: string
  assigned: boolean
  type: string
  media_type: string
  titel: string
  interpret: string
  audiobook: boolean
  stream_url: string
  stations: RadioStationEntry[]
  station_count: number
  saved_track_index: number
  saved_time_pos: number
  track_count: number
  files: string[]
  tracks: LibraryTrackInfo[]
  cover: string | null
  has_cover: boolean
  cover_url: string | null
  path: string
}

export interface TrackStatisticsItem {
  track_index: number
  filename: string
  play_count: number
  completed_count: number
  skipped_count: number
  aborted_count: number
  total_listen_seconds: number
  last_played_at: string | null
}

export interface AlbumStatisticsSummary {
  play_count: number
  completed_count: number
  total_listen_seconds: number
  first_played_at: string | null
  last_played_at: string | null
}

export interface AlbumStatisticsEntry {
  id: string
  folder: string
  tag_id: string
  titel: string
  interpret: string
  audiobook: boolean
  track_count: number
  album_stats: AlbumStatisticsSummary
  tracks: TrackStatisticsItem[]
  media_type: string
  station_count: number
}

export interface LibraryStatisticsOverview {
  total_albums: number
  albums_played: number
  total_album_plays: number
  total_album_completions: number
  total_listen_seconds: number
  total_track_plays: number
  total_track_completions: number
  total_track_skips: number
  total_track_aborts: number
  albums: AlbumStatisticsEntry[]
}

export interface AlarmItem {
  id: string
  time: string
  label: string
  enabled: boolean
  weekdays: number[]
  sound: string
  volume: number
  fade_in_seconds: number
  snooze_minutes: number
  max_snooze_count: number
  max_ring_minutes?: number
}

export interface AlarmSound {
  id: string
  name: string
  filename: string
}

export interface AlarmsResponse {
  alarms: AlarmItem[]
  runtime: AlarmTelemetry
}

export interface AnnouncementPreset {
  id: string
  label: string
  text: string
  icon: string
}

export interface AlbumSearchResult {
  provider_id: string
  item_id: string
  source_url: string
  title: string
  artist: string
  item_type: 'album' | 'audiobook' | 'series' | 'podcast' | 'playlist' | 'single'
  year: string | null
  track_count: number | null
  cover_url: string | null
  audiobook_default: boolean
  badge_label: string
  extra: Record<string, unknown>
}

export interface ArtistSearchResult {
  provider_id: string
  artist_id: string
  name: string
  subtitle: string
  thumbnail_url: string | null
}

export interface TrackItem {
  track_number: number
  title: string
  artist: string
  duration_seconds: number
  download_ref: string
  is_available: boolean
  availability_reason: string
  chapter_start_sec: number | null
  chapter_end_sec: number | null
  mime_hint: string
}

export interface AlbumDetail {
  provider_id: string
  item_id: string
  source_url: string
  title: string
  artist: string
  item_type: string
  year: string | null
  cover_url: string | null
  cover_data_url: string | null
  tracks: TrackItem[]
  audiobook_default: boolean
  supports_chapter_split: boolean
  chapter_split_enabled: boolean
  master_source_ref: string
  tag_id: string
}

export interface ImportProgressUpdate {
  stage: string
  progress: number
  message: string
  current_track: number
  total_tracks: number
  track_title: string
  track_number: number | null
  track_status: string
  track_error: string | null
}

export interface AlbumImportResult {
  success: boolean
  tag_id: string
  titel: string
  interpret: string
  folder_name: string
  track_count: number
  deploy_method: string
  local_package_path: string | null
  error_message: string | null
  audiobook: boolean
  media_type: string
  station_count: number
}

export interface PreparedAlbumEntry {
  folder_name: string
  folder_path: string
  titel: string
  interpret: string
  tag_id: string
  track_count: number
  audiobook: boolean
  has_cover: boolean
  media_type: string
  stream_url: string
  station_count: number
  cover_data_url?: string | null
}

export interface RadioStationPreset {
  stationuuid: string
  name: string
  stream_url: string
  country: string
  tags: string
  codec: string
  bitrate: number
  favicon: string
  votes: number
  homepage: string
}

export interface StreamCheckResult {
  ok: boolean
  resolved_url: string
  content_type: string
  status_code: number | null
  error_message: string
}

export interface BackupRestorePreview {
  dry_run: boolean
  archive_version?: number
  created_at?: string
  device_name?: string
  counts?: {
    config_keys?: number
    alarms?: number
    albums?: number
    radio_tiles?: number
    statistics?: number
  }
  restored?: {
    albums?: number
    radio_tiles?: number
    statistics?: number
    alarms?: number
  }
  warnings?: string[]
  [key: string]: unknown
}

export interface BackupRestoreOptions {
  restore_config: boolean
  restore_alarms: boolean
  restore_library_metadata: boolean
  restore_statistics: boolean
}

export interface LibraryNormalizationSummary {
  library_root: string
  total_albums: number
  processed_albums: number
  tagged_files: number
  skipped_files: number
  failed_files: number
  errors: string[]
}

export interface NormalizationProgress {
  current: number
  total: number
  folderName: string
}

export interface DeployAlbumRequest {
  detail: AlbumDetail
  tagId: string
  titel: string
  interpret: string
  audiobook: boolean
  transferMode: 'auto' | 'rest' | 'smb'
  smbShareRoot?: string
  normalizeAudio?: boolean
}

export interface DeployRadioRequest {
  titel: string
  interpret: string
  tagId: string
  stations: RadioStationEntry[]
  coverDataUrl?: string | null
  transferMode: 'auto' | 'rest' | 'smb'
  smbShareRoot?: string
}

export interface UpdateAlbumPayload {
  titel?: string
  interpret?: string
  audiobook?: boolean
  tag_id?: string
  force_reassign?: boolean
  tracks?: Array<{ filename: string; title: string; track_number: number }>
  stream_url?: string
  stations?: RadioStationEntry[]
}

export interface JoniBoxIpcApi {
  transport: {
    configure: (params: {
      host?: string
      port?: number
      apiToken?: string
      smbShareRoot?: string
    }) => Promise<void>
    checkConnection: () => Promise<ConnectionHealth>
    getStatus: () => Promise<DeviceStatus>
    getSettings: () => Promise<JoniBoxConfig>
    updateSettings: (payload: Record<string, unknown>) => Promise<JoniBoxConfig>
    getLastUnknownTag: () => Promise<string | null>
    getLibrary: () => Promise<LibraryAlbum[]>
    getAlbumCoverDataUrl: (albumId: string) => Promise<string | null>
    updateAlbum: (albumId: string, changes: UpdateAlbumPayload) => Promise<Record<string, unknown>>
    uploadAlbumCover: (albumId: string, dataUrl: string) => Promise<Record<string, unknown>>
    deleteAlbum: (albumId: string) => Promise<boolean>
    rescanLibrary: () => Promise<boolean>
    resetAlbumProgress: (albumId: string) => Promise<Record<string, unknown>>
    resetAlbumStatistics: (albumId: string) => Promise<Record<string, unknown>>
    getAlbumStatistics: (albumId: string) => Promise<Record<string, unknown>>
    getStatistics: () => Promise<LibraryStatisticsOverview>
    getAnnouncementPresets: () => Promise<AnnouncementPreset[]>
    sendTtsAnnouncement: (params: {
      text?: string
      icon?: string
      preset_id?: string
      resume_playback?: boolean
    }) => Promise<Record<string, unknown>>
    dismissAnnouncement: () => Promise<boolean>
    getAlarms: () => Promise<AlarmsResponse>
    getAlarmSounds: () => Promise<AlarmSound[]>
    createAlarm: (alarmData: Record<string, unknown>) => Promise<Record<string, unknown>>
    updateAlarm: (alarmId: string, alarmData: Record<string, unknown>) => Promise<Record<string, unknown>>
    deleteAlarm: (alarmId: string) => Promise<boolean>
    toggleAlarm: (alarmId: string, enabled?: boolean) => Promise<Record<string, unknown>>
    testAlarm: (alarmId: string) => Promise<Record<string, unknown>>
    snoozeAlarm: () => Promise<boolean>
    dismissAlarm: () => Promise<boolean>
    rebootDevice: () => Promise<boolean>
    restartPlayer: () => Promise<boolean>
    shutdownDevice: () => Promise<boolean>
    getWebappUrls: () => Promise<{ webappUrl: string; setupUrl: string }>
    saveBackupSnapshot: (backupDir: string, keepLast?: number) => Promise<{ path: string; filename: string }>
    previewBackupRestore: (zipPath: string) => Promise<{ preview: BackupRestorePreview; filename: string; zipPath: string }>
    applyBackupRestore: (zipPath: string, options: BackupRestoreOptions) => Promise<BackupRestorePreview>
  }
  discovery: {
    discover: (params: { host?: string; port?: number; apiToken?: string }) => Promise<ConnectionHealth>
  }
  media: {
    searchMusic: (
      query: string,
      searchType: 'album' | 'artist' | 'playlist',
      limit?: number
    ) => Promise<{ albums: AlbumSearchResult[]; artists: ArtistSearchResult[] }>
    getArtistAlbums: (artistId: string, includeSingles?: boolean) => Promise<AlbumSearchResult[]>
    searchAudiobooks: (
      query: string,
      sourceFilter?: string,
      limit?: number
    ) => Promise<{ results: AlbumSearchResult[]; warnings: string[] }>
    getCuratedSection: (section: string) => Promise<AlbumSearchResult[]>
    getAlbumDetail: (
      providerId: string,
      itemId: string,
      extra?: Record<string, unknown>
    ) => Promise<AlbumDetail>
    loadFromLink: (url: string) => Promise<AlbumDetail>
    loadLocalFolder: (folderPath: string) => Promise<AlbumDetail>
    lookupCoverOnline: (title: string, artist: string) => Promise<string | null>
    deployAlbum: (req: DeployAlbumRequest) => Promise<AlbumImportResult>
    prepareAlbum: (req: DeployAlbumRequest) => Promise<AlbumImportResult>
    deployRadioTile: (req: DeployRadioRequest) => Promise<AlbumImportResult>
    prepareRadioTile: (req: DeployRadioRequest) => Promise<AlbumImportResult>
    listPreparedAlbums: () => Promise<PreparedAlbumEntry[]>
    loadPreparedAlbumAsDetail: (folderName: string) => Promise<AlbumDetail>
    deployPreparedAlbum: (
      folderName: string,
      transferMode: 'auto' | 'rest' | 'smb',
      smbShareRoot?: string
    ) => Promise<AlbumImportResult>
    deployAllPrepared: (
      transferMode: 'auto' | 'rest' | 'smb',
      smbShareRoot?: string
    ) => Promise<AlbumImportResult[]>
    deletePreparedAlbum: (folderName: string) => Promise<boolean>
    cancelImport: () => Promise<void>
    searchRadioBrowser: (
      query: string,
      countryCode?: string,
      limit?: number
    ) => Promise<RadioStationPreset[]>
    testRadioStream: (url: string) => Promise<StreamCheckResult>
    normalizeLibraryOverSmb: (smbShareRoot?: string) => Promise<LibraryNormalizationSummary>
  }
  system: {
    pickFolder: (title?: string) => Promise<string | null>
    pickImageDataUrl: () => Promise<string | null>
    pickZipFile: () => Promise<string | null>
    openExternal: (url: string) => Promise<void>
    getDefaultPaths: () => Promise<{ backupDir: string; smbShareRoot: string }>
  }
  events: {
    onImportProgress: (cb: (update: ImportProgressUpdate) => void) => () => void
    onNormalizationProgress: (cb: (progress: NormalizationProgress) => void) => () => void
  }
}
