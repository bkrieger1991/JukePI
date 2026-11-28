// Browser bridge for compact JoniBox Cloud backup ZIP export & import (never sends binary ZIPs through Blazor SignalR).

export function triggerDownload(url) {
    const link = document.createElement('a');
    link.href = url;
    link.rel = 'noopener';
    link.style.display = 'none';
    document.body.appendChild(link);
    link.click();
    document.body.removeChild(link);
}

export function getSelectedFileName(inputId) {
    const input = document.getElementById(inputId);
    if (!input || !input.files || input.files.length === 0) {
        return '';
    }
    return input.files[0].name || '';
}

export function clearSelectedFile(inputId) {
    const input = document.getElementById(inputId);
    if (input) {
        input.value = '';
    }
}

export async function uploadBackupZip(inputId, options) {
    const input = document.getElementById(inputId);
    if (!input || !input.files || input.files.length === 0) {
        return {
            ok: false,
            message: 'Bitte wähle zuerst eine JoniBox-Backup-ZIP-Datei aus.',
            summary: null
        };
    }

    const file = input.files[0];
    const formData = new FormData();
    formData.append('file', file, file.name);

    if (options && options.targetDeviceId) {
        formData.append('targetDeviceId', options.targetDeviceId);
    }
    formData.append('restoreConfig', String(options?.restoreConfig ?? true));
    formData.append('restoreAlarms', String(options?.restoreAlarms ?? true));
    formData.append('restoreAlbums', String(options?.restoreAlbums ?? true));
    formData.append('restoreStats', String(options?.restoreStats ?? true));

    try {
        const response = await fetch('/api/backup/import', {
            method: 'POST',
            credentials: 'same-origin',
            body: formData
        });

        const payload = await response.json().catch(() => null);
        if (payload && typeof payload.ok === 'boolean') {
            return payload;
        }

        return {
            ok: response.ok,
            message: response.ok
                ? 'Backup wurde wiederhergestellt.'
                : `Upload fehlgeschlagen (HTTP ${response.status}).`,
            summary: null
        };
    } catch (err) {
        return {
            ok: false,
            message: `Netzwerkfehler beim Hochladen des Backups: ${err?.message || 'Unbekannter Fehler'}`,
            summary: null
        };
    }
}
