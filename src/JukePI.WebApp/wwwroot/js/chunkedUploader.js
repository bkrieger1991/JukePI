// Chunked browser uploader (5 MiB chunks, up to 3 parallel, retry + folder drag & drop)
// Streams local audio files directly to /api/uploads/* via fetch(), never through Blazor SignalR.

const DEFAULT_CHUNK_SIZE = 5 * 1024 * 1024; // 5 MiB
const MAX_CONCURRENCY = 3;
const MAX_RETRIES = 3;
const ALLOWED_EXTENSIONS = new Set([
    '.mp3', '.ogg', '.flac', '.wav', '.m4a', '.m4b',
    '.jpg', '.jpeg', '.png', '.webp', '.json'
]);

const dropZoneHandlers = new Map();
let activeAbortController = null;
let activeSessionId = null;

function getExtension(name) {
    const idx = name.lastIndexOf('.');
    return idx >= 0 ? name.slice(idx).toLowerCase() : '';
}

function isAllowedFile(file) {
    if (!file || !file.name) return false;
    const base = file.name.split('/').pop().split('\\').pop();
    if (!base || base.startsWith('.')) return false;
    const ext = getExtension(base);
    if (!ALLOWED_EXTENSIONS.has(ext)) return false;
    if (ext === '.json' && base.toLowerCase() !== 'album.json') return false;
    return true;
}

function inferFolderName(files, explicitFolderName) {
    if (explicitFolderName && explicitFolderName.trim()) {
        return explicitFolderName.trim();
    }
    for (const f of files) {
        const rel = f.webkitRelativePath || '';
        if (rel.includes('/')) {
            const first = rel.split('/')[0].trim();
            if (first) return first;
        }
    }
    return '';
}

function readAllDirectoryEntries(directoryReader) {
    return new Promise((resolve, reject) => {
        const all = [];
        const readBatch = () => {
            directoryReader.readEntries(
                (entries) => {
                    if (!entries.length) {
                        resolve(all);
                    } else {
                        all.push(...entries);
                        readBatch();
                    }
                },
                (err) => reject(err)
            );
        };
        readBatch();
    });
}

async function traverseEntry(entry, collected) {
    if (entry.isFile) {
        const file = await new Promise((resolve, reject) => entry.file(resolve, reject));
        if (isAllowedFile(file)) {
            collected.push(file);
        }
    } else if (entry.isDirectory) {
        if (entry.name && entry.name.startsWith('.')) return;
        const reader = entry.createReader();
        const children = await readAllDirectoryEntries(reader);
        for (const child of children) {
            await traverseEntry(child, collected);
        }
    }
}

async function extractDroppedFiles(dataTransfer) {
    const files = [];
    let folderName = '';

    if (dataTransfer.items && dataTransfer.items.length > 0) {
        const entries = [];
        for (const item of dataTransfer.items) {
            if (item.kind !== 'file') continue;
            const entry = typeof item.webkitGetAsEntry === 'function' ? item.webkitGetAsEntry() : null;
            if (entry) {
                entries.push(entry);
            } else {
                const f = item.getAsFile();
                if (isAllowedFile(f)) files.push(f);
            }
        }

        if (entries.length === 1 && entries[0].isDirectory) {
            folderName = entries[0].name || '';
        }

        for (const entry of entries) {
            await traverseEntry(entry, files);
        }
    } else if (dataTransfer.files) {
        for (const f of dataTransfer.files) {
            if (isAllowedFile(f)) files.push(f);
        }
    }

    return { files, folderName };
}

function sleep(ms, signal) {
    return new Promise((resolve, reject) => {
        if (signal && signal.aborted) {
            reject(new DOMException('Aborted', 'AbortError'));
            return;
        }
        const id = setTimeout(resolve, ms);
        if (signal) {
            signal.addEventListener('abort', () => {
                clearTimeout(id);
                reject(new DOMException('Aborted', 'AbortError'));
            }, { once: true });
        }
    });
}

async function uploadChunkWithRetry(sessionId, fileIndex, chunkIndex, blobSlice, signal) {
    let lastError = null;
    for (let attempt = 1; attempt <= MAX_RETRIES; attempt++) {
        try {
            const resp = await fetch(
                `/api/uploads/${encodeURIComponent(sessionId)}/files/${fileIndex}/chunks/${chunkIndex}`,
                {
                    method: 'PUT',
                    credentials: 'same-origin',
                    headers: { 'Content-Type': 'application/octet-stream' },
                    body: blobSlice,
                    signal
                }
            );

            if (resp.ok) {
                return;
            }

            let errMsg = `Chunk-Upload fehlgeschlagen (HTTP ${resp.status}).`;
            try {
                const body = await resp.json();
                if (body && body.error) errMsg = body.error;
            } catch {
                // ignore JSON parse error
            }

            // Do not retry 4xx client/quota errors.
            if (resp.status >= 400 && resp.status < 500) {
                throw new Error(errMsg);
            }

            lastError = new Error(errMsg);
        } catch (err) {
            if (err && err.name === 'AbortError') {
                throw err;
            }
            lastError = err instanceof Error ? err : new Error(String(err));
            if (attempt >= MAX_RETRIES) {
                throw lastError;
            }
        }

        await sleep(500 * Math.pow(2, attempt - 1), signal);
    }

    throw lastError || new Error('Chunk-Upload fehlgeschlagen.');
}

async function runChunkedUpload(files, explicitFolderName, dotNetRef) {
    const allowed = files
        .filter(isAllowedFile)
        .sort((a, b) => a.name.localeCompare(b.name, undefined, { numeric: true, sensitivity: 'base' }));

    if (allowed.length === 0) {
        await dotNetRef.invokeMethodAsync(
            'OnUploadFailed',
            'Keine unterstützten Audio-, Cover- oder album.json-Dateien ausgewählt.'
        );
        return;
    }

    await abortUpload();
    activeAbortController = new AbortController();
    const signal = activeAbortController.signal;

    const totalBytes = allowed.reduce((sum, f) => sum + (f.size || 0), 0);
    const folderName = inferFolderName(allowed, explicitFolderName);

    let chunkSize = DEFAULT_CHUNK_SIZE;
    const initFiles = allowed.map((f) => ({
        name: f.name.split('/').pop().split('\\').pop(),
        size: f.size,
        chunk_count: Math.max(1, Math.ceil(f.size / chunkSize))
    }));

    try {
        await dotNetRef.invokeMethodAsync('OnUploadProgress', {
            phase: 'initializing',
            bytesUploaded: 0,
            totalBytes,
            percent: 0,
            currentFile: '',
            completedFiles: 0,
            totalFiles: allowed.length
        });

        const initResp = await fetch('/api/uploads/init', {
            method: 'POST',
            credentials: 'same-origin',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ folder_name: folderName, files: initFiles }),
            signal
        });

        const initBody = await initResp.json().catch(() => null);
        if (!initResp.ok || !initBody || initBody.ok === false || !initBody.session_id) {
            const msg = (initBody && initBody.error) || `Upload konnte nicht gestartet werden (HTTP ${initResp.status}).`;
            await dotNetRef.invokeMethodAsync('OnUploadFailed', msg);
            return;
        }

        activeSessionId = initBody.session_id;
        chunkSize = initBody.chunk_size_bytes || DEFAULT_CHUNK_SIZE;

        // Build chunk task queue across all files.
        const tasks = [];
        for (let fileIdx = 0; fileIdx < allowed.length; fileIdx++) {
            const file = allowed[fileIdx];
            const chunkCount = Math.max(1, Math.ceil(file.size / chunkSize));
            for (let chunkIdx = 0; chunkIdx < chunkCount; chunkIdx++) {
                const start = chunkIdx * chunkSize;
                const end = Math.min(file.size, start + chunkSize);
                tasks.push({ fileIdx, chunkIdx, file, start, end });
            }
        }

        let nextTaskIdx = 0;
        let bytesUploaded = 0;
        let lastProgressEmitMs = 0;
        const completedChunksPerFile = new Array(allowed.length).fill(0);
        const expectedChunksPerFile = allowed.map((f) => Math.max(1, Math.ceil(f.size / chunkSize)));
        let completedFilesCount = 0;

        const emitProgress = (currentFileName, force = false) => {
            const now = Date.now();
            if (!force && now - lastProgressEmitMs < 250) return;
            lastProgressEmitMs = now;
            const percent = totalBytes > 0
                ? Math.min(99, Math.round((bytesUploaded / totalBytes) * 100))
                : 99;
            dotNetRef.invokeMethodAsync('OnUploadProgress', {
                phase: 'uploading',
                bytesUploaded,
                totalBytes,
                percent,
                currentFile: currentFileName,
                completedFiles: completedFilesCount,
                totalFiles: allowed.length
            }).catch(() => {});
        };

        let firstError = null;
        const worker = async () => {
            while (!firstError && !signal.aborted) {
                const idx = nextTaskIdx++;
                if (idx >= tasks.length) break;
                const task = tasks[idx];
                const slice = task.file.slice(task.start, task.end);
                try {
                    await uploadChunkWithRetry(activeSessionId, task.fileIdx, task.chunkIdx, slice, signal);
                    bytesUploaded += (task.end - task.start);
                    completedChunksPerFile[task.fileIdx]++;
                    if (completedChunksPerFile[task.fileIdx] === expectedChunksPerFile[task.fileIdx]) {
                        completedFilesCount++;
                    }
                    emitProgress(task.file.name, false);
                } catch (err) {
                    firstError = err;
                    activeAbortController.abort();
                    break;
                }
            }
        };

        const workers = [];
        for (let w = 0; w < Math.min(MAX_CONCURRENCY, tasks.length); w++) {
            workers.push(worker());
        }
        await Promise.all(workers);

        if (firstError) {
            throw firstError;
        }
        if (signal.aborted) {
            return;
        }

        await dotNetRef.invokeMethodAsync('OnUploadProgress', {
            phase: 'inspecting',
            bytesUploaded: totalBytes,
            totalBytes,
            percent: 100,
            currentFile: 'Metadaten & Cover werden analysiert …',
            completedFiles: allowed.length,
            totalFiles: allowed.length
        });

        const completeResp = await fetch(`/api/uploads/${encodeURIComponent(activeSessionId)}/complete`, {
            method: 'POST',
            credentials: 'same-origin',
            signal
        });

        const completeBody = await completeResp.json().catch(() => null);
        if (!completeResp.ok || !completeBody || completeBody.ok === false) {
            const msg = (completeBody && completeBody.error) || `Upload-Abschluss fehlgeschlagen (HTTP ${completeResp.status}).`;
            await dotNetRef.invokeMethodAsync('OnUploadFailed', msg);
            return;
        }

        activeSessionId = null;
        activeAbortController = null;
        await dotNetRef.invokeMethodAsync('OnUploadCompleted', completeBody);
    } catch (err) {
        if (err && err.name === 'AbortError') {
            return;
        }
        const sessionToCancel = activeSessionId;
        activeSessionId = null;
        activeAbortController = null;
        if (sessionToCancel) {
            fetch(`/api/uploads/${encodeURIComponent(sessionToCancel)}`, {
                method: 'DELETE',
                credentials: 'same-origin'
            }).catch(() => {});
        }
        await dotNetRef.invokeMethodAsync(
            'OnUploadFailed',
            err instanceof Error ? err.message : 'Upload fehlgeschlagen.'
        );
    }
}

export function initDropZone(dropZoneId, dotNetRef) {
    disposeDropZone(dropZoneId);
    const el = document.getElementById(dropZoneId);
    if (!el) return;

    const onDragOver = (ev) => {
        ev.preventDefault();
        ev.stopPropagation();
        el.classList.add('jb-dropzone-active');
    };

    const onDragLeave = (ev) => {
        ev.preventDefault();
        ev.stopPropagation();
        el.classList.remove('jb-dropzone-active');
    };

    const onDrop = async (ev) => {
        ev.preventDefault();
        ev.stopPropagation();
        el.classList.remove('jb-dropzone-active');
        if (!ev.dataTransfer) return;

        try {
            const { files, folderName } = await extractDroppedFiles(ev.dataTransfer);
            await runChunkedUpload(files, folderName, dotNetRef);
        } catch (err) {
            await dotNetRef.invokeMethodAsync(
                'OnUploadFailed',
                err instanceof Error ? err.message : 'Ordner konnte nicht gelesen werden.'
            );
        }
    };

    el.addEventListener('dragover', onDragOver);
    el.addEventListener('dragleave', onDragLeave);
    el.addEventListener('drop', onDrop);
    dropZoneHandlers.set(dropZoneId, { el, onDragOver, onDragLeave, onDrop });
}

export function disposeDropZone(dropZoneId) {
    const entry = dropZoneHandlers.get(dropZoneId);
    if (!entry) return;
    entry.el.removeEventListener('dragover', entry.onDragOver);
    entry.el.removeEventListener('dragleave', entry.onDragLeave);
    entry.el.removeEventListener('drop', entry.onDrop);
    dropZoneHandlers.delete(dropZoneId);
}

export function triggerInput(inputId) {
    const el = document.getElementById(inputId);
    if (el) {
        el.click();
    }
}

export async function startUploadFromInput(inputId, dotNetRef) {
    const el = document.getElementById(inputId);
    if (!el || !el.files || el.files.length === 0) return;
    const files = Array.from(el.files);
    el.value = '';
    await runChunkedUpload(files, '', dotNetRef);
}

export async function abortUpload() {
    if (activeAbortController) {
        try {
            activeAbortController.abort();
        } catch {
            // ignore
        }
        activeAbortController = null;
    }

    if (activeSessionId) {
        const sid = activeSessionId;
        activeSessionId = null;
        try {
            await fetch(`/api/uploads/${encodeURIComponent(sid)}`, {
                method: 'DELETE',
                credentials: 'same-origin'
            });
        } catch {
            // ignore
        }
    }
}
