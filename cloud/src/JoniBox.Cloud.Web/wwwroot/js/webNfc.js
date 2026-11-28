// Android Chrome Web NFC (NDEFReader) helper for JoniBox Cloud.
// Reads physical NFC tile serial numbers and forwards them to C# NfcUtils.NormalizeTagId().

let abortController = null;

export function getCapabilities() {
    const supported = typeof window !== 'undefined' && 'NDEFReader' in window;
    const isSecureContext = typeof window !== 'undefined' ? Boolean(window.isSecureContext) : false;
    return { supported, isSecureContext };
}

export async function startScan(dotNetRef) {
    const caps = getCapabilities();
    if (!caps.supported) {
        return {
            ok: false,
            error: caps.isSecureContext
                ? 'Web NFC wird von diesem Browser/Gerät nicht unterstützt (verfügbar in Android Chrome).'
                : 'Web NFC benötigt eine sichere HTTPS-Verbindung (Android Chrome).'
        };
    }

    stopScan();
    abortController = new AbortController();

    try {
        const reader = new window.NDEFReader();
        reader.onreading = (event) => {
            const serial = event && event.serialNumber ? String(event.serialNumber).trim() : '';
            if (serial && dotNetRef) {
                dotNetRef.invokeMethodAsync('OnWebNfcTagRead', serial).catch(() => {});
            } else if (dotNetRef) {
                dotNetRef.invokeMethodAsync(
                    'OnWebNfcError',
                    'NFC-Kachel erkannt, aber keine Seriennummer lesbar.'
                ).catch(() => {});
            }
        };

        reader.onreadingerror = () => {
            if (dotNetRef) {
                dotNetRef.invokeMethodAsync(
                    'OnWebNfcError',
                    'NFC-Kachel konnte nicht gelesen werden. Bitte halte sie kurz ruhig an die Rückseite.'
                ).catch(() => {});
            }
        };

        await reader.scan({ signal: abortController.signal });
        return { ok: true };
    } catch (err) {
        stopScan();
        const name = err && err.name ? err.name : '';
        if (name === 'NotAllowedError') {
            return {
                ok: false,
                error: 'NFC-Berechtigung wurde verweigert. Bitte erlaube NFC-Zugriff in den Chrome-Einstellungen.'
            };
        }
        if (name === 'NotSupportedError') {
            return {
                ok: false,
                error: 'NFC ist auf diesem Gerät deaktiviert oder nicht verfügbar.'
            };
        }
        return {
            ok: false,
            error: 'NFC-Scan konnte nicht gestartet werden. Nutze alternativ „Zuletzt gescannte Kachel übernehmen“.'
        };
    }
}

export function stopScan() {
    if (abortController) {
        try {
            abortController.abort();
        } catch {
            // Ignore abort errors.
        }
        abortController = null;
    }
}
