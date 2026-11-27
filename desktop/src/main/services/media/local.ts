import { execFile } from 'child_process'
import fs from 'fs'
import fsp from 'fs/promises'
import path from 'path'
import { promisify } from 'util'
import { parseFile } from 'music-metadata'
import type { AlbumDetail, TrackItem } from '../../../shared/types'
import { findFfprobeExecutable } from '../binaries'

const execFileAsync = promisify(execFile)

export const SUPPORTED_AUDIO_EXTENSIONS = new Set([
  '.mp3',
  '.m4a',
  '.ogg',
  '.opus',
  '.flac',
  '.wav',
  '.aac'
])
const LOCAL_SCAN_EXTENSIONS = new Set([...SUPPORTED_AUDIO_EXTENSIONS, '.m4b'])
const COVER_FILENAMES = ['cover.jpg', 'cover.jpeg', 'cover.png', 'folder.jpg', 'front.jpg']
const LEADING_TRACK_NUM_RE = /^(\d+)\s*[-._ ]\s*(.+)$/

export async function probeAudioChapters(
  filePath: string
): Promise<Array<{ start_time?: number; end_time?: number; tags?: { title?: string } }>> {
  const ffprobe = findFfprobeExecutable()
  if (!ffprobe || !fs.existsSync(filePath)) return []
  try {
    const { stdout } = await execFileAsync(
      ffprobe,
      ['-v', 'quiet', '-print_format', 'json', '-show_chapters', filePath],
      { windowsHide: true, timeout: 15_000 }
    )
    const parsed = JSON.parse(stdout) as { chapters?: unknown[] }
    return Array.isArray(parsed.chapters)
      ? (parsed.chapters as Array<{ start_time?: number; end_time?: number; tags?: { title?: string } }>)
      : []
  } catch {
    return []
  }
}

export async function lookupAlbumCoverOnline(
  title: string,
  artist = ''
): Promise<Buffer | null> {
  const term = `${artist.trim()} ${title.trim()}`.trim()
  if (!term) return null

  try {
    const params = new URLSearchParams({
      entity: 'album',
      country: 'DE',
      term,
      limit: '5'
    })
    const resp = await fetch(`https://itunes.apple.com/search?${params.toString()}`, {
      headers: { 'User-Agent': 'JoniBoxManager/2.0' },
      signal: AbortSignal.timeout(8000)
    })
    if (!resp.ok) return null
    const payload = (await resp.json()) as { results?: Array<{ artworkUrl100?: string }> }
    for (const item of payload.results ?? []) {
      const art = String(item.artworkUrl100 || '').trim()
      if (!art) continue
      const highRes = art.replace('100x100bb', '600x600bb')
      try {
        const imgResp = await fetch(highRes, { signal: AbortSignal.timeout(8000) })
        if (imgResp.ok) {
          return Buffer.from(await imgResp.arrayBuffer())
        }
      } catch {
        continue
      }
    }
  } catch {
    return null
  }
  return null
}

export class LocalFolderProvider {
  async getAlbumDetail(folderPath: string): Promise<AlbumDetail> {
    const cleanPath = String(folderPath || '').trim()
    if (!cleanPath || !fs.existsSync(cleanPath) || !fs.statSync(cleanPath).isDirectory()) {
      throw new Error('Bitte ein gültiges lokales Album- oder Hörbuch-Verzeichnis auswählen.')
    }

    const absDir = path.resolve(cleanPath)
    const folderName = path.basename(absDir) || 'album'
    const audioEntries = (await fsp.readdir(absDir, { withFileTypes: true }))
      .filter(
        (e) => e.isFile() && LOCAL_SCAN_EXTENSIONS.has(path.extname(e.name).toLowerCase())
      )
      .map((e) => e.name)
      .sort((a, b) => a.localeCompare(b))

    if (!audioEntries.length) {
      throw new Error(
        'Im ausgewählten Verzeichnis wurden keine unterstützten Audio-Dateien gefunden.'
      )
    }

    let manifest: Record<string, unknown> = {}
    const manifestPath = path.join(absDir, 'album.json')
    if (fs.existsSync(manifestPath)) {
      try {
        manifest = JSON.parse(await fsp.readFile(manifestPath, 'utf8'))
      } catch {
        manifest = {}
      }
    }

    const manifestTag = String(manifest.tag_id || '').trim()
    const manifestTitle = String(manifest.titel || '').trim()
    const manifestArtist = String(manifest.interpret || '').trim()
    let manifestAudiobook = Boolean(manifest.audiobook)

    let tracks: TrackItem[] = []
    let detectedAlbum = ''
    let detectedArtist = ''
    let embeddedCover: Buffer | null = null

    for (let i = 0; i < audioEntries.length; i += 1) {
      const entry = audioEntries[i]
      const fullPath = path.join(absDir, entry)
      const stem = path.basename(entry, path.extname(entry))
      const m = LEADING_TRACK_NUM_RE.exec(stem)
      let trackNum = m ? parseInt(m[1], 10) : i + 1
      let trackTitle = m ? m[2].trim() : stem
      let trackArtist = ''
      let durationSecs = 0

      try {
        const meta = await parseFile(fullPath)
        if (meta.format.duration) durationSecs = Math.max(0, Math.round(meta.format.duration))
        if (meta.common.title?.trim()) trackTitle = meta.common.title.trim()
        if (meta.common.artist?.trim()) trackArtist = meta.common.artist.trim()
        if (!detectedAlbum && meta.common.album?.trim()) detectedAlbum = meta.common.album.trim()
        if (!detectedArtist && (meta.common.albumartist || meta.common.artist)) {
          detectedArtist = String(meta.common.albumartist || meta.common.artist).trim()
        }
        if (meta.common.track?.no) trackNum = meta.common.track.no
        if (!embeddedCover && meta.common.picture?.length) {
          embeddedCover = Buffer.from(meta.common.picture[0].data)
        }
      } catch {
        // fallback to filename
      }

      tracks.push({
        track_number: trackNum,
        title: trackTitle,
        artist: trackArtist,
        duration_seconds: durationSecs,
        download_ref: fullPath,
        is_available: true,
        availability_reason: '',
        chapter_start_sec: null,
        chapter_end_sec: null,
        mime_hint: ''
      })
    }

    const finalTitle = manifestTitle || detectedAlbum || folderName
    const finalArtist = manifestArtist || detectedArtist || 'Unbekannter Künstler'

    let supportsChapterSplit = false
    let masterSourceRef = ''
    if (audioEntries.length === 1) {
      const singlePath = path.join(absDir, audioEntries[0])
      const chapters = await probeAudioChapters(singlePath)
      if (chapters.length >= 2) {
        tracks = chapters.map((ch, idx) => {
          const startSec = Number(ch.start_time || 0) || 0
          const endSec =
            ch.end_time !== undefined && ch.end_time !== null ? Number(ch.end_time) : null
          const dur = endSec !== null ? Math.max(0, Math.round(endSec - startSec)) : 0
          return {
            track_number: idx + 1,
            title: String(ch.tags?.title || `Kapitel ${idx + 1}`).trim(),
            artist: finalArtist,
            duration_seconds: dur,
            download_ref: singlePath,
            is_available: true,
            availability_reason: '',
            chapter_start_sec: startSec,
            chapter_end_sec: endSec,
            mime_hint: ''
          }
        })
        supportsChapterSplit = true
        masterSourceRef = singlePath
        manifestAudiobook = true
      }
    }

    let coverBytes: Buffer | null = null
    for (const cname of COVER_FILENAMES) {
      const cpath = path.join(absDir, cname)
      if (fs.existsSync(cpath)) {
        coverBytes = await fsp.readFile(cpath)
        break
      }
    }
    if (!coverBytes) coverBytes = embeddedCover

    return {
      provider_id: 'local',
      item_id: absDir,
      source_url: absDir,
      title: finalTitle,
      artist: finalArtist,
      item_type: manifestAudiobook ? 'audiobook' : 'album',
      year: null,
      cover_url: null,
      cover_data_url: coverBytes ? `data:image/jpeg;base64,${coverBytes.toString('base64')}` : null,
      tracks,
      audiobook_default: manifestAudiobook,
      supports_chapter_split: supportsChapterSplit,
      chapter_split_enabled: true,
      master_source_ref: masterSourceRef,
      tag_id: manifestTag
    }
  }
}
