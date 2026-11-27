import { execFile } from 'child_process'
import fs from 'fs'
import fsp from 'fs/promises'
import path from 'path'
import { promisify } from 'util'
import { File as TagLibFile } from 'node-taglib-sharp'
import type { LibraryNormalizationSummary, NormalizationProgress } from '../../shared/types'

const execFileAsync = promisify(execFile)

export const DEFAULT_TARGET_LUFS = -18.0
export const TAGGABLE_AUDIO_EXTENSIONS = new Set(['.mp3', '.ogg', '.flac', '.m4a'])

const SUMMARY_MARKER_RE = /\bSummary:\s*$/m
const INTEGRATED_LUFS_RE = /Integrated loudness:\s*\r?\n\s*I:\s*([-+]?\d+(?:\.\d+)?|-inf)\s*LUFS/i
const TRUE_PEAK_RE = /True peak:\s*\r?\n\s*Peak:\s*([-+]?\d+(?:\.\d+)?|-inf)\s*dBFS/i

export interface TrackLoudnessMeasurement {
  filePath: string
  integratedLufs: number
  truePeakDbtp: number
  peakLinear: number
  trackGainDb: number
}

export interface AlbumNormalizationResult {
  albumDir: string
  totalFiles: number
  taggedFiles: number
  skippedFiles: number
  failedFiles: number
  albumLufs: number | null
  albumGainDb: number | null
  albumPeak: number | null
  errors: string[]
}

export function dbtpToLinearPeak(truePeakDbtp: number): number {
  if (!Number.isFinite(truePeakDbtp)) return 0
  const linear = Math.pow(10, truePeakDbtp / 20)
  return Math.max(0, Math.round(linear * 1_000_000) / 1_000_000)
}

export function computeReplayGainDb(
  integratedLufs: number,
  targetLufs = DEFAULT_TARGET_LUFS
): number {
  if (!Number.isFinite(integratedLufs) || !Number.isFinite(targetLufs)) return 0
  return Math.round((targetLufs - integratedLufs) * 100) / 100
}

export function formatReplayGainGain(gainDb: number): string {
  const sign = gainDb >= 0 ? '+' : ''
  return `${sign}${gainDb.toFixed(2)} dB`
}

export function formatReplayGainPeak(peakLinear: number): string {
  return Math.max(0, peakLinear).toFixed(6)
}

export function parseFfmpegEbur128Output(
  stderrText: string
): { integratedLufs: number; truePeakDbtp: number } | null {
  if (!stderrText) return null
  const summaryMatch = SUMMARY_MARKER_RE.exec(stderrText)
  const segment = summaryMatch ? stderrText.slice(summaryMatch.index) : stderrText

  const lufsMatch = INTEGRATED_LUFS_RE.exec(segment)
  if (!lufsMatch) return null
  const rawLufs = lufsMatch[1].trim().toLowerCase()
  if (rawLufs === '-inf') return null
  const integratedLufs = Number(rawLufs)
  if (!Number.isFinite(integratedLufs)) return null

  let truePeakDbtp = 0
  const peakMatch = TRUE_PEAK_RE.exec(segment)
  if (peakMatch) {
    const rawPeak = peakMatch[1].trim().toLowerCase()
    if (rawPeak === '-inf') {
      truePeakDbtp = -120
    } else {
      const parsedPeak = Number(rawPeak)
      if (Number.isFinite(parsedPeak)) truePeakDbtp = parsedPeak
    }
  }
  return { integratedLufs, truePeakDbtp }
}

export function computeAlbumLoudness(
  measurements: TrackLoudnessMeasurement[]
): { albumLufs: number; albumPeak: number } {
  if (!measurements.length) {
    throw new Error('At least one track measurement is required for album loudness.')
  }
  const energies = measurements
    .filter((m) => Number.isFinite(m.integratedLufs))
    .map((m) => Math.pow(10, m.integratedLufs / 10))
  if (!energies.length) {
    throw new Error('No finite LUFS measurements available.')
  }
  const meanEnergy = energies.reduce((a, b) => a + b, 0) / energies.length
  const albumLufs = Math.round(10 * Math.log10(Math.max(meanEnergy, 1e-12)) * 100) / 100
  const albumPeak = Math.round(Math.max(...measurements.map((m) => m.peakLinear)) * 1_000_000) / 1_000_000
  return { albumLufs, albumPeak }
}

export async function analyzeTrackLoudness(
  filePath: string,
  ffmpegExecutable: string,
  targetLufs = DEFAULT_TARGET_LUFS,
  timeoutMs = 120_000
): Promise<TrackLoudnessMeasurement | null> {
  if (!ffmpegExecutable || !fs.existsSync(filePath)) return null
  try {
    const { stderr } = await execFileAsync(
      ffmpegExecutable,
      ['-hide_banner', '-nostats', '-i', filePath, '-af', 'ebur128=peak=true', '-f', 'null', '-'],
      {
        windowsHide: true,
        timeout: Math.max(5000, timeoutMs),
        maxBuffer: 8 * 1024 * 1024
      }
    )
    const parsed = parseFfmpegEbur128Output(stderr || '')
    if (!parsed) return null
    return {
      filePath,
      integratedLufs: parsed.integratedLufs,
      truePeakDbtp: parsed.truePeakDbtp,
      peakLinear: dbtpToLinearPeak(parsed.truePeakDbtp),
      trackGainDb: computeReplayGainDb(parsed.integratedLufs, targetLufs)
    }
  } catch {
    return null
  }
}

export function hasReplayGainTags(filePath: string): boolean {
  if (!fs.existsSync(filePath)) return false
  const ext = path.extname(filePath).toLowerCase()
  if (!TAGGABLE_AUDIO_EXTENSIONS.has(ext)) return false
  let file: TagLibFile | null = null
  try {
    file = TagLibFile.createFromPath(filePath)
    return (
      Number.isFinite(file.tag.replayGainTrackGain) &&
      Number.isFinite(file.tag.replayGainAlbumGain)
    )
  } catch {
    return false
  } finally {
    try {
      file?.dispose()
    } catch {
      // ignore
    }
  }
}

export function writeReplayGainTags(
  filePath: string,
  trackGainDb: number,
  trackPeak: number,
  albumGainDb: number,
  albumPeak: number
): boolean {
  const ext = path.extname(filePath).toLowerCase()
  if (!TAGGABLE_AUDIO_EXTENSIONS.has(ext) || !fs.existsSync(filePath)) return false
  let file: TagLibFile | null = null
  try {
    file = TagLibFile.createFromPath(filePath)
    file.tag.replayGainTrackGain = Math.round(trackGainDb * 100) / 100
    file.tag.replayGainTrackPeak = Math.max(0, Math.round(trackPeak * 1_000_000) / 1_000_000)
    file.tag.replayGainAlbumGain = Math.round(albumGainDb * 100) / 100
    file.tag.replayGainAlbumPeak = Math.max(0, Math.round(albumPeak * 1_000_000) / 1_000_000)
    file.save()
    return true
  } catch {
    return false
  } finally {
    try {
      file?.dispose()
    } catch {
      // ignore
    }
  }
}

export function collectTaggableAudioFiles(albumDir: string): string[] {
  if (!fs.existsSync(albumDir)) return []
  return fs
    .readdirSync(albumDir, { withFileTypes: true })
    .filter(
      (entry) =>
        entry.isFile() && TAGGABLE_AUDIO_EXTENSIONS.has(path.extname(entry.name).toLowerCase())
    )
    .map((entry) => path.join(albumDir, entry.name))
    .sort((a, b) => path.basename(a).toLowerCase().localeCompare(path.basename(b).toLowerCase()))
}

export async function normalizeAlbumDirectory(
  albumDir: string,
  ffmpegExecutable: string | null,
  options?: {
    targetLufs?: number
    skipIfTagged?: boolean
    signal?: AbortSignal
  }
): Promise<AlbumNormalizationResult> {
  const targetLufs = options?.targetLufs ?? DEFAULT_TARGET_LUFS
  const skipIfTagged = options?.skipIfTagged ?? false
  const audioFiles = collectTaggableAudioFiles(albumDir)
  const totalFiles = audioFiles.length

  if (totalFiles === 0) {
    return {
      albumDir,
      totalFiles: 0,
      taggedFiles: 0,
      skippedFiles: 0,
      failedFiles: 0,
      albumLufs: null,
      albumGainDb: null,
      albumPeak: null,
      errors: []
    }
  }

  if (skipIfTagged && audioFiles.every((f) => hasReplayGainTags(f))) {
    return {
      albumDir,
      totalFiles,
      taggedFiles: 0,
      skippedFiles: totalFiles,
      failedFiles: 0,
      albumLufs: null,
      albumGainDb: null,
      albumPeak: null,
      errors: []
    }
  }

  if (!ffmpegExecutable) {
    return {
      albumDir,
      totalFiles,
      taggedFiles: 0,
      skippedFiles: 0,
      failedFiles: totalFiles,
      albumLufs: null,
      albumGainDb: null,
      albumPeak: null,
      errors: ['FFmpeg wurde nicht gefunden.']
    }
  }

  const measurements: TrackLoudnessMeasurement[] = []
  const errors: string[] = []
  let failedFiles = 0

  for (const filePath of audioFiles) {
    if (options?.signal?.aborted) break
    const measured = await analyzeTrackLoudness(filePath, ffmpegExecutable, targetLufs)
    if (!measured) {
      failedFiles += 1
      errors.push(`Analyse fehlgeschlagen: ${path.basename(filePath)}`)
    } else {
      measurements.push(measured)
    }
  }

  if (!measurements.length) {
    return {
      albumDir,
      totalFiles,
      taggedFiles: 0,
      skippedFiles: 0,
      failedFiles,
      albumLufs: null,
      albumGainDb: null,
      albumPeak: null,
      errors
    }
  }

  const { albumLufs, albumPeak } = computeAlbumLoudness(measurements)
  const albumGainDb = computeReplayGainDb(albumLufs, targetLufs)

  let taggedFiles = 0
  for (const m of measurements) {
    if (options?.signal?.aborted) break
    const ok = writeReplayGainTags(
      m.filePath,
      m.trackGainDb,
      m.peakLinear,
      albumGainDb,
      albumPeak
    )
    if (ok) {
      taggedFiles += 1
    } else {
      failedFiles += 1
      errors.push(`Tagging fehlgeschlagen: ${path.basename(m.filePath)}`)
    }
  }

  return {
    albumDir,
    totalFiles,
    taggedFiles,
    skippedFiles: 0,
    failedFiles,
    albumLufs,
    albumGainDb,
    albumPeak,
    errors
  }
}

async function isRadioAlbumDir(albumDir: string): Promise<boolean> {
  const manifestPath = path.join(albumDir, 'album.json')
  if (!fs.existsSync(manifestPath)) return false
  try {
    const raw = JSON.parse(await fsp.readFile(manifestPath, 'utf8'))
    return String(raw?.type ?? 'album').trim().toLowerCase() === 'radio'
  } catch {
    return false
  }
}

export async function normalizeSmbLibrary(
  libraryRoot: string,
  ffmpegExecutable: string | null,
  options?: {
    targetLufs?: number
    skipIfTagged?: boolean
    onProgress?: (p: NormalizationProgress) => void
    signal?: AbortSignal
  }
): Promise<LibraryNormalizationSummary> {
  if (!libraryRoot || !fs.existsSync(libraryRoot)) {
    throw new Error(`Bibliotheks-Verzeichnis nicht gefunden: ${libraryRoot}`)
  }

  const entries = (await fsp.readdir(libraryRoot, { withFileTypes: true }))
    .filter((e) => e.isDirectory())
    .sort((a, b) => a.name.toLowerCase().localeCompare(b.name.toLowerCase()))

  const albumDirs: string[] = []
  for (const entry of entries) {
    const full = path.join(libraryRoot, entry.name)
    if (await isRadioAlbumDir(full)) continue
    if (collectTaggableAudioFiles(full).length === 0) continue
    albumDirs.push(full)
  }

  const totalAlbums = albumDirs.length
  let processedAlbums = 0
  let taggedFiles = 0
  let skippedFiles = 0
  let failedFiles = 0
  const errors: string[] = []

  for (let i = 0; i < albumDirs.length; i += 1) {
    if (options?.signal?.aborted) break
    const dir = albumDirs[i]
    const folderName = path.basename(dir)
    options?.onProgress?.({ current: i + 1, total: totalAlbums, folderName })

    const res = await normalizeAlbumDirectory(dir, ffmpegExecutable, {
      targetLufs: options?.targetLufs ?? DEFAULT_TARGET_LUFS,
      skipIfTagged: options?.skipIfTagged ?? true,
      signal: options?.signal
    })
    processedAlbums += 1
    taggedFiles += res.taggedFiles
    skippedFiles += res.skippedFiles
    failedFiles += res.failedFiles
    errors.push(...res.errors)
  }

  return {
    library_root: libraryRoot,
    total_albums: totalAlbums,
    processed_albums: processedAlbums,
    tagged_files: taggedFiles,
    skipped_files: skippedFiles,
    failed_files: failedFiles,
    errors
  }
}
