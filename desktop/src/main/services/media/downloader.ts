import { execFile, spawn } from 'child_process'
import fs from 'fs'
import fsp from 'fs/promises'
import os from 'os'
import path from 'path'
import { promisify } from 'util'
import { ByteVector, File as TagLibFile, Picture } from 'node-taglib-sharp'
import type { AlbumDetail, ImportProgressUpdate, TrackItem } from '../../../shared/types'
import { findDenoExecutable, findFfmpegExecutable, findYtdlpExecutable } from '../binaries'
import { SUPPORTED_AUDIO_EXTENSIONS } from './local'
import {
  buildSafeTrackStem,
  ensureUniqueTrackNumbers,
  normalizeTrackFilenames
} from './packager'

const execFileAsync = promisify(execFile)

const YTDLP_PERCENT_RE = /\[download\]\s+(\d+(?:\.\d+)?)%/
const ANSI_ESCAPE_RE = /\x1b\[[0-9;]*[A-Za-z]/g

function scaleProgress(range: [number, number], fraction: number): number {
  const clamped = Math.max(0, Math.min(1, fraction))
  return range[0] + (range[1] - range[0]) * clamped
}

function toYtdlpUrl(ref: string): string {
  const clean = String(ref || '').trim()
  if (!clean) return ''
  if (clean.includes('://')) return clean
  return `https://music.youtube.com/watch?v=${clean}`
}

function guessExtFromUrlOrMime(url: string, mimeHint = '', contentType = ''): string {
  const combined = `${contentType} ${mimeHint}`.toLowerCase()
  if (combined.includes('mp4') || combined.includes('m4a') || combined.includes('aac')) return '.m4a'
  if (combined.includes('ogg') || combined.includes('opus')) return '.ogg'
  if (combined.includes('flac')) return '.flac'
  if (combined.includes('wav')) return '.wav'
  if (combined.includes('mpeg') || combined.includes('mp3')) return '.mp3'
  try {
    const p = new URL(url).pathname.toLowerCase()
    for (const ext of ['.mp3', '.m4a', '.ogg', '.flac', '.wav', '.m4b']) {
      if (p.endsWith(ext)) return ext
    }
  } catch {
    // ignore
  }
  return '.mp3'
}

export function embedAudioMetadata(params: {
  filePath: string
  title: string
  artist?: string
  album?: string
  trackNumber?: number
  totalTracks?: number
  coverBytes?: Buffer | null
}): void {
  let file: TagLibFile | null = null
  try {
    file = TagLibFile.createFromPath(params.filePath)
    if (params.title) file.tag.title = params.title
    if (params.artist) file.tag.performers = [params.artist]
    if (params.album) file.tag.album = params.album
    if (params.trackNumber && params.trackNumber > 0) {
      file.tag.track = params.trackNumber
    }
    if (params.totalTracks && params.totalTracks > 0) {
      file.tag.trackCount = params.totalTracks
    }
    if (params.coverBytes && params.coverBytes.length > 0) {
      file.tag.pictures = [Picture.fromData(ByteVector.fromByteArray(params.coverBytes))]
    }
    file.save()
  } catch {
    // non-fatal metadata write failure
  } finally {
    try {
      file?.dispose()
    } catch {
      // ignore
    }
  }
}

export class MediaDownloader {
  private buildSubprocessEnv(): NodeJS.ProcessEnv {
    const env = { ...process.env }
    const toolDirs: string[] = []
    for (const toolPath of [findFfmpegExecutable(), findDenoExecutable()]) {
      if (!toolPath) continue
      const dir = path.dirname(toolPath)
      if (fs.existsSync(dir) && !toolDirs.includes(dir)) toolDirs.push(dir)
    }
    if (toolDirs.length > 0) {
      env.PATH = env.PATH ? `${toolDirs.join(path.delimiter)}${path.delimiter}${env.PATH}` : toolDirs.join(path.delimiter)
    }
    return env
  }

  private async convertToMp3(srcPath: string, destMp3Path: string): Promise<string> {
    const ffmpeg = findFfmpegExecutable()
    if (!ffmpeg) {
      throw new Error('FFmpeg wurde nicht gefunden und wird für die Konvertierung nach MP3 benötigt.')
    }
    await execFileAsync(
      ffmpeg,
      ['-y', '-i', srcPath, '-vn', '-acodec', 'libmp3lame', '-q:a', '2', destMp3Path],
      { windowsHide: true, timeout: 120_000 }
    )
    if (!fs.existsSync(destMp3Path)) {
      throw new Error('FFmpeg-Konvertierung nach MP3 fehlgeschlagen.')
    }
    return destMp3Path
  }

  async downloadHttpTrack(params: {
    url: string
    destDir: string
    filenameStem: string
    mimeHint?: string
    signal?: AbortSignal
    onChunkProgress?: (fraction: number) => void
  }): Promise<string> {
    if (params.signal?.aborted) throw new Error('Download wurde vom Benutzer abgebrochen.')

    const resp = await fetch(params.url, {
      headers: { 'User-Agent': 'JoniBoxManager/2.0' },
      signal: params.signal
    })
    if (!resp.ok) throw new Error(`Server antwortet mit HTTP ${resp.status}`)

    const contentType = (resp.headers.get('content-type') || '').split(';')[0].trim()
    const totalBytes = Number(resp.headers.get('content-length') || 0) || 0
    const ext = guessExtFromUrlOrMime(params.url, params.mimeHint, contentType)
    const targetPath = path.join(params.destDir, `${params.filenameStem}${ext}`)
    const partPath = `${targetPath}.part`

    const reader = resp.body?.getReader()
    if (!reader) throw new Error('Leere Server-Antwort.')

    const writer = fs.createWriteStream(partPath)
    let downloaded = 0
    try {
      while (true) {
        if (params.signal?.aborted) throw new Error('Download wurde vom Benutzer abgebrochen.')
        const { done, value } = await reader.read()
        if (done) break
        if (value) {
          writer.write(Buffer.from(value))
          downloaded += value.byteLength
          if (totalBytes > 0) params.onChunkProgress?.(Math.min(1, downloaded / totalBytes))
        }
      }
      await new Promise<void>((res, rej) => {
        writer.end(() => res())
        writer.on('error', rej)
      })
      await fsp.rename(partPath, targetPath)
    } catch (err) {
      writer.destroy()
      await fsp.unlink(partPath).catch(() => {})
      throw err
    }

    if (!SUPPORTED_AUDIO_EXTENSIONS.has(path.extname(targetPath).toLowerCase())) {
      const mp3Path = path.join(params.destDir, `${params.filenameStem}.mp3`)
      await this.convertToMp3(targetPath, mp3Path)
      await fsp.unlink(targetPath).catch(() => {})
      return mp3Path
    }
    return targetPath
  }

  async downloadYtdlpTrack(params: {
    downloadRef: string
    destDir: string
    filenameStem: string
    signal?: AbortSignal
    onPercent?: (fraction: number) => void
  }): Promise<string> {
    if (params.signal?.aborted) throw new Error('Download wurde vom Benutzer abgebrochen.')
    const ytdlp = findYtdlpExecutable()
    if (!ytdlp) throw new Error('yt-dlp.exe wurde nicht gefunden.')

    const url = toYtdlpUrl(params.downloadRef)
    if (!url) throw new Error('Fehlende Video-/Audio-URL für den Download.')

    const outputTemplate = path.join(params.destDir, `${params.filenameStem}.%(ext)s`)
    const expectedMp3 = path.join(params.destDir, `${params.filenameStem}.mp3`)
    const args = [
      '--no-playlist',
      '-x',
      '--audio-format',
      'mp3',
      '--audio-quality',
      '0',
      '--newline',
      '--progress',
      '--no-warnings',
      '--no-part',
      '-o',
      outputTemplate
    ]
    const ffmpeg = findFfmpegExecutable()
    if (ffmpeg) args.push('--ffmpeg-location', path.dirname(ffmpeg))
    args.push(url)

    await new Promise<void>((resolve, reject) => {
      const proc = spawn(ytdlp, args, {
        env: this.buildSubprocessEnv(),
        windowsHide: true
      })

      const recentLines: string[] = []
      const onAbort = (): void => {
        proc.kill('SIGTERM')
        setTimeout(() => proc.kill('SIGKILL'), 2000)
      }
      params.signal?.addEventListener('abort', onAbort, { once: true })

      let buffer = ''
      const handleChunk = (chunk: Buffer): void => {
        buffer += chunk.toString('utf8')
        const lines = buffer.split(/\r?\n/)
        buffer = lines.pop() ?? ''
        for (const raw of lines) {
          const cleaned = raw.replace(ANSI_ESCAPE_RE, '').trim()
          if (!cleaned) continue
          recentLines.push(cleaned)
          if (recentLines.length > 20) recentLines.shift()
          const match = YTDLP_PERCENT_RE.exec(cleaned)
          if (match && params.onPercent) {
            const pct = Number(match[1])
            if (Number.isFinite(pct)) params.onPercent(Math.max(0, Math.min(1, pct / 100)))
          }
        }
      }

      proc.stdout?.on('data', handleChunk)
      proc.stderr?.on('data', handleChunk)

      proc.on('error', (err) => {
        params.signal?.removeEventListener('abort', onAbort)
        reject(new Error(`yt-dlp konnte nicht gestartet werden: ${err.message}`))
      })

      proc.on('close', (code) => {
        params.signal?.removeEventListener('abort', onAbort)
        if (params.signal?.aborted) {
          reject(new Error('Download wurde vom Benutzer abgebrochen.'))
          return
        }
        if (code !== 0) {
          const errLine =
            [...recentLines].reverse().find((l) => l.toLowerCase().includes('error')) ||
            recentLines[recentLines.length - 1] ||
            `Exit-Code ${code}`
          reject(new Error(errLine.slice(0, 180)))
          return
        }
        resolve()
      })
    })

    if (fs.existsSync(expectedMp3)) return expectedMp3
    const files = await fsp.readdir(params.destDir)
    const fallback = files.find(
      (f) =>
        f.startsWith(`${params.filenameStem}.`) &&
        SUPPORTED_AUDIO_EXTENSIONS.has(path.extname(f).toLowerCase())
    )
    if (fallback) return path.join(params.destDir, fallback)
    throw new Error('yt-dlp hat keine unterstützte Audiodatei erzeugt.')
  }

  async splitAudioChapters(params: {
    masterFile: string
    outputDir: string
    tracks: TrackItem[]
    albumTitle: string
    albumArtist: string
    coverBytes?: Buffer | null
    onProgress?: (u: ImportProgressUpdate) => void
    signal?: AbortSignal
    progressRange?: [number, number]
  }): Promise<string[]> {
    const ffmpeg = findFfmpegExecutable()
    if (!ffmpeg) {
      throw new Error('FFmpeg wurde nicht gefunden und wird für das Kapitel-Splitting benötigt.')
    }
    const range: [number, number] = params.progressRange ?? [0.35, 0.8]
    const selected = params.tracks.filter((t) => t.is_available)
    if (!selected.length) throw new Error('Keine Kapitel zum Aufteilen ausgewählt.')

    const total = selected.length
    const padWidth = Math.max(2, String(Math.max(...selected.map((t) => t.track_number))).length)
    const outputs: string[] = []

    for (let i = 0; i < selected.length; i += 1) {
      if (params.signal?.aborted) throw new Error('Kapitel-Split wurde vom Benutzer abgebrochen.')
      const track = selected[i]
      const startSec = Math.max(0, Number(track.chapter_start_sec || 0))
      const endSec = track.chapter_end_sec
      const safeStem = buildSafeTrackStem(track.title, `Kapitel ${track.track_number}`)
      const outName = `${String(track.track_number).padStart(padWidth, '0')} - ${safeStem}.mp3`
      const outPath = path.join(params.outputDir, outName)

      params.onProgress?.({
        stage: 'downloading',
        progress: scaleProgress(range, (i + 0.5) / total),
        message: `Schneide Kapitel ${i + 1}/${total}: ${track.title} …`,
        current_track: i + 1,
        total_tracks: total,
        track_title: track.title,
        track_number: track.track_number,
        track_status: 'active',
        track_error: null
      })

      const args = ['-y', '-ss', startSec.toFixed(3)]
      if (endSec !== null && endSec !== undefined && endSec > startSec) {
        args.push('-to', endSec.toFixed(3))
      }
      args.push('-i', params.masterFile, '-vn', '-acodec', 'libmp3lame', '-q:a', '2', outPath)

      await execFileAsync(ffmpeg, args, { windowsHide: true, timeout: 180_000 })
      embedAudioMetadata({
        filePath: outPath,
        title: track.title,
        artist: track.artist || params.albumArtist,
        album: params.albumTitle,
        trackNumber: track.track_number,
        totalTracks: total,
        coverBytes: params.coverBytes
      })
      outputs.push(outPath)
      params.onProgress?.({
        stage: 'downloading',
        progress: scaleProgress(range, (i + 1) / total),
        message: `Kapitel ${i + 1}/${total} bereit: ${track.title}`,
        current_track: i + 1,
        total_tracks: total,
        track_title: track.title,
        track_number: track.track_number,
        track_status: 'success',
        track_error: null
      })
    }
    return outputs.sort()
  }

  async copyLocalTracks(params: {
    sourceDir: string
    stagingDir: string
    tracks: TrackItem[]
    onProgress?: (u: ImportProgressUpdate) => void
    progressRange?: [number, number]
  }): Promise<string[]> {
    const absSrc = path.resolve(params.sourceDir)
    const absDst = path.resolve(params.stagingDir)
    const selected = params.tracks.filter((t) => t.is_available)
    if (!selected.length) throw new Error('Bitte mindestens einen Titel für den Import auswählen.')

    const range: [number, number] = params.progressRange ?? [0.15, 0.8]
    if (absSrc !== absDst) {
      await fsp.rm(absDst, { recursive: true, force: true })
      await fsp.mkdir(absDst, { recursive: true })
      for (let i = 0; i < selected.length; i += 1) {
        const trk = selected[i]
        if (!trk.download_ref || !fs.existsSync(trk.download_ref)) {
          throw new Error(`Lokale Audiodatei nicht gefunden: ${trk.download_ref}`)
        }
        await fsp.copyFile(trk.download_ref, path.join(absDst, path.basename(trk.download_ref)))
        params.onProgress?.({
          stage: 'packaging',
          progress: scaleProgress(range, (i + 1) / selected.length),
          message: `Kopiere lokale Datei (${i + 1} von ${selected.length}): ${trk.title}`,
          current_track: i + 1,
          total_tracks: selected.length,
          track_title: trk.title,
          track_number: trk.track_number,
          track_status: 'success',
          track_error: null
        })
      }
    }
    return normalizeTrackFilenames(absDst, selected)
  }

  async downloadAlbumTracks(params: {
    detail: AlbumDetail
    outputDir: string
    onProgress?: (u: ImportProgressUpdate) => void
    signal?: AbortSignal
    progressRange?: [number, number]
    titleOverride?: string
    artistOverride?: string
    coverBytes?: Buffer | null
  }): Promise<string[]> {
    await fsp.mkdir(params.outputDir, { recursive: true })
    ensureUniqueTrackNumbers(params.detail.tracks)
    const range: [number, number] = params.progressRange ?? [0.08, 0.8]

    const finalTitle = (params.titleOverride || params.detail.title || '').trim()
    const finalArtist = (params.artistOverride || params.detail.artist || '').trim()
    const selected = params.detail.tracks.filter((t) => t.is_available)
    if (!selected.length) {
      throw new Error('Bitte mindestens einen verfügbaren Titel für den Download auswählen.')
    }

    if (
      params.detail.provider_id === 'local' &&
      !(params.detail.supports_chapter_split && params.detail.chapter_split_enabled)
    ) {
      return this.copyLocalTracks({
        sourceDir: params.detail.source_url,
        stagingDir: params.outputDir,
        tracks: selected,
        onProgress: params.onProgress,
        progressRange: range
      })
    }

    if (
      params.detail.supports_chapter_split &&
      params.detail.chapter_split_enabled &&
      selected.some((t) => t.chapter_start_sec !== null)
    ) {
      const masterRef = params.detail.master_source_ref || params.detail.source_url
      if (fs.existsSync(masterRef)) {
        return this.splitAudioChapters({
          masterFile: masterRef,
          outputDir: params.outputDir,
          tracks: selected,
          albumTitle: finalTitle,
          albumArtist: finalArtist,
          coverBytes: params.coverBytes,
          onProgress: params.onProgress,
          signal: params.signal,
          progressRange: range
        })
      }
      const tmpDir = await fsp.mkdtemp(path.join(os.tmpdir(), 'jonibox_master_'))
      try {
        params.onProgress?.({
          stage: 'downloading',
          progress: range[0],
          message: 'Lade Gesamt-Audio für Kapitel-Aufteilung …',
          current_track: 0,
          total_tracks: selected.length,
          track_title: '',
          track_number: null,
          track_status: '',
          track_error: null
        })
        const masterPath = await this.downloadYtdlpTrack({
          downloadRef: masterRef,
          destDir: tmpDir,
          filenameStem: 'master',
          signal: params.signal
        })
        const dlEnd = range[0] + (range[1] - range[0]) * 0.45
        return await this.splitAudioChapters({
          masterFile: masterPath,
          outputDir: params.outputDir,
          tracks: selected,
          albumTitle: finalTitle,
          albumArtist: finalArtist,
          coverBytes: params.coverBytes,
          onProgress: params.onProgress,
          signal: params.signal,
          progressRange: [dlEnd, range[1]]
        })
      } finally {
        await fsp.rm(tmpDir, { recursive: true, force: true }).catch(() => {})
      }
    }

    const total = selected.length
    const maxNum = Math.max(total, ...params.detail.tracks.map((t) => t.track_number))
    const padWidth = Math.max(2, String(maxNum).length)
    const dirEntries = await fsp.readdir(params.outputDir).catch(() => [] as string[])
    const errors: string[] = []
    let completed = 0

    const processTrack = async (track: TrackItem, idx: number): Promise<void> => {
      if (params.signal?.aborted) throw new Error('Download wurde vom Benutzer abgebrochen.')
      const safeStem = buildSafeTrackStem(track.title, `Titel ${track.track_number}`)
      const fileStem = `${String(track.track_number).padStart(padWidth, '0')} - ${safeStem}`

      const existing = dirEntries.find(
        (f) =>
          f.startsWith(`${fileStem}.`) &&
          SUPPORTED_AUDIO_EXTENSIONS.has(path.extname(f).toLowerCase())
      )
      if (existing && fs.statSync(path.join(params.outputDir, existing)).size > 0) {
        completed += 1
        params.onProgress?.({
          stage: 'downloading',
          progress: scaleProgress(range, completed / total),
          message: `Bereits vorhanden (${completed}/${total}): ${track.title}`,
          current_track: completed,
          total_tracks: total,
          track_title: track.title,
          track_number: track.track_number,
          track_status: 'success',
          track_error: null
        })
        return
      }

      params.onProgress?.({
        stage: 'downloading',
        progress: scaleProgress(range, completed / total),
        message: `Lade Titel ${idx + 1} von ${total}: ${track.title} …`,
        current_track: idx + 1,
        total_tracks: total,
        track_title: track.title,
        track_number: track.track_number,
        track_status: 'active',
        track_error: null
      })

      const ref = String(track.download_ref || '').trim()
      const isDirectHttp =
        ['ard', 'podcast', 'librivox'].includes(params.detail.provider_id) ||
        ((ref.startsWith('http://') || ref.startsWith('https://')) &&
          ['.mp3', '.m4a', '.ogg', '.flac', '.wav', '.aac'].some((ext) =>
            ref.toLowerCase().split('?')[0].includes(ext)
          ))

      try {
        const downloadedPath = isDirectHttp
          ? await this.downloadHttpTrack({
              url: ref,
              destDir: params.outputDir,
              filenameStem: fileStem,
              mimeHint: track.mime_hint,
              signal: params.signal
            })
          : await this.downloadYtdlpTrack({
              downloadRef: ref,
              destDir: params.outputDir,
              filenameStem: fileStem,
              signal: params.signal
            })

        embedAudioMetadata({
          filePath: downloadedPath,
          title: track.title,
          artist: track.artist || finalArtist,
          album: finalTitle,
          trackNumber: track.track_number,
          totalTracks: total,
          coverBytes: params.coverBytes
        })

        completed += 1
        params.onProgress?.({
          stage: 'downloading',
          progress: scaleProgress(range, completed / total),
          message: `Heruntergeladen (${completed}/${total}): ${track.title}`,
          current_track: completed,
          total_tracks: total,
          track_title: track.title,
          track_number: track.track_number,
          track_status: 'success',
          track_error: null
        })
      } catch (err) {
        if (params.signal?.aborted) throw err
        const msg = err instanceof Error ? err.message : String(err)
        errors.push(`${track.title}: ${msg}`)
        completed += 1
        params.onProgress?.({
          stage: 'downloading',
          progress: scaleProgress(range, completed / total),
          message: `Fehler bei „${track.title}“: ${msg}`,
          current_track: completed,
          total_tracks: total,
          track_title: track.title,
          track_number: track.track_number,
          track_status: 'error',
          track_error: msg
        })
      }
    }

    // Concurrency pool of 3
    const queue = selected.map((t, i) => ({ t, i }))
    const workers = Array.from({ length: Math.min(3, queue.length) }, async () => {
      while (queue.length > 0) {
        if (params.signal?.aborted) return
        const next = queue.shift()
        if (!next) return
        await processTrack(next.t, next.i)
      }
    })
    await Promise.all(workers)

    if (params.signal?.aborted) {
      throw new Error('Download wurde vom Benutzer abgebrochen.')
    }

    const finalFiles = await normalizeTrackFilenames(params.outputDir, selected)
    if (!finalFiles.length) {
      throw new Error(errors[0] || 'Es konnten keine Titel heruntergeladen werden.')
    }
    return finalFiles
  }
}
