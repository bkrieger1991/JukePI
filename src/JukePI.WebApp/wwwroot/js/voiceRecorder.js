// Browser MediaRecorder + fetch() upload helper for JukePI Cloud parent voice announcements.
// Audio data is always uploaded via HTTP multipart fetch() (never through Blazor SignalR).

const MAX_AUDIO_BYTES = 10 * 1024 * 1024; // 10 MiB

let mediaRecorder = null;
let mediaStream = null;
let recordedChunks = [];
let recordedBlob = null;
let recordedFileName = null;
let previewObjectUrl = null;
let tickIntervalId = null;
let recordingStartedAtMs = 0;
let lastNotifiedSecond = -1;
let activeDotNetRef = null;

function pickPreferredMimeType() {
    if (typeof MediaRecorder === 'undefined' || typeof MediaRecorder.isTypeSupported !== 'function') {
        return '';
    }

    const candidates = [
        'audio/webm;codecs=opus',
        'audio/webm',
        'audio/ogg;codecs=opus',
        'audio/ogg',
        'audio/mp4'
    ];

    for (const mime of candidates) {
        try {
            if (MediaRecorder.isTypeSupported(mime)) {
                return mime;
            }
        } catch {
            // Ignore unsupported probe errors.
        }
    }

    return '';
}

function extensionForMime(mimeType) {
    const base = (mimeType || '').split(';')[0].trim().toLowerCase();
    if (base.includes('ogg')) return '.ogg';
    if (base.includes('mp4') || base.includes('m4a') || base.includes('aac')) return '.m4a';
    if (base.includes('mpeg') || base.includes('mp3')) return '.mp3';
    if (base.includes('wav')) return '.wav';
    return '.webm';
}

function stopTracks() {
    if (mediaStream) {
        for (const track of mediaStream.getTracks()) {
            try {
                track.stop();
            } catch {
                // Ignore track stop errors.
            }
        }
        mediaStream = null;
    }
}

function clearTimer() {
    if (tickIntervalId !== null) {
        clearInterval(tickIntervalId);
        tickIntervalId = null;
    }
}

function revokePreviewUrl() {
    if (previewObjectUrl) {
        URL.revokeObjectURL(previewObjectUrl);
        previewObjectUrl = null;
    }
}

export function getCapabilities() {
    const hasMediaDevices = typeof navigator !== 'undefined' &&
        Boolean(navigator.mediaDevices && typeof navigator.mediaDevices.getUserMedia === 'function');
    const hasRecorder = typeof MediaRecorder !== 'undefined';

    return {
        supported: hasMediaDevices && hasRecorder,
        isSecureContext: typeof window !== 'undefined' ? Boolean(window.isSecureContext) : false
    };
}

export async function startRecording(dotNetRef, maxSeconds = 60) {
    const caps = getCapabilities();
    if (!caps.supported) {
        return {
            ok: false,
            error: caps.isSecureContext
                ? 'Dieser Browser unterstützt keine direkte Sprachaufnahme. Bitte nutze die Dateiauswahl.'
                : 'Direktaufnahme benötigt eine sichere Verbindung (HTTPS). Bitte wähle stattdessen eine Audiodatei aus.'
        };
    }

    if (mediaRecorder && mediaRecorder.state === 'recording') {
        return { ok: true };
    }

    discardRecording();
    activeDotNetRef = dotNetRef;

    try {
        mediaStream = await navigator.mediaDevices.getUserMedia({ audio: true });
    } catch (err) {
        const name = err && err.name ? err.name : '';
        if (name === 'NotAllowedError' || name === 'PermissionDeniedError') {
            return {
                ok: false,
                error: 'Mikrofonzugriff wurde verweigert. Bitte erlaube das Mikrofon im Browser oder wähle eine Audiodatei.'
            };
        }
        if (name === 'NotFoundError' || name === 'DevicesNotFoundError') {
            return {
                ok: false,
                error: 'Kein Mikrofon gefunden. Bitte wähle stattdessen eine Audiodatei aus.'
            };
        }
        return {
            ok: false,
            error: 'Mikrofon konnte nicht gestartet werden. Bitte nutze die Dateiauswahl.'
        };
    }

    recordedChunks = [];
    const preferredMime = pickPreferredMimeType();

    try {
        mediaRecorder = preferredMime
            ? new MediaRecorder(mediaStream, { mimeType: preferredMime })
            : new MediaRecorder(mediaStream);
    } catch {
        mediaRecorder = new MediaRecorder(mediaStream);
    }

    const effectiveMime = mediaRecorder.mimeType || preferredMime || 'audio/webm';
    const ext = extensionForMime(effectiveMime);

    mediaRecorder.ondataavailable = (event) => {
        if (event.data && event.data.size > 0) {
            recordedChunks.push(event.data);
        }
    };

    mediaRecorder.onerror = () => {
        clearTimer();
        stopTracks();
        mediaRecorder = null;
        if (activeDotNetRef) {
            activeDotNetRef.invokeMethodAsync(
                'OnRecordingError',
                'Während der Sprachaufnahme ist ein Fehler aufgetreten.'
            ).catch(() => {});
        }
    };

    mediaRecorder.onstop = () => {
        clearTimer();
        stopTracks();

        const elapsedSeconds = Math.max(1, Math.round((Date.now() - recordingStartedAtMs) / 1000));
        const blob = new Blob(recordedChunks, { type: effectiveMime });
        recordedChunks = [];
        mediaRecorder = null;

        if (blob.size <= 0) {
            if (activeDotNetRef) {
                activeDotNetRef.invokeMethodAsync(
                    'OnRecordingError',
                    'Die Aufnahme war leer. Bitte versuche es erneut.'
                ).catch(() => {});
            }
            return;
        }

        if (blob.size > MAX_AUDIO_BYTES) {
            if (activeDotNetRef) {
                activeDotNetRef.invokeMethodAsync(
                    'OnRecordingError',
                    'Die Aufnahme ist größer als 10 MB. Bitte nimm eine kürzere Nachricht auf.'
                ).catch(() => {});
            }
            return;
        }

        recordedBlob = blob;
        recordedFileName = `sprachnachricht${ext}`;
        revokePreviewUrl();
        previewObjectUrl = URL.createObjectURL(blob);

        if (activeDotNetRef) {
            activeDotNetRef.invokeMethodAsync('OnRecordingReady', {
                durationSeconds: elapsedSeconds,
                sizeBytes: blob.size,
                mimeType: effectiveMime,
                fileName: recordedFileName,
                previewUrl: previewObjectUrl
            }).catch(() => {});
        }
    };

    recordingStartedAtMs = Date.now();
    lastNotifiedSecond = 0;
    mediaRecorder.start(250);

    const limit = Math.max(5, Number(maxSeconds) || 60);
    tickIntervalId = setInterval(() => {
        const elapsed = Math.floor((Date.now() - recordingStartedAtMs) / 1000);
        if (elapsed !== lastNotifiedSecond) {
            lastNotifiedSecond = elapsed;
            if (activeDotNetRef) {
                activeDotNetRef.invokeMethodAsync('OnRecordingTick', elapsed).catch(() => {});
            }
        }
        if (elapsed >= limit && mediaRecorder && mediaRecorder.state === 'recording') {
            mediaRecorder.stop();
        }
    }, 250);

    return { ok: true };
}

export function stopRecording() {
    clearTimer();
    if (mediaRecorder && mediaRecorder.state === 'recording') {
        mediaRecorder.stop();
        return true;
    }
    stopTracks();
    return false;
}

export function discardRecording() {
    revokePreviewUrl();
    recordedBlob = null;
    recordedFileName = null;
    recordedChunks = [];
}

async function uploadBlobToCloud(blob, fileName, deviceId, text, icon, resumePlayback) {
    if (!blob || blob.size <= 0) {
        return { ok: false, message: 'Keine Audiodatei zum Senden vorhanden.' };
    }

    if (blob.size > MAX_AUDIO_BYTES) {
        return { ok: false, message: 'Audiodatei ist zu groß (maximal 10 MB erlaubt).' };
    }

    const formData = new FormData();
    formData.append('file', blob, fileName || 'sprachnachricht.webm');
    formData.append('text', (text || '').trim());
    formData.append('icon', (icon || '🎙️').trim());
    formData.append('resume_playback', resumePlayback ? 'true' : 'false');

    try {
        const response = await fetch(`/api/devices/${encodeURIComponent(deviceId)}/announce/audio`, {
            method: 'POST',
            credentials: 'same-origin',
            body: formData
        });

        let data = null;
        try {
            data = await response.json();
        } catch {
            data = null;
        }

        if (response.ok && (!data || data.ok !== false)) {
            return {
                ok: true,
                message: (data && data.message) || 'Sprachnachricht wird jetzt auf der JukePI abgespielt.'
            };
        }

        return {
            ok: false,
            message: (data && (data.error || data.message)) || 'Sprachnachricht konnte nicht gesendet werden.'
        };
    } catch {
        return {
            ok: false,
            message: 'Netzwerkfehler beim Senden der Sprachnachricht. Bitte prüfe deine Verbindung.'
        };
    }
}

export async function uploadRecordedAudio(deviceId, text, icon, resumePlayback) {
    if (!recordedBlob) {
        return { ok: false, message: 'Bitte nimm zuerst eine Sprachnachricht auf.' };
    }

    const result = await uploadBlobToCloud(
        recordedBlob,
        recordedFileName || 'sprachnachricht.webm',
        deviceId,
        text,
        icon,
        resumePlayback
    );

    if (result.ok) {
        discardRecording();
    }

    return result;
}

export function triggerFilePicker(inputId) {
    const el = document.getElementById(inputId);
    if (el) {
        el.click();
    }
}

export async function uploadSelectedFile(inputId, deviceId, text, icon, resumePlayback) {
    const el = document.getElementById(inputId);
    if (!el || !el.files || el.files.length === 0) {
        return { ok: false, message: 'Keine Audiodatei ausgewählt.' };
    }

    const file = el.files[0];
    el.value = '';

    return await uploadBlobToCloud(
        file,
        file.name || 'sprachnachricht.m4a',
        deviceId,
        text,
        icon,
        resumePlayback
    );
}

export function dispose() {
    clearTimer();
    if (mediaRecorder && mediaRecorder.state === 'recording') {
        try {
            mediaRecorder.onstop = null;
            mediaRecorder.onerror = null;
            mediaRecorder.stop();
        } catch {
            // Ignore shutdown errors.
        }
    }
    mediaRecorder = null;
    stopTracks();
    discardRecording();
    activeDotNetRef = null;
}
