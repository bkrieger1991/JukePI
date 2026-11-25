"""Announcement preset catalog, chime synthesis, offline TTS, and voice-clip staging."""

from dataclasses import dataclass, field
import logging
import math
import os
import shutil
import struct
import subprocess
import tempfile
from typing import Optional
import uuid
import wave

logger = logging.getLogger(__name__)

MAX_ANNOUNCEMENT_TEXT_LENGTH = 200
MAX_AUDIO_UPLOAD_BYTES = 10 * 1024 * 1024
ALLOWED_AUDIO_EXTENSIONS = {".wav", ".mp3", ".ogg", ".webm", ".m4a"}
DEFAULT_TTS_ICON = "📢"
DEFAULT_VOICE_ICON = "🎙️"
DEFAULT_VOICE_CAPTION = "Sprachnachricht von Mama & Papa"


@dataclass(frozen=True)
class AnnouncementPreset:
    """Predefined German household announcement quick-button."""

    id: str
    icon: str
    text: str
    label: str

    def to_dict(self) -> dict[str, str]:
        """Serialize preset into a JSON-compatible dictionary."""
        return {
            "id": self.id,
            "icon": self.icon,
            "text": self.text,
            "label": self.label,
        }


DEFAULT_ANNOUNCEMENT_PRESETS: tuple[AnnouncementPreset, ...] = (
    AnnouncementPreset(
        id="essen",
        icon="🍽️",
        text="Essen ist fertig!",
        label="Essen ist fertig!",
    ),
    AnnouncementPreset(
        id="zaehne",
        icon="🦷",
        text="Zeit zum Zähneputzen!",
        label="Zähneputzen",
    ),
    AnnouncementPreset(
        id="schlafen",
        icon="🛏️",
        text="Gleich ist Schlafenszeit!",
        label="Schlafenszeit",
    ),
    AnnouncementPreset(
        id="kommen",
        icon="👋",
        text="Komm bitte kurz zu Mama & Papa!",
        label="Kurz kommen",
    ),
    AnnouncementPreset(
        id="los",
        icon="🧥",
        text="Wir müssen los – bitte Schuhe anziehen!",
        label="Schuhe anziehen",
    ),
)


@dataclass
class PreparedAnnouncement:
    """Prepared announcement payload ready for playback by StateMachine."""

    text: str
    icon: str
    audio_files: list[str]
    source: str
    tts_backend: Optional[str] = None
    cleanup_paths: list[str] = field(default_factory=list)


class AnnouncementManager:
    """Generates chime audio, synthesizes German TTS, and stages uploaded voice clips."""

    def __init__(self, temp_dir: Optional[str] = None) -> None:
        self.temp_dir: str = temp_dir or os.path.join(tempfile.gettempdir(), "jonibox_announce")
        os.makedirs(self.temp_dir, exist_ok=True)
        self._chime_path: str = os.path.join(self.temp_dir, "chime.wav")

    @staticmethod
    def get_presets() -> list[dict[str, str]]:
        """Return all curated German household quick-announcement presets."""
        return [preset.to_dict() for preset in DEFAULT_ANNOUNCEMENT_PRESETS]

    @staticmethod
    def find_preset(preset_id: str) -> Optional[AnnouncementPreset]:
        """Look up a curated preset by its identifier."""
        clean_id = str(preset_id or "").strip().lower()
        if not clean_id:
            return None
        for preset in DEFAULT_ANNOUNCEMENT_PRESETS:
            if preset.id == clean_id:
                return preset
        return None

    def ensure_chime_file(self) -> str:
        """Create and cache a warm two-tone WAV chime (C5 -> G5) in temp_dir."""
        os.makedirs(self.temp_dir, exist_ok=True)
        if os.path.isfile(self._chime_path) and os.path.getsize(self._chime_path) > 44:
            return self._chime_path

        sample_rate = 22050
        amplitude = 14000.0
        tones = [
            (523.25, 0.20, 0.015),  # C5
            (0.0, 0.04, 0.0),       # Short gap
            (783.99, 0.34, 0.015),  # G5
        ]

        pcm_frames = bytearray()
        for freq, duration_s, fade_s in tones:
            total_samples = max(1, int(round(sample_rate * duration_s)))
            fade_samples = max(1, int(round(sample_rate * fade_s))) if fade_s > 0.0 else 0
            for idx in range(total_samples):
                if freq <= 0.0:
                    sample_val = 0
                else:
                    t = idx / float(sample_rate)
                    # Add soft second harmonic for a warm bell-like tone.
                    wave_val = 0.85 * math.sin(2.0 * math.pi * freq * t) + 0.15 * math.sin(
                        4.0 * math.pi * freq * t
                    )
                    env = 1.0
                    if fade_samples > 0 and idx < fade_samples:
                        env = idx / float(fade_samples)
                    tail_idx = total_samples - idx
                    decay_samples = max(fade_samples, int(total_samples * 0.65))
                    if tail_idx < decay_samples:
                        env = min(env, tail_idx / float(decay_samples))
                    sample_val = int(max(-32767, min(32767, round(amplitude * env * wave_val))))
                pcm_frames.extend(struct.pack("<h", sample_val))

        tmp_chime = os.path.join(self.temp_dir, f".chime_{uuid.uuid4().hex}.wav")
        with wave.open(tmp_chime, "wb") as wav_file:
            wav_file.setnchannels(1)
            wav_file.setsampwidth(2)
            wav_file.setframerate(sample_rate)
            wav_file.writeframes(bytes(pcm_frames))
        os.replace(tmp_chime, self._chime_path)
        return self._chime_path

    @staticmethod
    def detect_tts_backend() -> Optional[str]:
        """Return the first available offline German TTS command ('espeak-ng' or 'pico2wave')."""
        for candidate in ("espeak-ng", "pico2wave"):
            if shutil.which(candidate):
                return candidate
        return None

    def synthesize_tts(self, text: str) -> tuple[Optional[str], Optional[str]]:
        """Render German speech to a temporary WAV file when an offline TTS engine exists."""
        clean_text = str(text or "").strip()[:MAX_ANNOUNCEMENT_TEXT_LENGTH]
        if not clean_text:
            return (None, None)

        backend = self.detect_tts_backend()
        if backend is None:
            return (None, None)

        os.makedirs(self.temp_dir, exist_ok=True)
        wav_path = os.path.join(self.temp_dir, f"tts_{uuid.uuid4().hex}.wav")

        if backend == "espeak-ng":
            cmd = ["espeak-ng", "-v", "de", "-s", "145", "-w", wav_path, clean_text]
        else:
            cmd = ["pico2wave", "-l", "de-DE", "-w", wav_path, clean_text]

        try:
            result = subprocess.run(
                cmd,
                capture_output=True,
                text=True,
                timeout=10.0,
                check=False,
            )
            if result.returncode == 0 and os.path.isfile(wav_path) and os.path.getsize(wav_path) > 44:
                return (wav_path, backend)
            logger.warning(
                "TTS backend '%s' failed (rc=%s): %s",
                backend,
                result.returncode,
                result.stderr.strip(),
            )
        except (OSError, subprocess.SubprocessError) as exc:
            logger.warning("TTS synthesis via '%s' failed: %s", backend, exc)

        self.cleanup_files([wav_path])
        return (None, None)

    def prepare_tts_announcement(
        self,
        text: str = "",
        icon: str = DEFAULT_TTS_ICON,
        chime_enabled: bool = True,
        preset_id: Optional[str] = None,
    ) -> PreparedAnnouncement:
        """Resolve preset/custom text, synthesize optional TTS WAV, and build playback queue."""
        preset = self.find_preset(preset_id) if preset_id else None
        raw_text = text if str(text or "").strip() else (preset.text if preset else "")
        clean_text = str(raw_text or "").strip()[:MAX_ANNOUNCEMENT_TEXT_LENGTH]
        if not clean_text:
            raise ValueError("Durchsage-Text darf nicht leer sein.")

        clean_icon = str(icon or "").strip()
        if not clean_icon or (preset is not None and clean_icon == DEFAULT_TTS_ICON and not str(text or "").strip()):
            clean_icon = preset.icon if preset is not None else DEFAULT_TTS_ICON

        audio_files: list[str] = []
        cleanup_paths: list[str] = []

        if chime_enabled:
            audio_files.append(self.ensure_chime_file())

        tts_path, backend = self.synthesize_tts(clean_text)
        if tts_path is not None:
            audio_files.append(tts_path)
            cleanup_paths.append(tts_path)

        return PreparedAnnouncement(
            text=clean_text,
            icon=clean_icon,
            audio_files=audio_files,
            source="preset" if preset is not None else "tts",
            tts_backend=backend,
            cleanup_paths=cleanup_paths,
        )

    def prepare_audio_announcement(
        self,
        filename: str,
        audio_bytes: bytes,
        text: Optional[str] = None,
        icon: Optional[str] = None,
        chime_enabled: bool = True,
    ) -> PreparedAnnouncement:
        """Validate and stage an uploaded smartphone voice clip for playback."""
        if not audio_bytes:
            raise ValueError("Die hochgeladene Audiodatei ist leer.")
        if len(audio_bytes) > MAX_AUDIO_UPLOAD_BYTES:
            raise ValueError("Audiodatei ist zu groß (maximal 10 MB erlaubt).")

        ext = os.path.splitext(str(filename or "").strip())[1].lower()
        if ext not in ALLOWED_AUDIO_EXTENSIONS:
            allowed_str = ", ".join(sorted(ALLOWED_AUDIO_EXTENSIONS))
            raise ValueError(f"Nicht unterstütztes Audioformat ({ext or 'unbekannt'}). Erlaubt: {allowed_str}.")

        os.makedirs(self.temp_dir, exist_ok=True)
        voice_path = os.path.join(self.temp_dir, f"voice_{uuid.uuid4().hex}{ext}")
        with open(voice_path, "wb") as handle:
            handle.write(audio_bytes)

        clean_text = str(text or "").strip()[:MAX_ANNOUNCEMENT_TEXT_LENGTH] or DEFAULT_VOICE_CAPTION
        clean_icon = str(icon or "").strip() or DEFAULT_VOICE_ICON

        audio_files: list[str] = []
        if chime_enabled:
            audio_files.append(self.ensure_chime_file())
        audio_files.append(voice_path)

        return PreparedAnnouncement(
            text=clean_text,
            icon=clean_icon,
            audio_files=audio_files,
            source="audio",
            tts_backend=None,
            cleanup_paths=[voice_path],
        )

    def cleanup_files(self, paths: list[str]) -> None:
        """Delete temporary announcement audio files safely while preserving cached chime.wav."""
        chime_abs = os.path.abspath(self._chime_path)
        for path in paths:
            if not path:
                continue
            try:
                if os.path.abspath(path) == chime_abs:
                    continue
                if os.path.isfile(path):
                    os.remove(path)
            except OSError as exc:
                logger.debug("Could not remove temporary announcement file %s: %s", path, exc)
