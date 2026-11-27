import { execFile } from 'child_process'
import fs from 'fs'
import fsp from 'fs/promises'
import net from 'net'
import os from 'os'
import path from 'path'
import { promisify } from 'util'
import { parseFile } from 'music-metadata'
import sharp from 'sharp'
import { normalizeTagId } from '../../../shared/nfcUtils'
import type {
  AlbumImportResult,
  ImportProgressUpdate,
  PreparedAlbumEntry,
  RadioStationEntry,
  TrackItem
} from '../../../shared/types'
import { findFfmpegExecutable } from '../binaries'
import { generateRadioFallbackCover, isValidStreamUrl } from '../radioBrowser'
import { LocalNetworkTransport, TransportError } from '../transport'
import { SUPPORTED_AUDIO_EXTENSIONS } from './local'

const execFileAsync = promisify(execFile)

export const DEFAULT_SMB_SHARE_ROOT = '\\\\jonibox\\Musik'
export const DEFAULT_SMB_USER = 'jonibox'
export const DEFAULT_SMB_PASSWORD = 'jonibox'
export const LARGE_UPLOAD_SMB_THRESHOLD_BYTES = 100 * 1024 * 1024
export const MIN_COVER_SIZE = 500
export const DEFAULT_COVER_SIZE = 600

const INVALID_FS_CHARS_RE = /[<>:"/\\|?*\x00-\x1f]/g
const WHITESPACE_RE = /\s+/g
const LEADING_TRACK_NUMBER_RE = /^(\d+)\s*[-._ ]\s*(.+)$/
const WINDOWS_RESERVED_NAMES = new Set([
  'CON',
  'PRN',
  'AUX',
  'NUL',
  ...Array.from({ length: 9 }, (_, i) => `COM${i + 1}`),
  ...Array.from({ length: 9 }, (_, i) => `LPT${i + 1}`)
])
const COVER_FILENAMES = ['cover.jpg', 'cover.jpeg', 'cover.png', 'folder.jpg', 'front.jpg']

export function getDefaultStagingDir(): string {
  const localAppData = process.env.LOCALAPPDATA?.trim()
  if (localAppData) {
    return path.resolve(localAppData, 'JoniBoxManager', 'prepared_albums')
  }
  return path.resolve(os.homedir(), '.jonibox_manager', 'prepared_albums')
}

export function getDefaultPendingUploadsDir(): string {
  const localAppData = process.env.LOCALAPPDATA?.trim()
  if (localAppData) {
    return path.resolve(localAppData, 'JoniBoxManager', 'pending_uploads')
  }
  return path.resolve(os.homedir(), '.jonibox_manager', 'pending_uploads')
}

export function buildAlbumSlug(title: string, artist = '', fallback = 'album'): string {
  const cleanTitle = String(title || '').trim()
  const cleanArtist = String(artist || '').trim()
  let combined =
    cleanTitle && cleanArtist && !cleanTitle.toLowerCase().includes(cleanArtist.toLowerCase())
      ? `${cleanArtist} - ${cleanTitle}`
      : cleanTitle || cleanArtist

  let sanitized = combined
    .replace(/:/g, ' - ')
    .replace(/\//g, '-')
    .replace(/\\/g, '-')
    .replace(INVALID_FS_CHARS_RE, '')
    .replace(WHITESPACE_RE, ' ')
    .replace(/^[ .\-_]+|[ .\-_]+$/g, '')

  if (!sanitized || sanitized === '.' || sanitized === '..') {
    sanitized = String(fallback || 'album')
      .replace(INVALID_FS_CHARS_RE, '_')
      .replace(/^[ .\-_]+|[ .\-_]+$/g, '')
  }
  if (!sanitized || sanitized === '.' || sanitized === '..') sanitized = 'album'
  if (sanitized.length > 96) {
    sanitized = sanitized.slice(0, 96).replace(/[ .\-_]+$/g, '') || 'album'
  }
  if (WINDOWS_RESERVED_NAMES.has(sanitized.toUpperCase())) {
    sanitized = `${sanitized}_album`
  }
  return sanitized
}

export function buildSafeTrackStem(title: string, fallback = 'Titel'): string {
  let sanitized = String(title || '')
    .trim()
    .replace(/:/g, ' - ')
    .replace(/\//g, '-')
    .replace(/\\/g, '-')
    .replace(INVALID_FS_CHARS_RE, '')
    .replace(WHITESPACE_RE, ' ')
    .replace(/^[ .\-_]+|[ .\-_]+$/g, '')

  if (!sanitized || sanitized === '.' || sanitized === '..') sanitized = fallback
  if (sanitized.length > 84) {
    sanitized = sanitized.slice(0, 84).replace(/[ .\-_]+$/g, '') || fallback
  }
  return sanitized
}

export function ensureUniqueTrackNumbers(tracks: TrackItem[]): void {
  const seen = new Set<number>()
  let nextNum = 1
  for (const track of tracks) {
    let candidate = Math.max(1, Math.trunc(track.track_number || nextNum))
    while (seen.has(candidate)) candidate += 1
    track.track_number = candidate
    seen.add(candidate)
    nextNum = Math.max(nextNum, candidate + 1)
  }
}

export function deriveTrackTitleFromFilename(filename: string): string {
  const stem = path.basename(filename, path.extname(filename))
  const m = LEADING_TRACK_NUMBER_RE.exec(stem)
  return (m ? m[2] : stem).trim() || stem
}

function normalizeMatchText(text: string): string {
  return String(text || '')
    .toLowerCase()
    .replace(/[^0-9a-zäöüß]+/gi, ' ')
    .trim()
}

function matchFileToTrack(filename: string, tracks: TrackItem[]): TrackItem | null {
  const stem = path.basename(filename, path.extname(filename))
  const m = LEADING_TRACK_NUMBER_RE.exec(stem)
  const leadingNum = m ? parseInt(m[1], 10) : null
  const remainderNorm = normalizeMatchText(m ? m[2] : stem)

  if (leadingNum !== null) {
    const byNum = tracks.find((t) => t.track_number === leadingNum)
    if (byNum) return byNum
  }
  if (remainderNorm) {
    const byTitle = tracks.find(
      (t) =>
        normalizeMatchText(buildSafeTrackStem(t.title)) === remainderNorm ||
        normalizeMatchText(t.title) === remainderNorm
    )
    if (byTitle) return byTitle
  }
  return null
}

export async function normalizeTrackFilenames(
  albumDir: string,
  tracks?: TrackItem[]
): Promise<string[]> {
  if (!fs.existsSync(albumDir)) return []
  const entries = (await fsp.readdir(albumDir, { withFileTypes: true }))
    .filter((e) => e.isFile() && SUPPORTED_AUDIO_EXTENSIONS.has(path.extname(e.name).toLowerCase()))
    .map((e) => e.name)
    .sort((a, b) => a.localeCompare(b))

  if (!entries.length) return []

  const knownTracks = tracks ?? []
  const parsed: Array<{ original: string; trackNum: number | null; remainder: string }> = []
  let maxTrackNum = entries.length

  for (const entry of entries) {
    const ext = path.extname(entry)
    const stem = path.basename(entry, ext)
    const m = LEADING_TRACK_NUMBER_RE.exec(stem)
    const leadingNum = m ? parseInt(m[1], 10) : null
    const remainderStem = (m ? m[2] : stem).trim()
    const matched = knownTracks.length ? matchFileToTrack(entry, knownTracks) : null

    if (matched && matched.track_number > 0) {
      maxTrackNum = Math.max(maxTrackNum, matched.track_number)
      const rem = remainderStem ? `${remainderStem}${ext}` : entry
      parsed.push({ original: entry, trackNum: matched.track_number, remainder: rem })
    } else if (leadingNum !== null) {
      maxTrackNum = Math.max(maxTrackNum, leadingNum)
      parsed.push({
        original: entry,
        trackNum: leadingNum,
        remainder: remainderStem ? `${remainderStem}${ext}` : ''
      })
    } else {
      parsed.push({ original: entry, trackNum: null, remainder: entry })
    }
  }

  const padWidth = Math.max(2, String(maxTrackNum).length)
  const finalPaths: string[] = []
  for (const item of parsed) {
    const srcPath = path.join(albumDir, item.original)
    if (item.trackNum === null || !item.remainder) {
      finalPaths.push(srcPath)
      continue
    }
    const targetName = `${String(item.trackNum).padStart(padWidth, '0')} - ${item.remainder}`
    const destPath = path.join(albumDir, targetName)
    if (targetName !== item.original) {
      await fsp.rename(srcPath, destPath)
    }
    if (!finalPaths.includes(destPath)) finalPaths.push(destPath)
  }
  return finalPaths.sort()
}

export async function normalizeCoverImage(
  imageBytes: Buffer,
  outputPath?: string,
  minSize = MIN_COVER_SIZE,
  targetSize = DEFAULT_COVER_SIZE
): Promise<Buffer> {
  if (!imageBytes || imageBytes.length === 0) {
    throw new Error('Cover-Bilddaten sind leer.')
  }

  const img = sharp(imageBytes).rotate()
  const meta = await img.metadata()
  const width = meta.width || 0
  const height = meta.height || 0
  if (width <= 0 || height <= 0) {
    throw new Error('Ungültige Bildabmessungen.')
  }

  const side = Math.min(width, height)
  let pipeline = img.flatten({ background: { r: 18, g: 21, b: 28 } })
  if (width !== height) {
    const left = Math.floor((width - side) / 2)
    const top = Math.floor((height - side) / 2)
    pipeline = pipeline.extract({ left, top, width: side, height: side })
  }

  const desiredMin = Math.max(1, minSize)
  const desiredTarget = Math.max(desiredMin, targetSize)
  if (side < desiredMin || side > 1200) {
    pipeline = pipeline.resize(desiredTarget, desiredTarget, { kernel: 'lanczos3' })
  }

  const jpegBytes = await pipeline.jpeg({ quality: 92, mozjpeg: false }).toBuffer()
  if (outputPath) {
    await fsp.mkdir(path.dirname(path.resolve(outputPath)), { recursive: true })
    await fsp.writeFile(outputPath, jpegBytes)
  }
  return jpegBytes
}

export async function generateFallbackCoverImage(
  titel = 'JoniBox',
  interpret = '',
  size = DEFAULT_COVER_SIZE
): Promise<Buffer> {
  const safeTitle = (titel || 'JoniBox').slice(0, 26).replace(/[<>&"]/g, '')
  const safeSub = (interpret || '').slice(0, 30).replace(/[<>&"]/g, '')
  const svg = `
  <svg width="${size}" height="${size}" viewBox="0 0 ${size} ${size}" xmlns="http://www.w3.org/2000/svg">
    <rect width="100%" height="100%" fill="#1B202B"/>
    <rect x="48" y="48" width="${size - 96}" height="${size - 96}" rx="48" fill="#232A38" stroke="#2B7DE9" stroke-width="6"/>
    <circle cx="${size / 2}" cy="${size * 0.42}" r="${size * 0.16}" fill="#2B7DE9"/>
    <circle cx="${size / 2}" cy="${size * 0.42}" r="${size * 0.06}" fill="#1B202B"/>
    <text x="50%" y="${size * 0.72}" font-family="Segoe UI, Arial, sans-serif" font-size="34" font-weight="bold" fill="#F1F5F9" text-anchor="middle">${safeTitle}</text>
    <text x="50%" y="${size * 0.80}" font-family="Segoe UI, Arial, sans-serif" font-size="22" fill="#94A3B8" text-anchor="middle">${safeSub}</text>
  </svg>`
  return sharp(Buffer.from(svg)).jpeg({ quality: 90 }).toBuffer()
}

async function extractEmbeddedCoverBytes(albumDir: string): Promise<Buffer | null> {
  if (!fs.existsSync(albumDir)) return null
  const files = (await fsp.readdir(albumDir, { withFileTypes: true }))
    .filter(
      (e) =>
        e.isFile() &&
        (SUPPORTED_AUDIO_EXTENSIONS.has(path.extname(e.name).toLowerCase()) ||
          e.name.toLowerCase().endsWith('.m4b'))
    )
    .map((e) => e.name)
    .sort()

  for (const filename of files) {
    try {
      const meta = await parseFile(path.join(albumDir, filename))
      if (meta.common.picture?.length) {
        return Buffer.from(meta.common.picture[0].data)
      }
    } catch {
      continue
    }
  }
  return null
}

async function extractAudioTags(albumDir: string): Promise<{ album: string; artist: string }> {
  if (!fs.existsSync(albumDir)) return { album: '', artist: '' }
  const files = (await fsp.readdir(albumDir, { withFileTypes: true }))
    .filter(
      (e) =>
        e.isFile() &&
        (SUPPORTED_AUDIO_EXTENSIONS.has(path.extname(e.name).toLowerCase()) ||
          e.name.toLowerCase().endsWith('.m4b'))
    )
    .map((e) => e.name)
    .sort()

  for (const filename of files) {
    try {
      const meta = await parseFile(path.join(albumDir, filename))
      const album = (meta.common.album || '').trim()
      const artist = String(meta.common.albumartist || meta.common.artist || '').trim()
      if (album || artist) return { album, artist }
    } catch {
      continue
    }
  }
  return { album: '', artist: '' }
}

function parseUnc(uncPath: string): { host: string; share: string; remainder: string } | null {
  const norm = String(uncPath || '').replace(/\//g, '\\').trim()
  if (!norm.startsWith('\\\\')) return null
  const parts = norm.replace(/^\\+/, '').split('\\').filter(Boolean)
  if (parts.length < 2) return null
  return { host: parts[0], share: parts[1], remainder: parts.slice(2).join('\\') }
}

function buildSmbCandidates(primaryRoot: string, transport?: LocalNetworkTransport): string[] {
  const clean = String(primaryRoot || '').trim()
  if (!clean) return []
  const candidates = [clean]
  const seen = new Set([clean.toLowerCase()])

  const parsed = parseUnc(clean)
  if (!parsed || !transport) return candidates

  const altHosts: string[] = []
  if (transport.lastKnownIp) altHosts.push(transport.lastKnownIp)
  if (transport.host) {
    altHosts.push(transport.host)
    if (transport.host.toLowerCase().endsWith('.local') && transport.host.length > 6) {
      altHosts.push(transport.host.slice(0, -6))
    }
  }
  for (const h of altHosts) {
    if (!h) continue
    let c = `\\\\${h}\\${parsed.share}`
    if (parsed.remainder) c = `${c}\\${parsed.remainder}`
    if (!seen.has(c.toLowerCase())) {
      seen.add(c.toLowerCase())
      candidates.push(c)
    }
  }
  return candidates
}

function checkPort445(host: string, timeoutMs = 600): Promise<boolean> {
  return new Promise((resolve) => {
    const socket = net.createConnection({ host, port: 445 })
    const timer = setTimeout(() => {
      socket.destroy()
      resolve(false)
    }, timeoutMs)
    socket.once('connect', () => {
      clearTimeout(timer)
      socket.destroy()
      resolve(true)
    })
    socket.once('error', () => {
      clearTimeout(timer)
      socket.destroy()
      resolve(false)
    })
  })
}

async function tryWindowsNetUse(shareRoot: string, user: string, pass: string): Promise<boolean> {
  if (process.platform !== 'win32' || !shareRoot || !user) return fs.existsSync(shareRoot)
  try {
    await execFileAsync('net', ['use', shareRoot, pass, `/user:${user}`, '/persistent:yes'], {
      windowsHide: true,
      timeout: 5000
    })
  } catch (err) {
    const msg = err instanceof Error ? err.message : String(err)
    if (msg.includes('1219')) {
      const parsed = parseUnc(shareRoot)
      if (parsed?.host) {
        await execFileAsync('net', ['use', `\\\\${parsed.host}\\IPC$`, '/delete', '/y'], {
          windowsHide: true,
          timeout: 5000
        }).catch(() => {})
      }
      await execFileAsync('net', ['use', shareRoot, '/delete', '/y'], {
        windowsHide: true,
        timeout: 5000
      }).catch(() => {})
      await execFileAsync('net', ['use', shareRoot, pass, `/user:${user}`, '/persistent:yes'], {
        windowsHide: true,
        timeout: 5000
      }).catch(() => {})
    }
  }
  return fs.existsSync(shareRoot)
}

export async function ensureSmbShareAccessible(
  smbShareRoot: string,
  transport?: LocalNetworkTransport
): Promise<string | null> {
  const user = process.env.JONIBOX_SMB_USER || DEFAULT_SMB_USER
  const password = process.env.JONIBOX_SMB_PASSWORD || DEFAULT_SMB_PASSWORD

  for (const candidate of buildSmbCandidates(smbShareRoot, transport)) {
    const parsed = parseUnc(candidate)
    if (!parsed) {
      if (fs.existsSync(candidate)) return candidate
      continue
    }
    const reachable = await checkPort445(parsed.host, 650)
    if (!reachable) continue
    if (fs.existsSync(candidate)) return candidate
    const shareRoot = `\\\\${parsed.host}\\${parsed.share}`
    if (process.platform === 'win32' && (await tryWindowsNetUse(shareRoot, user, password))) {
      if (fs.existsSync(candidate)) return candidate
    }
  }
  return null
}

async function calculateDirSizeBytes(folderPath: string): Promise<number> {
  if (!fs.existsSync(folderPath)) return 0
  let total = 0
  const entries = await fsp.readdir(folderPath, { withFileTypes: true })
  for (const e of entries) {
    const full = path.join(folderPath, e.name)
    if (e.isDirectory()) total += await calculateDirSizeBytes(full)
    else if (e.isFile()) total += (await fsp.stat(full)).size
  }
  return total
}

export function normalizeRadioStations(
  stations: RadioStationEntry[],
  defaultName = 'Webradio',
  defaultSubtitle = 'Webradio'
): RadioStationEntry[] {
  const valid: RadioStationEntry[] = []
  for (const st of stations) {
    const url = String(st.stream_url || '').trim()
    if (!isValidStreamUrl(url)) continue
    valid.push({
      name: String(st.name || '').trim() || defaultName,
      stream_url: url,
      subtitle: String(st.subtitle || '').trim() || defaultSubtitle
    })
  }
  return valid
}

export class MediaPackager {
  stagingDir: string
  pendingUploadsDir: string
  maxUploadRetries = 3

  constructor(
    public transport: LocalNetworkTransport,
    stagingDir?: string,
    pendingUploadsDir?: string
  ) {
    this.stagingDir = stagingDir ? path.resolve(stagingDir) : getDefaultStagingDir()
    this.pendingUploadsDir = pendingUploadsDir
      ? path.resolve(pendingUploadsDir)
      : getDefaultPendingUploadsDir()
  }

  resolveFfmpegExecutable(): string | null {
    return findFfmpegExecutable()
  }

  async downloadCoverBytes(coverUrl: string): Promise<Buffer | null> {
    if (!coverUrl) return null
    try {
      const resp = await fetch(coverUrl, { signal: AbortSignal.timeout(8000) })
      if (!resp.ok) return null
      return Buffer.from(await resp.arrayBuffer())
    } catch {
      return null
    }
  }

  async readManifest(albumDir: string): Promise<Record<string, unknown>> {
    const manifestPath = path.join(albumDir, 'album.json')
    if (!fs.existsSync(manifestPath)) return {}
    try {
      const parsed = JSON.parse(await fsp.readFile(manifestPath, 'utf8'))
      return parsed && typeof parsed === 'object' && !Array.isArray(parsed) ? parsed : {}
    } catch {
      return {}
    }
  }

  async assemblePackage(params: {
    albumDir: string
    tagId: string
    titel?: string
    interpret?: string
    coverBytes?: Buffer | null
    audiobook?: boolean
    tracks?: TrackItem[]
  }): Promise<{ titel: string; interpret: string; trackPaths: string[]; coverPath: string }> {
    const cleanTag = normalizeTagId(params.tagId)
    if (!fs.existsSync(params.albumDir)) {
      throw new Error(`Album-Verzeichnis nicht gefunden: ${params.albumDir}`)
    }

    const trackPaths = await normalizeTrackFilenames(params.albumDir, params.tracks)
    if (!trackPaths.length) {
      throw new Error('Im Ordner wurden keine unterstützten Audio-Tracks gefunden.')
    }

    const tags = await extractAudioTags(params.albumDir)
    const folderFallback = path.basename(params.albumDir) || (cleanTag ? `album_${cleanTag}` : 'album')
    const finalTitel =
      String(params.titel || tags.album || folderFallback).trim() || folderFallback
    const finalInterpret =
      String(params.interpret || tags.artist || 'Unbekannter Künstler').trim() ||
      'Unbekannter Künstler'

    let rawCover = params.coverBytes ?? null
    if (!rawCover) {
      for (const cname of COVER_FILENAMES) {
        const cpath = path.join(params.albumDir, cname)
        if (fs.existsSync(cpath)) {
          rawCover = await fsp.readFile(cpath)
          break
        }
      }
      if (!rawCover) rawCover = await extractEmbeddedCoverBytes(params.albumDir)
    }

    const coverPath = path.join(params.albumDir, 'cover.jpg')
    if (rawCover) {
      try {
        await normalizeCoverImage(rawCover, coverPath)
      } catch {
        const fb = await generateFallbackCoverImage(finalTitel, finalInterpret)
        await normalizeCoverImage(fb, coverPath)
      }
    } else {
      const fb = await generateFallbackCoverImage(finalTitel, finalInterpret)
      await normalizeCoverImage(fb, coverPath)
    }

    const existingManifest = await this.readManifest(params.albumDir)
    const knownTracks = params.tracks ?? []
    const tracksManifest = trackPaths.map((tp) => {
      const basename = path.basename(tp)
      const matched = knownTracks.length ? matchFileToTrack(basename, knownTracks) : null
      return {
        file: basename,
        title: matched?.title?.trim() || deriveTrackTitleFromFilename(basename),
        duration: Math.max(0, Math.round(matched?.duration_seconds || 0))
      }
    })

    const manifestPayload: Record<string, unknown> = {
      tag_id: cleanTag,
      titel: finalTitel,
      interpret: finalInterpret,
      audiobook: Boolean(params.audiobook),
      tracks: tracksManifest
    }
    if (params.audiobook) {
      if ('saved_track_index' in existingManifest) {
        manifestPayload.saved_track_index = existingManifest.saved_track_index
      }
      if ('saved_time_pos' in existingManifest) {
        manifestPayload.saved_time_pos = existingManifest.saved_time_pos
      }
    }
    await fsp.writeFile(
      path.join(params.albumDir, 'album.json'),
      JSON.stringify(manifestPayload, null, 2) + '\n',
      'utf8'
    )

    return { titel: finalTitel, interpret: finalInterpret, trackPaths, coverPath }
  }

  async assembleRadioPackage(params: {
    albumDir: string
    tagId: string
    titel?: string
    interpret?: string
    stations: RadioStationEntry[]
    coverBytes?: Buffer | null
  }): Promise<{ titel: string; interpret: string; stations: RadioStationEntry[]; coverPath: string }> {
    const cleanTag = normalizeTagId(params.tagId)
    await fsp.mkdir(params.albumDir, { recursive: true })
    const fallback = path.basename(params.albumDir) || 'webradio'
    const finalTitel = String(params.titel || fallback).trim() || fallback
    const finalInterpret = String(params.interpret || 'Webradio').trim() || 'Webradio'

    const parsedStations = normalizeRadioStations(params.stations, finalTitel, finalInterpret)
    if (!parsedStations.length) {
      throw new Error('Bitte mindestens eine gültige Stream-URL (http:// oder https://) angeben.')
    }

    let rawCover = params.coverBytes ?? null
    if (!rawCover) {
      for (const cname of COVER_FILENAMES) {
        const cpath = path.join(params.albumDir, cname)
        if (fs.existsSync(cpath)) {
          rawCover = await fsp.readFile(cpath)
          break
        }
      }
    }

    const coverPath = path.join(params.albumDir, 'cover.jpg')
    if (rawCover) {
      try {
        await normalizeCoverImage(rawCover, coverPath)
      } catch {
        const fb = await generateRadioFallbackCover(finalTitel, finalInterpret)
        await normalizeCoverImage(fb, coverPath)
      }
    } else {
      const fb = await generateRadioFallbackCover(finalTitel, finalInterpret)
      await normalizeCoverImage(fb, coverPath)
    }

    const manifestPayload = {
      tag_id: cleanTag,
      type: 'radio',
      titel: finalTitel,
      interpret: finalInterpret,
      audiobook: false,
      stream_url: parsedStations[0].stream_url,
      stations: parsedStations
    }
    await fsp.writeFile(
      path.join(params.albumDir, 'album.json'),
      JSON.stringify(manifestPayload, null, 2) + '\n',
      'utf8'
    )
    return { titel: finalTitel, interpret: finalInterpret, stations: parsedStations, coverPath }
  }

  getCachedZipPath(folderName: string): string {
    const slug = buildAlbumSlug(folderName, '', 'album')
    return path.join(this.pendingUploadsDir, `${slug}.zip`)
  }

  async savePackageToCachedZip(
    albumDir: string,
    folderName: string,
    tagId = ''
  ): Promise<string> {
    await fsp.mkdir(this.pendingUploadsDir, { recursive: true })
    const zipPath = this.getCachedZipPath(folderName)
    return LocalNetworkTransport.buildAlbumZipFile(
      albumDir,
      zipPath,
      folderName,
      normalizeTagId(tagId)
    )
  }

  async removeCachedZip(zipPath: string | null): Promise<void> {
    if (zipPath && fs.existsSync(zipPath)) {
      await fsp.unlink(zipPath).catch(() => {})
    }
  }

  async deployPackage(params: {
    albumDir: string
    tagId: string
    deployMode: 'auto' | 'rest' | 'smb'
    smbShareRoot?: string
    cachedZipPath?: string
    onProgress?: (u: ImportProgressUpdate) => void
    signal?: AbortSignal
  }): Promise<'smb' | 'rest'> {
    const cleanTag = normalizeTagId(params.tagId)
    if (!fs.existsSync(params.albumDir)) {
      throw new Error(`Album-Paket nicht gefunden: ${params.albumDir}`)
    }
    const folderName =
      path.basename(params.albumDir) || (cleanTag ? `album_${cleanTag}` : 'unassigned_album')

    const dirSize = await calculateDirSizeBytes(params.albumDir)
    const zipSize =
      params.cachedZipPath && fs.existsSync(params.cachedZipPath)
        ? (await fsp.stat(params.cachedZipPath)).size
        : 0
    const packageSize = Math.max(dirSize, zipSize)
    const forceSmb = packageSize >= LARGE_UPLOAD_SMB_THRESHOLD_BYTES

    const candidateSmb = params.smbShareRoot?.trim() || this.transport.smbShareRoot || ''
    let useSmb = false
    let resolvedSmb: string | null = null

    if (forceSmb && params.deployMode !== 'smb') {
      const targetSmb = candidateSmb || DEFAULT_SMB_SHARE_ROOT
      params.onProgress?.({
        stage: 'deploying',
        progress: 0.89,
        message: `Paket ist ${(packageSize / (1024 * 1024)).toFixed(1)} MB groß (≥ 100 MB) – nutze SMB-Transfer nach ${targetSmb} …`,
        current_track: 0,
        total_tracks: 0,
        track_title: '',
        track_number: null,
        track_status: '',
        track_error: null
      })
      resolvedSmb = await ensureSmbShareAccessible(targetSmb, this.transport)
      if (!resolvedSmb) {
        throw new Error(
          `Große Alben ab 100 MB werden per SMB übertragen, aber die SMB-Freigabe „${targetSmb}“ ist nicht erreichbar.`
        )
      }
      useSmb = true
    } else if (params.deployMode === 'smb') {
      const targetSmb = candidateSmb || DEFAULT_SMB_SHARE_ROOT
      resolvedSmb = await ensureSmbShareAccessible(targetSmb, this.transport)
      if (!resolvedSmb) throw new Error(`SMB-Freigabe „${targetSmb}“ ist nicht erreichbar.`)
      useSmb = true
    } else if (params.deployMode === 'auto' && candidateSmb) {
      resolvedSmb = await ensureSmbShareAccessible(candidateSmb, this.transport)
      useSmb = resolvedSmb !== null
    }

    let lastErr: Error | null = null
    for (let attempt = 0; attempt <= this.maxUploadRetries; attempt += 1) {
      if (params.signal?.aborted) throw new Error('Übertragung wurde abgebrochen.')
      try {
        if (useSmb && resolvedSmb) {
          params.onProgress?.({
            stage: 'deploying',
            progress: 0.9,
            message: `Kopiere Album per SMB nach ${resolvedSmb} …`,
            current_track: 0,
            total_tracks: 0,
            track_title: '',
            track_number: null,
            track_status: '',
            track_error: null
          })
          const destDir = path.join(resolvedSmb, folderName)
          await fsp.rm(destDir, { recursive: true, force: true })
          await fsp.cp(params.albumDir, destDir, { recursive: true })
          params.onProgress?.({
            stage: 'rescanning',
            progress: 0.96,
            message: 'Aktualisiere Musikbibliothek auf der JoniBox …',
            current_track: 0,
            total_tracks: 0,
            track_title: '',
            track_number: null,
            track_status: '',
            track_error: null
          })
          const ok = await this.transport.rescanLibrary()
          if (!ok) throw new Error(this.transport.lastError || 'Rescan fehlgeschlagen.')
          return 'smb'
        }

        params.onProgress?.({
          stage: 'deploying',
          progress: 0.9,
          message: 'Übertrage Album-ZIP per REST-API an die JoniBox …',
          current_track: 0,
          total_tracks: 0,
          track_title: '',
          track_number: null,
          track_status: '',
          track_error: null
        })
        const zipPath =
          params.cachedZipPath && fs.existsSync(params.cachedZipPath)
            ? params.cachedZipPath
            : await this.savePackageToCachedZip(params.albumDir, folderName, cleanTag)
        const uploaded = await this.transport.uploadAlbumZipFile(zipPath, folderName, cleanTag)
        if (!uploaded) {
          throw new Error(this.transport.lastError || 'Upload zur JoniBox fehlgeschlagen.')
        }
        params.onProgress?.({
          stage: 'rescanning',
          progress: 0.96,
          message: 'Aktualisiere Musikbibliothek auf der JoniBox …',
          current_track: 0,
          total_tracks: 0,
          track_title: '',
          track_number: null,
          track_status: '',
          track_error: null
        })
        const ok = await this.transport.rescanLibrary()
        if (!ok) throw new Error(this.transport.lastError || 'Rescan fehlgeschlagen.')
        return 'rest'
      } catch (err) {
        lastErr = err instanceof Error ? err : new Error(String(err))
        if (
          !useSmb &&
          this.transport.lastErrorStatusCode &&
          [400, 401, 403, 404, 409, 422].includes(this.transport.lastErrorStatusCode)
        ) {
          throw lastErr
        }
        if (attempt < this.maxUploadRetries) {
          await new Promise((r) => setTimeout(r, 1500 * (attempt + 1)))
        }
      }
    }
    throw lastErr ?? new Error('Übertragung fehlgeschlagen.')
  }

  resolvePreparedAlbumDir(folderName: string): string {
    const clean = String(folderName || '').trim()
    if (!clean) throw new Error('Kein vorbereitetes Album angegeben.')
    const candidate = path.resolve(this.stagingDir, clean)
    const rel = path.relative(this.stagingDir, candidate)
    if (!rel || rel.startsWith('..') || path.isAbsolute(rel)) {
      throw new Error('Ungültiger Ordnername für das vorbereitete Album.')
    }
    return candidate
  }

  async listPreparedAlbums(): Promise<PreparedAlbumEntry[]> {
    if (!fs.existsSync(this.stagingDir)) return []
    const dirs = (await fsp.readdir(this.stagingDir, { withFileTypes: true }))
      .filter((e) => e.isDirectory())
      .map((e) => e.name)
      .sort()

    const entries: PreparedAlbumEntry[] = []
    for (const folderName of dirs) {
      const albumDir = path.join(this.stagingDir, folderName)
      const files = await fsp.readdir(albumDir).catch(() => [] as string[])
      const manifest = await this.readManifest(albumDir)
      const rawType = String(manifest.type || manifest.media_type || 'album').trim().toLowerCase()
      const isRadio = rawType === 'radio'
      const audioCount = files.filter((f) =>
        SUPPORTED_AUDIO_EXTENSIONS.has(path.extname(f).toLowerCase())
      ).length

      let titel = String(manifest.titel || '').trim()
      let interpret = String(manifest.interpret || '').trim()
      const tagId = String(manifest.tag_id || '').trim()
      const audiobook = isRadio ? false : Boolean(manifest.audiobook)

      let stations: RadioStationEntry[] = []
      if (isRadio) {
        const rawStations = Array.isArray(manifest.stations)
          ? (manifest.stations as RadioStationEntry[])
          : manifest.stream_url
            ? [{ name: titel || folderName, stream_url: String(manifest.stream_url), subtitle: interpret || 'Webradio' }]
            : []
        stations = normalizeRadioStations(rawStations, titel || folderName, interpret || 'Webradio')
        if (!stations.length) continue
        titel = titel || stations[0].name
        interpret = interpret || stations[0].subtitle || 'Webradio'
      } else {
        if (audioCount === 0) continue
        if (!titel || !interpret) {
          const tags = await extractAudioTags(albumDir)
          titel = titel || tags.album || folderName
          interpret = interpret || tags.artist || 'Unbekannter Künstler'
        }
      }

      let coverDataUrl: string | null = null
      let hasCover = false
      for (const cname of COVER_FILENAMES) {
        const cp = path.join(albumDir, cname)
        if (fs.existsSync(cp)) {
          hasCover = true
          const buf = await fsp.readFile(cp).catch(() => null)
          if (buf) coverDataUrl = `data:image/jpeg;base64,${buf.toString('base64')}`
          break
        }
      }

      entries.push({
        folder_name: folderName,
        folder_path: albumDir,
        titel,
        interpret,
        tag_id: tagId,
        track_count: audioCount,
        audiobook,
        has_cover: hasCover,
        media_type: isRadio ? 'radio' : 'album',
        stream_url: stations[0]?.stream_url ?? '',
        station_count: stations.length,
        cover_data_url: coverDataUrl
      })
    }

    entries.sort((a, b) => a.titel.toLowerCase().localeCompare(b.titel.toLowerCase()))
    return entries
  }

  async deployPreparedAlbum(params: {
    folderName: string
    deployMode: 'auto' | 'rest' | 'smb'
    smbShareRoot?: string
    onProgress?: (u: ImportProgressUpdate) => void
    signal?: AbortSignal
  }): Promise<AlbumImportResult> {
    const albumDir = this.resolvePreparedAlbumDir(params.folderName)
    if (!fs.existsSync(albumDir)) {
      throw new Error(`Vorbereitetes Album nicht gefunden: ${params.folderName}`)
    }
    const manifest = await this.readManifest(albumDir)
    const rawType = String(manifest.type || manifest.media_type || 'album').trim().toLowerCase()
    const isRadio = rawType === 'radio'
    const tagId = normalizeTagId(String(manifest.tag_id || ''))
    const titel = String(manifest.titel || params.folderName).trim()
    const interpret = String(manifest.interpret || (isRadio ? 'Webradio' : 'Unbekannter Künstler')).trim()

    if (!tagId) {
      throw new Error('Dieses vorbereitete Album hat noch keine NFC-Kachel-ID.')
    }

    const usedMethod = await this.deployPackage({
      albumDir,
      tagId,
      deployMode: params.deployMode,
      smbShareRoot: params.smbShareRoot,
      onProgress: params.onProgress,
      signal: params.signal
    })

    const files = await fsp.readdir(albumDir).catch(() => [] as string[])
    const trackCount = isRadio
      ? 0
      : files.filter((f) => SUPPORTED_AUDIO_EXTENSIONS.has(path.extname(f).toLowerCase())).length
    const stationCount = isRadio && Array.isArray(manifest.stations) ? manifest.stations.length : 0

    return {
      success: true,
      tag_id: tagId,
      titel,
      interpret,
      folder_name: params.folderName,
      track_count: trackCount,
      deploy_method: usedMethod,
      local_package_path: albumDir,
      error_message: null,
      audiobook: Boolean(manifest.audiobook),
      media_type: isRadio ? 'radio' : 'album',
      station_count: stationCount
    }
  }

  async deletePreparedAlbum(folderName: string): Promise<boolean> {
    const albumDir = this.resolvePreparedAlbumDir(folderName)
    if (!fs.existsSync(albumDir)) return false
    await fsp.rm(albumDir, { recursive: true, force: true })
    return true
  }
}
