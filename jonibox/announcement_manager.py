"""Announcement preset catalog, chime synthesis, offline TTS, and voice-clip staging."""

from dataclasses import dataclass, field
import hashlib
import json
import logging
import math
import os
import shutil
import struct
import subprocess
import tempfile
from typing import Any, Optional
import uuid
import wave

from jonibox.config_manager import (
    DEFAULT_PIPER_MODEL_PATH,
    VALID_TTS_ENGINES,
    resolve_piper_dir,
)

logger = logging.getLogger(__name__)

MAX_ANNOUNCEMENT_TEXT_LENGTH = 200
MAX_AUDIO_UPLOAD_BYTES = 10 * 1024 * 1024
ALLOWED_AUDIO_EXTENSIONS = {".wav", ".mp3", ".ogg", ".webm", ".m4a"}
DEFAULT_TTS_ICON = "📢"
DEFAULT_VOICE_ICON = "🎙️"
DEFAULT_VOICE_CAPTION = "Sprachnachricht von Mama & Papa"
PIPER_SYNTHESIS_TIMEOUT_SECONDS = 12.0
LEGACY_TTS_TIMEOUT_SECONDS = 10.0
PREFERRED_PIPER_MODELS: tuple[str, ...] = (
    "de_DE-thorsten-medium.onnx",
    "de_DE-kerstin-low.onnx",
    "de_DE-thorsten_emotional-medium.onnx",
    "de_DE-ramona-low.onnx",
)
_TTS_PRIORITY_ORDER: tuple[str, ...] = ("piper", "pico2wave", "espeak-ng")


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

    def __init__(
        self,
        temp_dir: Optional[str] = None,
        piper_dir: Optional[str] = None,
    ) -> None:
        self.temp_dir: str = temp_dir or os.path.join(tempfile.gettempdir(), "jonibox_announce")
        self.cache_dir: str = os.path.join(self.temp_dir, "cache")
        self.piper_dir: str = piper_dir or resolve_piper_dir()
        os.makedirs(self.temp_dir, exist_ok=True)
        os.makedirs(self.cache_dir, exist_ok=True)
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
    def resolve_piper_binary() -> Optional[str]:
        """Return the Piper CLI binary path from JONIBOX_PIPER_BIN or PATH."""
        env_bin = os.environ.get("JONIBOX_PIPER_BIN", "").strip()
        if env_bin and os.path.isfile(env_bin):
            return env_bin
        return shutil.which("piper")

    @staticmethod
    def _resolve_piper_model_path(
        piper_model: Optional[str] = None,
        piper_dir: Optional[str] = None,
    ) -> Optional[str]:
        """Resolve an existing local Piper .onnx voice model path or auto-discover one."""
        base_piper_dir = piper_dir or resolve_piper_dir()
        candidate = str(piper_model or "").strip()

        if candidate:
            if os.path.basename(candidate) == candidate:
                full_candidate = os.path.join(base_piper_dir, candidate)
            else:
                full_candidate = candidate
            try:
                if os.path.isfile(full_candidate) and os.path.getsize(full_candidate) > 0:
                    return full_candidate
            except OSError:
                pass

        should_autodiscover = (
            not candidate
            or candidate == DEFAULT_PIPER_MODEL_PATH
            or os.path.basename(candidate) == os.path.basename(DEFAULT_PIPER_MODEL_PATH)
        )
        if should_autodiscover and os.path.isdir(base_piper_dir):
            for preferred_name in PREFERRED_PIPER_MODELS:
                preferred_path = os.path.join(base_piper_dir, preferred_name)
                try:
                    if os.path.isfile(preferred_path) and os.path.getsize(preferred_path) > 0:
                        return preferred_path
                except OSError:
                    continue
            try:
                for entry in sorted(os.listdir(base_piper_dir)):
                    if not entry.lower().endswith(".onnx"):
                        continue
                    entry_path = os.path.join(base_piper_dir, entry)
                    if os.path.isfile(entry_path) and os.path.getsize(entry_path) > 0:
                        return entry_path
            except OSError:
                pass

        return None

    def resolve_piper_model_path(
        self,
        piper_model: Optional[str] = None,
        piper_dir: Optional[str] = None,
    ) -> Optional[str]:
        """Resolve an existing Piper .onnx voice model path relative to self.piper_dir."""
        return self._resolve_piper_model_path(
            piper_model=piper_model,
            piper_dir=piper_dir or self.piper_dir,
        )

    @staticmethod
    def _is_backend_available(
        backend: str,
        piper_model: Optional[str] = None,
        piper_dir: Optional[str] = None,
    ) -> bool:
        """Return True when the requested TTS backend has its required runtime dependencies."""
        if backend == "piper":
            if not AnnouncementManager.resolve_piper_binary():
                return False
            return (
                AnnouncementManager._resolve_piper_model_path(
                    piper_model=piper_model,
                    piper_dir=piper_dir,
                )
                is not None
            )
        if backend in ("pico2wave", "espeak-ng"):
            return bool(shutil.which(backend))
        return False

    @staticmethod
    def detect_tts_backend(
        tts_engine: str = "auto",
        piper_model: Optional[str] = None,
        piper_dir: Optional[str] = None,
    ) -> Optional[str]:
        """Return the highest-priority available German TTS backend for tts_engine."""
        engine = str(tts_engine or "auto").strip().lower()
        if engine not in VALID_TTS_ENGINES:
            engine = "auto"
        if engine == "chime_only":
            return None

        candidates = _TTS_PRIORITY_ORDER if engine == "auto" else (engine,)
        for candidate in candidates:
            if AnnouncementManager._is_backend_available(
                candidate,
                piper_model=piper_model,
                piper_dir=piper_dir,
            ):
                return candidate
        return None

    def get_tts_diagnostics(
        self,
        tts_engine: str = "auto",
        piper_model: Optional[str] = None,
    ) -> dict[str, Any]:
        """Return diagnostic information about available TTS backends and Piper models."""
        configured = str(tts_engine or "auto").strip().lower()
        if configured not in VALID_TTS_ENGINES:
            configured = "auto"

        piper_bin = self.resolve_piper_binary()
        model_path = self.resolve_piper_model_path(piper_model=piper_model)
        available = [
            backend
            for backend in _TTS_PRIORITY_ORDER
            if self._is_backend_available(
                backend,
                piper_model=piper_model,
                piper_dir=self.piper_dir,
            )
        ]
        active = self.detect_tts_backend(
            tts_engine=configured,
            piper_model=piper_model,
            piper_dir=self.piper_dir,
        )
        return {
            "configured_engine": configured,
            "active_backend": active or "chime_only",
            "available_backends": available,
            "piper_binary_found": piper_bin is not None,
            "piper_model_path": model_path,
            "piper_model_found": model_path is not None,
        }

    def _resolve_sanitized_piper_config(self, model_path: str) -> Optional[str]:
        """Return a cached sanitized config JSON path if sidecar phoneme_id_map has multi-codepoint keys."""
        sidecar_path = f"{model_path}.json"
        if not os.path.isfile(sidecar_path):
            return None

        try:
            with open(sidecar_path, "r", encoding="utf-8") as handle:
                data = json.load(handle)
        except (OSError, ValueError, json.JSONDecodeError) as exc:
            logger.debug("Could not inspect Piper sidecar config %s: %s", sidecar_path, exc)
            return None

        if not isinstance(data, dict):
            return None
        phoneme_map = data.get("phoneme_id_map")
        if not isinstance(phoneme_map, dict):
            return None

        multi_keys = [k for k in phoneme_map.keys() if not isinstance(k, str) or len(k) != 1]
        if not multi_keys:
            return None

        try:
            st = os.stat(sidecar_path)
            sig = f"{os.path.abspath(sidecar_path)}\x00{st.st_mtime_ns}\x00{st.st_size}"
            digest = hashlib.sha256(sig.encode("utf-8")).hexdigest()[:12]
            sanitized_path = os.path.join(self.cache_dir, f"piper_config_{digest}.json")
            if os.path.isfile(sanitized_path):
                return sanitized_path

            os.makedirs(self.cache_dir, exist_ok=True)
            sanitized_data = dict(data)
            sanitized_data["phoneme_id_map"] = {
                k: v for k, v in phoneme_map.items() if isinstance(k, str) and len(k) == 1
            }
            tmp_cfg = os.path.join(self.cache_dir, f".tmp_cfg_{uuid.uuid4().hex}.json")
            with open(tmp_cfg, "w", encoding="utf-8") as handle:
                json.dump(sanitized_data, handle, ensure_ascii=False)
            os.replace(tmp_cfg, sanitized_path)
            logger.info(
                "Sanitized %d multi-codepoint phoneme_id_map entries from %s for C++ Piper.",
                len(multi_keys),
                sidecar_path,
            )
            return sanitized_path
        except OSError as exc:
            logger.warning("Failed to write sanitized Piper config for %s: %s", sidecar_path, exc)
            return None

    def _run_backend_synthesis(
        self,
        backend: str,
        clean_text: str,
        wav_path: str,
        piper_model: Optional[str],
        piper_length_scale: float,
    ) -> bool:
        """Invoke a specific offline TTS backend subprocess to write a WAV file."""
        scale = max(0.5, min(2.0, float(piper_length_scale)))
        stdin_text: Optional[str] = None
        timeout_s = LEGACY_TTS_TIMEOUT_SECONDS

        if backend == "piper":
            piper_bin = self.resolve_piper_binary()
            model_path = self.resolve_piper_model_path(piper_model=piper_model)
            if not piper_bin or not model_path:
                return False
            cmd = [piper_bin, "--model", model_path]
            sanitized_cfg = self._resolve_sanitized_piper_config(model_path)
            if sanitized_cfg is not None:
                cmd.extend(["--config", sanitized_cfg])
            cmd.extend(
                [
                    "--length_scale",
                    f"{scale:.2f}",
                    "--output_file",
                    wav_path,
                ]
            )
            stdin_text = clean_text
            timeout_s = PIPER_SYNTHESIS_TIMEOUT_SECONDS
        elif backend == "pico2wave":
            cmd = ["pico2wave", "-l", "de-DE", "-w", wav_path, clean_text]
        elif backend == "espeak-ng":
            cmd = ["espeak-ng", "-v", "de", "-s", "145", "-w", wav_path, clean_text]
        else:
            return False

        try:
            result = subprocess.run(
                cmd,
                input=stdin_text,
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                timeout=timeout_s,
                check=False,
            )
            if result.returncode == 0 and os.path.isfile(wav_path) and os.path.getsize(wav_path) > 44:
                return True
            logger.warning(
                "TTS backend '%s' failed (rc=%s): %s",
                backend,
                result.returncode,
                (result.stderr or "").strip(),
            )
        except (OSError, subprocess.SubprocessError) as exc:
            logger.warning("TTS synthesis via '%s' failed: %s", backend, exc)

        self.cleanup_files([wav_path])
        return False

    def _build_preset_cache_path(
        self,
        backend: str,
        preset_id: str,
        clean_text: str,
        piper_model: Optional[str],
        piper_length_scale: float,
    ) -> str:
        """Build a deterministic cache WAV path for a curated announcement preset."""
        safe_preset = "".join(ch if ch.isalnum() or ch in ("-", "_") else "_" for ch in preset_id)
        model_sig = ""
        scale_sig = ""
        if backend == "piper":
            resolved = self.resolve_piper_model_path(piper_model=piper_model) or ""
            model_sig = os.path.basename(resolved)
            scale_sig = f"{max(0.5, min(2.0, float(piper_length_scale))):.2f}"

        key_material = "\x00".join((backend, model_sig, scale_sig, safe_preset, clean_text))
        digest = hashlib.sha256(key_material.encode("utf-8")).hexdigest()[:12]
        return os.path.join(self.cache_dir, f"preset_{safe_preset}_{backend}_{digest}.wav")

    def _synthesize_with_fallback(
        self,
        clean_text: str,
        tts_engine: str = "auto",
        piper_model: Optional[str] = None,
        piper_length_scale: float = 1.0,
        cache_preset_id: Optional[str] = None,
    ) -> tuple[Optional[str], Optional[str], bool]:
        """Synthesize text using the priority chain, optionally caching curated presets."""
        engine = str(tts_engine or "auto").strip().lower()
        if engine not in VALID_TTS_ENGINES:
            engine = "auto"

        first_backend = self.detect_tts_backend(
            tts_engine=engine,
            piper_model=piper_model,
            piper_dir=self.piper_dir,
        )
        if first_backend is None:
            return (None, None, False)

        candidates: list[str] = [first_backend]
        if engine == "auto":
            for candidate in _TTS_PRIORITY_ORDER:
                if candidate != first_backend and self._is_backend_available(
                    candidate,
                    piper_model=piper_model,
                    piper_dir=self.piper_dir,
                ):
                    candidates.append(candidate)

        os.makedirs(self.temp_dir, exist_ok=True)
        for backend in candidates:
            if cache_preset_id:
                os.makedirs(self.cache_dir, exist_ok=True)
                cache_path = self._build_preset_cache_path(
                    backend=backend,
                    preset_id=cache_preset_id,
                    clean_text=clean_text,
                    piper_model=piper_model,
                    piper_length_scale=piper_length_scale,
                )
                try:
                    if os.path.isfile(cache_path) and os.path.getsize(cache_path) > 44:
                        return (cache_path, backend, True)
                except OSError:
                    pass

                tmp_wav = os.path.join(self.cache_dir, f".tmp_{uuid.uuid4().hex}.wav")
                if self._run_backend_synthesis(
                    backend=backend,
                    clean_text=clean_text,
                    wav_path=tmp_wav,
                    piper_model=piper_model,
                    piper_length_scale=piper_length_scale,
                ):
                    try:
                        os.replace(tmp_wav, cache_path)
                        return (cache_path, backend, True)
                    except OSError as exc:
                        logger.warning("Could not finalize preset cache %s: %s", cache_path, exc)
                        self.cleanup_files([tmp_wav])
                continue

            wav_path = os.path.join(self.temp_dir, f"tts_{uuid.uuid4().hex}.wav")
            if self._run_backend_synthesis(
                backend=backend,
                clean_text=clean_text,
                wav_path=wav_path,
                piper_model=piper_model,
                piper_length_scale=piper_length_scale,
            ):
                return (wav_path, backend, False)

        return (None, None, False)

    def synthesize_tts(
        self,
        text: str,
        tts_engine: str = "auto",
        piper_model: Optional[str] = None,
        piper_length_scale: float = 1.0,
    ) -> tuple[Optional[str], Optional[str]]:
        """Render German speech to a temporary WAV file using the configured TTS engine."""
        clean_text = str(text or "").strip()[:MAX_ANNOUNCEMENT_TEXT_LENGTH]
        if not clean_text:
            return (None, None)

        wav_path, backend, _ = self._synthesize_with_fallback(
            clean_text=clean_text,
            tts_engine=tts_engine,
            piper_model=piper_model,
            piper_length_scale=piper_length_scale,
            cache_preset_id=None,
        )
        return (wav_path, backend)

    def prepare_tts_announcement(
        self,
        text: str = "",
        icon: str = DEFAULT_TTS_ICON,
        chime_enabled: bool = True,
        preset_id: Optional[str] = None,
        tts_engine: str = "auto",
        piper_model: Optional[str] = None,
        piper_length_scale: float = 1.0,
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

        cache_preset_id = preset.id if (preset is not None and clean_text == preset.text) else None
        tts_path, backend, is_cached = self._synthesize_with_fallback(
            clean_text=clean_text,
            tts_engine=tts_engine,
            piper_model=piper_model,
            piper_length_scale=piper_length_scale,
            cache_preset_id=cache_preset_id,
        )
        if tts_path is not None:
            audio_files.append(tts_path)
            if not is_cached:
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

    def clear_preset_cache(self) -> int:
        """Remove all cached preset WAV files from cache_dir and return deleted count."""
        if not os.path.isdir(self.cache_dir):
            return 0
        removed = 0
        try:
            for entry in os.listdir(self.cache_dir):
                if not entry.startswith("preset_") or not entry.endswith(".wav"):
                    continue
                target = os.path.join(self.cache_dir, entry)
                if os.path.isfile(target):
                    os.remove(target)
                    removed += 1
        except OSError as exc:
            logger.debug("Could not clear preset TTS cache: %s", exc)
        return removed

    def cleanup_files(self, paths: list[str]) -> None:
        """Delete temporary announcement audio files while preserving chime.wav and preset cache."""
        chime_abs = os.path.abspath(self._chime_path)
        cache_abs = os.path.abspath(self.cache_dir)
        for path in paths:
            if not path:
                continue
            try:
                path_abs = os.path.abspath(path)
                if path_abs == chime_abs:
                    continue
                if os.path.commonpath([path_abs, cache_abs]) == cache_abs:
                    continue
                if os.path.isfile(path):
                    os.remove(path)
            except (OSError, ValueError) as exc:
                logger.debug("Could not remove temporary announcement file %s: %s", path, exc)
