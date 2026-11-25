"""Strongly typed telemetry and connection models for JoniBox Manager."""

from dataclasses import asdict, dataclass, field
from typing import Any, Optional


def _as_dict(data: Any) -> dict[str, Any]:
    """Return data when it is a dictionary, otherwise an empty dictionary."""
    return data if isinstance(data, dict) else {}


def _as_int(value: Any, default: int = 0) -> int:
    """Safely parse an integer value from dynamic API payloads."""
    if isinstance(value, bool):
        return default
    try:
        return int(value)
    except (TypeError, ValueError):
        return default


def _as_optional_int(value: Any) -> Optional[int]:
    """Safely parse an optional integer value from dynamic API payloads."""
    if value is None or isinstance(value, bool):
        return None
    try:
        return int(value)
    except (TypeError, ValueError):
        return None


def _as_float(value: Any, default: float = 0.0) -> float:
    """Safely parse a floating-point value from dynamic API payloads."""
    if isinstance(value, bool):
        return default
    try:
        return float(value)
    except (TypeError, ValueError):
        return default


def _as_str(value: Any, default: str = "") -> str:
    """Safely parse a string value from dynamic API payloads."""
    if value is None:
        return default
    return str(value)


def _as_optional_str(value: Any) -> Optional[str]:
    """Safely parse an optional non-empty string from dynamic API payloads."""
    if value is None:
        return None
    text = str(value).strip()
    return text if text else None


def _as_bool(value: Any, default: bool = False) -> bool:
    """Safely parse a boolean value from dynamic API or manifest payloads."""
    if isinstance(value, bool):
        return value
    if isinstance(value, (int, float)):
        return value != 0
    if isinstance(value, str):
        lowered = value.strip().lower()
        if lowered in ("true", "1", "yes", "ja"):
            return True
        if lowered in ("false", "0", "no", "nein", ""):
            return False
    return default


@dataclass
class ConnectionHealth:
    """Represents the connection state and latency to a JoniBox instance."""

    connected: bool = False
    host: str = "jonibox.local"
    port: int = 8080
    ip_address: Optional[str] = None
    device_name: str = "JoniBox"
    latency_ms: Optional[float] = None
    auth_required: bool = False
    error_message: Optional[str] = None
    use_https: bool = False

    @property
    def base_url(self) -> str:
        """Return the normalized HTTP/HTTPS base URL for the configured host and port."""
        scheme = "https" if self.use_https else "http"
        if (self.use_https and self.port == 443) or (not self.use_https and self.port == 80):
            return f"{scheme}://{self.host}"
        return f"{scheme}://{self.host}:{self.port}"


@dataclass
class RadioStationEntry:
    """Single station entry inside a web radio tile payload."""

    name: str
    stream_url: str
    subtitle: str = ""

    @classmethod
    def from_dict(cls, data: Any) -> "RadioStationEntry":
        """Deserialize a dictionary into a RadioStationEntry instance."""
        raw = _as_dict(data)
        return cls(
            name=_as_str(raw.get("name"), "").strip() or "Webradio",
            stream_url=_as_str(raw.get("stream_url"), "").strip(),
            subtitle=_as_str(raw.get("subtitle"), "").strip(),
        )

    def to_dict(self) -> dict[str, Any]:
        """Serialize this RadioStationEntry into a JSON-compatible dictionary."""
        return {
            "name": self.name,
            "stream_url": self.stream_url,
            "subtitle": self.subtitle,
        }


@dataclass
class PlaybackTelemetry:
    """Snapshot of the active playback track and timing reported by /api/status."""

    track_title: str = ""
    track_artist: str = ""
    track_album: str = ""
    time_pos: float = 0.0
    duration: float = 0.0
    track_index: int = 0
    media_type: str = "album"
    is_live: bool = False
    radio_state: Optional[str] = None
    station_name: str = ""
    station_index: int = 0
    station_count: int = 0

    @classmethod
    def from_dict(cls, data: Any) -> "PlaybackTelemetry":
        """Deserialize a playback dictionary into a PlaybackTelemetry instance."""
        raw = _as_dict(data)
        media_type = _as_str(raw.get("media_type"), "album").strip().lower() or "album"
        return cls(
            track_title=_as_str(raw.get("track_title"), ""),
            track_artist=_as_str(raw.get("track_artist"), ""),
            track_album=_as_str(raw.get("track_album"), ""),
            time_pos=max(0.0, _as_float(raw.get("time_pos"), 0.0)),
            duration=max(0.0, _as_float(raw.get("duration"), 0.0)),
            track_index=max(0, _as_int(raw.get("track_index"), 0)),
            media_type=media_type,
            is_live=_as_bool(raw.get("is_live", False)) or media_type == "radio",
            radio_state=_as_optional_str(raw.get("radio_state")),
            station_name=_as_str(raw.get("station_name"), ""),
            station_index=max(0, _as_int(raw.get("station_index"), 0)),
            station_count=max(0, _as_int(raw.get("station_count"), 0)),
        )


@dataclass
class VolumeTelemetry:
    """Snapshot of virtual child volume, scaled hardware volume, and limit."""

    virtual_volume: int = 35
    real_volume: float = 21.0
    max_hardware_limit: int = 60

    @classmethod
    def from_dict(cls, data: Any) -> "VolumeTelemetry":
        """Deserialize a volume dictionary into a VolumeTelemetry instance."""
        raw = _as_dict(data)
        return cls(
            virtual_volume=max(0, min(100, _as_int(raw.get("virtual_volume"), 35))),
            real_volume=max(0.0, min(100.0, _as_float(raw.get("real_volume"), 21.0))),
            max_hardware_limit=max(1, min(100, _as_int(raw.get("max_hardware_limit"), 60))),
        )


@dataclass
class WifiTelemetry:
    """Snapshot of local network and WiFi signal strength reported by /api/status."""

    connected: bool = False
    ssid: Optional[str] = None
    signal_dbm: Optional[int] = None
    signal_percent: Optional[int] = None
    ip_address: str = "127.0.0.1"
    hostname: str = ""

    @classmethod
    def from_dict(cls, data: Any) -> "WifiTelemetry":
        """Deserialize a wifi dictionary into a WifiTelemetry instance."""
        raw = _as_dict(data)
        signal_pct = _as_optional_int(raw.get("signal_percent"))
        if signal_pct is not None:
            signal_pct = max(0, min(100, signal_pct))
        return cls(
            connected=bool(raw.get("connected", False)),
            ssid=_as_optional_str(raw.get("ssid")),
            signal_dbm=_as_optional_int(raw.get("signal_dbm")),
            signal_percent=signal_pct,
            ip_address=_as_str(raw.get("ip_address"), "127.0.0.1"),
            hostname=_as_str(raw.get("hostname"), ""),
        )


@dataclass
class SystemTelemetry:
    """Snapshot of JoniBox uptime, platform identifier, and indexed album count."""

    uptime_seconds: int = 0
    platform: str = ""
    library_album_count: int = 0

    @classmethod
    def from_dict(cls, data: Any) -> "SystemTelemetry":
        """Deserialize a system dictionary into a SystemTelemetry instance."""
        raw = _as_dict(data)
        return cls(
            uptime_seconds=max(0, _as_int(raw.get("uptime_seconds"), 0)),
            platform=_as_str(raw.get("platform"), ""),
            library_album_count=max(0, _as_int(raw.get("library_album_count"), 0)),
        )


@dataclass
class AnnouncementTelemetry:
    """Snapshot of an active parent announcement reported by GET /api/status."""

    active: bool = False
    text: str = ""
    icon: str = ""
    phase: Optional[str] = None

    @classmethod
    def from_dict(cls, data: Any) -> "AnnouncementTelemetry":
        """Deserialize an announcement dictionary into an AnnouncementTelemetry instance."""
        raw = _as_dict(data)
        return cls(
            active=_as_bool(raw.get("active", False)),
            text=_as_str(raw.get("text"), ""),
            icon=_as_str(raw.get("icon"), ""),
            phase=_as_optional_str(raw.get("phase")),
        )


@dataclass
class NextAlarmTelemetry:
    """Summary of the soonest upcoming scheduled alarm."""

    id: str = ""
    label: str = ""
    time: str = ""
    in_seconds: int = 0

    @classmethod
    def from_dict(cls, data: Any) -> Optional["NextAlarmTelemetry"]:
        """Deserialize a next_alarm dictionary, returning None when empty."""
        if not isinstance(data, dict) or not data.get("time"):
            return None
        return cls(
            id=_as_str(data.get("id"), ""),
            label=_as_str(data.get("label"), "Wecker"),
            time=_as_str(data.get("time"), ""),
            in_seconds=max(0, _as_int(data.get("in_seconds"), 0)),
        )


@dataclass
class AlarmTelemetry:
    """Snapshot of active alarm clock state and next scheduled alarm."""

    state: str = "idle"
    active_alarm_id: Optional[str] = None
    label: str = ""
    time: str = ""
    sound: str = ""
    snooze_count: int = 0
    max_snooze_count: int = 0
    snooze_minutes: int = 0
    snooze_until: Optional[str] = None
    using_chime_fallback: bool = False
    next_alarm: Optional[NextAlarmTelemetry] = None

    @classmethod
    def from_dict(cls, data: Any) -> "AlarmTelemetry":
        """Deserialize an alarm dictionary into an AlarmTelemetry instance."""
        raw = _as_dict(data)
        return cls(
            state=_as_str(raw.get("state"), "idle") or "idle",
            active_alarm_id=_as_optional_str(raw.get("active_alarm_id")),
            label=_as_str(raw.get("label"), ""),
            time=_as_str(raw.get("time"), ""),
            sound=_as_str(raw.get("sound"), ""),
            snooze_count=max(0, _as_int(raw.get("snooze_count"), 0)),
            max_snooze_count=max(0, _as_int(raw.get("max_snooze_count"), 0)),
            snooze_minutes=max(0, _as_int(raw.get("snooze_minutes"), 0)),
            snooze_until=_as_optional_str(raw.get("snooze_until")),
            using_chime_fallback=_as_bool(raw.get("using_chime_fallback", False)),
            next_alarm=NextAlarmTelemetry.from_dict(raw.get("next_alarm")),
        )


@dataclass
class DeviceStatus:
    """Complete parsed response from the JoniBox GET /api/status endpoint."""

    status: str = "ok"
    device_name: str = "JoniBox"
    screen_mode: str = "idle"
    is_playing: bool = False
    is_bedtime: bool = False
    is_sleeping: bool = False
    tag_present: bool = False
    current_tag: Optional[str] = None
    last_unknown_tag: Optional[str] = None
    error_message: Optional[str] = None
    playback: PlaybackTelemetry = field(default_factory=PlaybackTelemetry)
    volume: VolumeTelemetry = field(default_factory=VolumeTelemetry)
    wifi: WifiTelemetry = field(default_factory=WifiTelemetry)
    system: SystemTelemetry = field(default_factory=SystemTelemetry)
    announcement: AnnouncementTelemetry = field(default_factory=AnnouncementTelemetry)
    alarm: AlarmTelemetry = field(default_factory=AlarmTelemetry)
    media_type: str = "album"
    is_live: bool = False
    radio_state: Optional[str] = None
    radio_error_message: Optional[str] = None
    station_name: str = ""
    station_index: int = 0
    station_count: int = 0

    @property
    def is_radio(self) -> bool:
        """Return True when active playback represents a live web radio stream."""
        return self.media_type == "radio" or self.is_live

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> "DeviceStatus":
        """Deserialize a raw GET /api/status JSON object into DeviceStatus."""
        raw = _as_dict(data)
        media_type = _as_str(raw.get("media_type"), "album").strip().lower() or "album"
        is_live = _as_bool(raw.get("is_live", False)) or media_type == "radio"

        playback_raw = _as_dict(raw.get("playback"))
        if not playback_raw:
            playback_raw = {
                "track_title": raw.get("track_title"),
                "track_artist": raw.get("track_artist"),
                "track_album": raw.get("track_album"),
                "time_pos": raw.get("time_pos"),
                "duration": raw.get("duration"),
                "track_index": raw.get("track_index"),
                "media_type": media_type,
                "is_live": is_live,
                "radio_state": raw.get("radio_state"),
                "station_name": raw.get("station_name"),
                "station_index": raw.get("station_index"),
                "station_count": raw.get("station_count"),
            }
        else:
            playback_raw = {
                "media_type": media_type,
                "is_live": is_live,
                "radio_state": raw.get("radio_state"),
                "station_name": raw.get("station_name"),
                "station_index": raw.get("station_index"),
                "station_count": raw.get("station_count"),
                **playback_raw,
            }

        volume_raw = _as_dict(raw.get("volume"))
        if not volume_raw:
            volume_raw = {
                "virtual_volume": raw.get("virtual_volume"),
                "real_volume": raw.get("real_volume"),
                "max_hardware_limit": raw.get("max_hardware_limit"),
            }

        return cls(
            status=_as_str(raw.get("status"), "ok"),
            device_name=_as_str(raw.get("device_name"), "JoniBox") or "JoniBox",
            screen_mode=_as_str(raw.get("screen_mode"), "idle"),
            is_playing=bool(raw.get("is_playing", False)),
            is_bedtime=bool(raw.get("is_bedtime", False)),
            is_sleeping=bool(raw.get("is_sleeping", False)),
            tag_present=bool(raw.get("tag_present", False)),
            current_tag=_as_optional_str(raw.get("current_tag")),
            last_unknown_tag=_as_optional_str(raw.get("last_unknown_tag")),
            error_message=_as_optional_str(raw.get("error_message")),
            playback=PlaybackTelemetry.from_dict(playback_raw),
            volume=VolumeTelemetry.from_dict(volume_raw),
            wifi=WifiTelemetry.from_dict(raw.get("wifi")),
            system=SystemTelemetry.from_dict(raw.get("system")),
            announcement=AnnouncementTelemetry.from_dict(raw.get("announcement")),
            alarm=AlarmTelemetry.from_dict(raw.get("alarm")),
            media_type=media_type,
            is_live=is_live,
            radio_state=_as_optional_str(raw.get("radio_state")),
            radio_error_message=_as_optional_str(raw.get("radio_error_message")),
            station_name=_as_str(raw.get("station_name"), ""),
            station_index=max(0, _as_int(raw.get("station_index"), 0)),
            station_count=max(0, _as_int(raw.get("station_count"), 0)),
        )

    def to_dict(self) -> dict[str, Any]:
        """Serialize the DeviceStatus dataclass into a JSON-compatible dictionary."""
        return asdict(self)


@dataclass
class SpotifyTrackPreview:
    """Metadata preview for a single track inside a Spotify album or playlist."""

    track_number: int
    title: str
    artist: str = ""
    duration_seconds: int = 0
    track_url: str = ""

    @classmethod
    def from_dict(cls, data: Any) -> "SpotifyTrackPreview":
        """Deserialize a raw track dictionary into a SpotifyTrackPreview instance."""
        raw = _as_dict(data)
        duration_val = raw.get("duration_seconds")
        if duration_val is None:
            duration_val = raw.get("duration")
        return cls(
            track_number=max(0, _as_int(raw.get("track_number"), 0)),
            title=_as_str(raw.get("title") if raw.get("title") is not None else raw.get("name"), ""),
            artist=_as_str(raw.get("artist"), ""),
            duration_seconds=max(0, _as_int(duration_val, 0)),
            track_url=_as_str(
                raw.get("track_url") if raw.get("track_url") is not None else raw.get("url"),
                "",
            ),
        )


@dataclass
class SpotifyAlbumMetadata:
    """Normalized Spotify album, playlist, or track metadata for UI preview and import."""

    source_url: str
    canonical_url: str
    spotify_id: str
    source_type: str = "album"
    title: str = ""
    artist: str = ""
    track_count: int = 0
    cover_url: Optional[str] = None
    tracks: list[SpotifyTrackPreview] = field(default_factory=list)
    cover_image_bytes: Optional[bytes] = field(default=None, repr=False)
    audiobook: bool = False
    tag_id: str = ""

    @property
    def total_duration_seconds(self) -> int:
        """Return total duration across all previewed tracks in seconds."""
        return sum(max(0, track.duration_seconds) for track in self.tracks)

    @classmethod
    def from_dict(cls, data: Any) -> "SpotifyAlbumMetadata":
        """Deserialize a raw metadata dictionary into SpotifyAlbumMetadata."""
        raw = _as_dict(data)
        raw_tracks = raw.get("tracks")
        tracks = (
            [SpotifyTrackPreview.from_dict(item) for item in raw_tracks if isinstance(item, dict)]
            if isinstance(raw_tracks, list)
            else []
        )
        raw_count = _as_optional_int(raw.get("track_count"))
        track_count = max(0, raw_count) if raw_count is not None else len(tracks)
        if track_count == 0 and tracks:
            track_count = len(tracks)

        raw_cover_bytes = raw.get("cover_image_bytes")
        cover_bytes = (
            bytes(raw_cover_bytes)
            if isinstance(raw_cover_bytes, (bytes, bytearray))
            else None
        )
        source_url = _as_str(raw.get("source_url"), "")
        canonical_url = _as_str(raw.get("canonical_url"), source_url)
        source_type = _as_str(raw.get("source_type"), "album").lower() or "album"
        if source_type not in ("album", "playlist", "track", "local"):
            source_type = "album"

        audiobook = _as_bool(raw.get("audiobook", False))

        return cls(
            source_url=source_url,
            canonical_url=canonical_url,
            spotify_id=_as_str(raw.get("spotify_id"), ""),
            source_type=source_type,
            title=_as_str(raw.get("title") if raw.get("title") is not None else raw.get("name"), ""),
            artist=_as_str(raw.get("artist"), ""),
            track_count=track_count,
            cover_url=_as_optional_str(raw.get("cover_url")),
            tracks=tracks,
            cover_image_bytes=cover_bytes,
            audiobook=audiobook,
            tag_id=_as_str(raw.get("tag_id"), "").strip(),
        )


@dataclass
class ImportProgressUpdate:
    """Real-time progress snapshot emitted during the Spotify import pipeline."""

    stage: str
    progress: float
    message: str
    current_track: int = 0
    total_tracks: int = 0
    track_title: str = ""
    track_number: Optional[int] = None
    track_status: str = ""
    track_error: Optional[str] = None

    def __post_init__(self) -> None:
        self.progress = max(0.0, min(1.0, float(self.progress)))
        self.current_track = max(0, int(self.current_track))
        self.total_tracks = max(0, int(self.total_tracks))
        if self.track_number is not None:
            self.track_number = max(0, int(self.track_number))
        self.track_status = str(self.track_status or "").strip().lower()
        if self.track_error is not None:
            clean_err = str(self.track_error).strip()
            self.track_error = clean_err if clean_err else None


@dataclass
class AlbumImportResult:
    """Outcome summary produced after downloading, packaging, and deploying an album."""

    success: bool
    tag_id: str
    titel: str
    interpret: str
    folder_name: str
    track_count: int = 0
    deploy_method: str = ""
    local_package_path: Optional[str] = None
    error_message: Optional[str] = None
    audiobook: bool = False
    media_type: str = "album"
    station_count: int = 0


@dataclass
class PreparedAlbumEntry:
    """Metadata summary for a locally staged album or radio tile ready for upload."""

    folder_name: str
    folder_path: str
    titel: str = ""
    interpret: str = ""
    tag_id: str = ""
    track_count: int = 0
    audiobook: bool = False
    has_cover: bool = False
    media_type: str = "album"
    stream_url: str = ""
    station_count: int = 0

    @property
    def has_tag(self) -> bool:
        """Return True when an NFC tag UID has already been assigned to this package."""
        return bool(self.tag_id.strip())

    @property
    def is_radio(self) -> bool:
        """Return True when this staged entry represents a web radio tile."""
        return self.media_type == "radio"

    @classmethod
    def from_dict(cls, data: Any) -> "PreparedAlbumEntry":
        """Deserialize a dictionary into a PreparedAlbumEntry instance."""
        raw = _as_dict(data)
        folder_name = _as_str(raw.get("folder_name"), "").strip()
        folder_path = _as_str(raw.get("folder_path"), "").strip()
        titel = _as_str(raw.get("titel"), "").strip() or folder_name
        media_type = _as_str(raw.get("media_type") or raw.get("type"), "album").strip().lower() or "album"
        return cls(
            folder_name=folder_name,
            folder_path=folder_path,
            titel=titel,
            interpret=_as_str(raw.get("interpret"), "").strip() or "Unbekannter Künstler",
            tag_id=_as_str(raw.get("tag_id"), "").strip(),
            track_count=max(0, _as_int(raw.get("track_count"), 0)),
            audiobook=_as_bool(raw.get("audiobook", False)),
            has_cover=bool(raw.get("has_cover", False)),
            media_type=media_type,
            stream_url=_as_str(raw.get("stream_url"), "").strip(),
            station_count=max(0, _as_int(raw.get("station_count"), 0)),
        )

    def to_dict(self) -> dict[str, Any]:
        """Serialize this PreparedAlbumEntry into a JSON-compatible dictionary."""
        return asdict(self)


@dataclass
class TrackStatisticsItem:
    """Playback statistics for a single track inside an album."""

    track_index: int = 0
    filename: str = ""
    play_count: int = 0
    completed_count: int = 0
    skipped_count: int = 0
    aborted_count: int = 0
    total_listen_seconds: float = 0.0
    last_played_at: Optional[str] = None

    @classmethod
    def from_dict(cls, data: Any, fallback_filename: str = "") -> "TrackStatisticsItem":
        """Deserialize a raw track statistics dictionary."""
        raw = _as_dict(data)
        filename = _as_optional_str(raw.get("filename")) or fallback_filename
        return cls(
            track_index=max(0, _as_int(raw.get("track_index"), 0)),
            filename=filename,
            play_count=max(0, _as_int(raw.get("play_count"), 0)),
            completed_count=max(0, _as_int(raw.get("completed_count"), 0)),
            skipped_count=max(0, _as_int(raw.get("skipped_count"), 0)),
            aborted_count=max(0, _as_int(raw.get("aborted_count"), 0)),
            total_listen_seconds=max(0.0, _as_float(raw.get("total_listen_seconds"), 0.0)),
            last_played_at=_as_optional_str(raw.get("last_played_at")),
        )


@dataclass
class AlbumStatisticsSummary:
    """Summary counters for a single album."""

    play_count: int = 0
    completed_count: int = 0
    total_listen_seconds: float = 0.0
    first_played_at: Optional[str] = None
    last_played_at: Optional[str] = None

    @classmethod
    def from_dict(cls, data: Any) -> "AlbumStatisticsSummary":
        """Deserialize an album_stats summary dictionary."""
        raw = _as_dict(data)
        return cls(
            play_count=max(0, _as_int(raw.get("play_count"), 0)),
            completed_count=max(0, _as_int(raw.get("completed_count"), 0)),
            total_listen_seconds=max(0.0, _as_float(raw.get("total_listen_seconds"), 0.0)),
            first_played_at=_as_optional_str(raw.get("first_played_at")),
            last_played_at=_as_optional_str(raw.get("last_played_at")),
        )


@dataclass
class AlbumStatisticsEntry:
    """Full statistics and track breakdown for a single library album."""

    id: str = ""
    folder: str = ""
    tag_id: str = ""
    titel: str = ""
    interpret: str = ""
    audiobook: bool = False
    track_count: int = 0
    album_stats: AlbumStatisticsSummary = field(default_factory=AlbumStatisticsSummary)
    tracks: list[TrackStatisticsItem] = field(default_factory=list)
    media_type: str = "album"
    station_count: int = 0

    @property
    def is_radio(self) -> bool:
        """Return True when this statistics entry represents a web radio tile."""
        return self.media_type == "radio"

    @classmethod
    def from_dict(cls, data: Any) -> "AlbumStatisticsEntry":
        """Deserialize an album statistics entry from /api/library/statistics."""
        raw = _as_dict(data)
        raw_tracks = raw.get("tracks")
        tracks: list[TrackStatisticsItem] = []
        if isinstance(raw_tracks, dict):
            for key, value in raw_tracks.items():
                tracks.append(
                    TrackStatisticsItem.from_dict(value, fallback_filename=str(key))
                )
        elif isinstance(raw_tracks, list):
            for entry in raw_tracks:
                if isinstance(entry, dict):
                    tracks.append(TrackStatisticsItem.from_dict(entry))

        tracks.sort(key=lambda item: (item.track_index, item.filename.lower()))
        raw_audiobook = raw.get("audiobook", False)
        if isinstance(raw_audiobook, str):
            audiobook = raw_audiobook.strip().lower() in ("true", "1", "yes", "ja")
        else:
            audiobook = bool(raw_audiobook)

        folder = _as_str(raw.get("folder"), "")
        album_id = _as_str(raw.get("id"), "") or folder or _as_str(raw.get("tag_id"), "")
        media_type = _as_str(raw.get("media_type") or raw.get("type"), "album").strip().lower() or "album"
        station_count = max(0, _as_int(raw.get("station_count"), 0))
        track_count = max(0, _as_int(raw.get("track_count"), len(tracks)))
        if track_count == 0 and tracks and media_type != "radio":
            track_count = len(tracks)

        return cls(
            id=album_id,
            folder=folder,
            tag_id=_as_str(raw.get("tag_id"), ""),
            titel=_as_str(raw.get("titel"), "") or folder or album_id,
            interpret=_as_str(raw.get("interpret"), ""),
            audiobook=audiobook,
            track_count=track_count,
            album_stats=AlbumStatisticsSummary.from_dict(raw.get("album_stats")),
            tracks=tracks,
            media_type=media_type,
            station_count=station_count,
        )


@dataclass
class LibraryStatisticsOverview:
    """Aggregated statistics across all albums returned by GET /api/library/statistics."""

    total_albums: int = 0
    albums_played: int = 0
    total_album_plays: int = 0
    total_album_completions: int = 0
    total_listen_seconds: float = 0.0
    total_track_plays: int = 0
    total_track_completions: int = 0
    total_track_skips: int = 0
    total_track_aborts: int = 0
    albums: list[AlbumStatisticsEntry] = field(default_factory=list)

    @classmethod
    def from_dict(cls, data: Any) -> "LibraryStatisticsOverview":
        """Deserialize GET /api/library/statistics response, computing fallback totals if needed."""
        raw = _as_dict(data)
        raw_albums = raw.get("albums")
        albums = (
            [AlbumStatisticsEntry.from_dict(item) for item in raw_albums if isinstance(item, dict)]
            if isinstance(raw_albums, list)
            else []
        )

        summary = _as_dict(raw.get("summary"))
        if summary:
            return cls(
                total_albums=max(0, _as_int(summary.get("total_albums"), len(albums))),
                albums_played=max(0, _as_int(summary.get("albums_played"), 0)),
                total_album_plays=max(0, _as_int(summary.get("total_album_plays"), 0)),
                total_album_completions=max(0, _as_int(summary.get("total_album_completions"), 0)),
                total_listen_seconds=max(0.0, _as_float(summary.get("total_listen_seconds"), 0.0)),
                total_track_plays=max(0, _as_int(summary.get("total_track_plays"), 0)),
                total_track_completions=max(0, _as_int(summary.get("total_track_completions"), 0)),
                total_track_skips=max(0, _as_int(summary.get("total_track_skips"), 0)),
                total_track_aborts=max(0, _as_int(summary.get("total_track_aborts"), 0)),
                albums=albums,
            )

        return cls(
            total_albums=len(albums),
            albums_played=sum(1 for album in albums if album.album_stats.play_count > 0),
            total_album_plays=sum(album.album_stats.play_count for album in albums),
            total_album_completions=sum(album.album_stats.completed_count for album in albums),
            total_listen_seconds=round(
                sum(album.album_stats.total_listen_seconds for album in albums), 2
            ),
            total_track_plays=sum(
                track.play_count for album in albums for track in album.tracks
            ),
            total_track_completions=sum(
                track.completed_count for album in albums for track in album.tracks
            ),
            total_track_skips=sum(
                track.skipped_count for album in albums for track in album.tracks
            ),
            total_track_aborts=sum(
                track.aborted_count for album in albums for track in album.tracks
            ),
            albums=albums,
        )
