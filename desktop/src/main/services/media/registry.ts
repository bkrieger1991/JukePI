import fs from 'fs'
import fsp from 'fs/promises'
import os from 'os'
import path from 'path'
import { normalizeTagId } from '../../../shared/nfcUtils'
import type {
  AlbumDetail,
  AlbumImportResult,
  AlbumSearchResult,
  ArtistSearchResult,
  DeployAlbumRequest,
  DeployRadioRequest,
  ImportProgressUpdate,
  LibraryNormalizationSummary,
  NormalizationProgress,
  PreparedAlbumEntry
} from '../../../shared/types'
import {
  DEFAULT_TARGET_LUFS,
  normalizeAlbumDirectory,
  normalizeSmbLibrary
} from '../audioNormalizer'
import { findFfmpegExecutable } from '../binaries'
import type { LocalNetworkTransport } from '../transport'
import { ARDAudiothekProvider } from './ard'
import { MediaDownloader } from './downloader'
import { UniversalLinkProvider } from './link'
import { LibriVoxProvider } from './librivox'
import { LocalFolderProvider, lookupAlbumCoverOnline } from './local'
import {
  DEFAULT_SMB_SHARE_ROOT,
  MediaPackager,
  buildAlbumSlug,
  ensureSmbShareAccessible,
  ensureUniqueTrackNumbers,
  normalizeCoverImage,
  normalizeRadioStations
} from './packager'
import { PodcastProvider } from './podcast'
import { YTMusicProvider } from './ytmusic'

export class MediaImportService {
  readonly ytmusic = new YTMusicProvider()
  readonly ard = new ARDAudiothekProvider()
  readonly podcast = new PodcastProvider()
  readonly librivox = new LibriVoxProvider()
  readonly link = new UniversalLinkProvider(this.ytmusic, this.ard, this.podcast)
  readonly local = new LocalFolderProvider()
  readonly downloader = new MediaDownloader()
  readonly packager: MediaPackager

  private activeAbortController: AbortController | null = null

  constructor(public transport: LocalNetworkTransport) {
    this.packager = new MediaPackager(transport)
  }

  cancelImport(): void {
    this.activeAbortController?.abort()
  }

  private beginOperation(): AbortController {
    this.activeAbortController?.abort()
    this.activeAbortController = new AbortController()
    return this.activeAbortController
  }

  async searchMusic(
    query: string,
    searchType: 'album' | 'artist' | 'playlist' = 'album',
    limit = 20
  ): Promise<{ albums: AlbumSearchResult[]; artists: ArtistSearchResult[] }> {
    return this.ytmusic.searchAlbums(query, limit, searchType)
  }

  async getArtistAlbums(artistId: string, includeSingles = false): Promise<AlbumSearchResult[]> {
    return this.ytmusic.getArtistAlbums(artistId, includeSingles)
  }

  async searchAudiobooks(
    query: string,
    sourceFilter = 'all',
    limit = 15
  ): Promise<{ results: AlbumSearchResult[]; warnings: string[] }> {
    const filter = sourceFilter.trim().toLowerCase()
    const targets =
      !filter || filter === 'all' || filter === 'alle' ? ['ard', 'podcast', 'librivox'] : [filter]

    const warnings: string[] = []
    const perProvider = await Promise.all(
      targets.map(async (pid) => {
        try {
          if (pid === 'ard') return await this.ard.searchAlbums(query, limit)
          if (pid === 'podcast') return await this.podcast.searchAlbums(query, limit)
          if (pid === 'librivox') return await this.librivox.searchAlbums(query, limit)
          return []
        } catch (err) {
          warnings.push(`${pid}: ${err instanceof Error ? err.message : String(err)}`)
          return []
        }
      })
    )

    const combined: AlbumSearchResult[] = []
    const maxLen = Math.max(0, ...perProvider.map((l) => l.length))
    for (let i = 0; i < maxLen; i += 1) {
      for (const list of perProvider) {
        if (i < list.length) combined.push(list[i])
      }
    }
    return { results: combined, warnings }
  }

  async getCuratedSection(section: string): Promise<AlbumSearchResult[]> {
    const sec = section.trim().toLowerCase()
    if (sec === 'klassiker') return this.librivox.getCuratedCollections()
    return this.ard.getCuratedCollections(sec)
  }

  async getAlbumDetail(providerId: string, itemId: string): Promise<AlbumDetail> {
    const pid = providerId.trim().toLowerCase()
    let detail: AlbumDetail
    if (pid === 'ytmusic') detail = await this.ytmusic.getAlbumDetail(itemId)
    else if (pid === 'ard') detail = await this.ard.getAlbumDetail(itemId)
    else if (pid === 'podcast') detail = await this.podcast.getAlbumDetail(itemId)
    else if (pid === 'librivox') detail = await this.librivox.getAlbumDetail(itemId)
    else if (pid === 'local') detail = await this.local.getAlbumDetail(itemId)
    else detail = await this.link.getAlbumDetail(itemId)

    ensureUniqueTrackNumbers(detail.tracks)
    if (!detail.cover_data_url && detail.cover_url) {
      const raw = await this.packager.downloadCoverBytes(detail.cover_url)
      if (raw) {
        try {
          const norm = await normalizeCoverImage(raw)
          detail.cover_data_url = `data:image/jpeg;base64,${norm.toString('base64')}`
        } catch {
          detail.cover_data_url = `data:image/jpeg;base64,${raw.toString('base64')}`
        }
      }
    }
    return detail
  }

  async loadFromLink(url: string): Promise<AlbumDetail> {
    return this.getAlbumDetail('link', url)
  }

  async loadLocalFolder(folderPath: string): Promise<AlbumDetail> {
    return this.getAlbumDetail('local', folderPath)
  }

  async lookupCoverOnline(title: string, artist = ''): Promise<string | null> {
    const raw = await lookupAlbumCoverOnline(title, artist)
    if (!raw) return null
    const norm = await normalizeCoverImage(raw).catch(() => raw)
    return `data:image/jpeg;base64,${norm.toString('base64')}`
  }

  private decodeDataUrl(dataUrl: string | null): Buffer | null {
    if (!dataUrl) return null
    const idx = dataUrl.indexOf(',')
    if (idx === -1) return null
    return Buffer.from(dataUrl.slice(idx + 1), 'base64')
  }

  private async runAlbumPipeline(
    req: DeployAlbumRequest,
    prepareOnly: boolean,
    onProgress: (u: ImportProgressUpdate) => void
  ): Promise<AlbumImportResult> {
    const ctrl = this.beginOperation()
    const cleanTag = normalizeTagId(req.tagId)
    const finalTitel = String(req.titel || req.detail.title || 'Album').trim()
    const finalInterpret = String(
      req.interpret || req.detail.artist || 'Unbekannter Künstler'
    ).trim()
    const folderName = buildAlbumSlug(
      finalTitel,
      finalInterpret,
      cleanTag ? `album_${cleanTag}` : 'album'
    )

    let coverBytes = this.decodeDataUrl(req.detail.cover_data_url)
    if (!coverBytes && req.detail.cover_url) {
      onProgress({
        stage: 'metadata',
        progress: 0.04,
        message: 'Lade Cover-Bild …',
        current_track: 0,
        total_tracks: req.detail.tracks.length,
        track_title: '',
        track_number: null,
        track_status: '',
        track_error: null
      })
      const raw = await this.packager.downloadCoverBytes(req.detail.cover_url)
      if (raw) coverBytes = await normalizeCoverImage(raw).catch(() => raw)
    }

    let tmpRoot: string | null = null
    let albumDir: string
    const preExisted = prepareOnly && fs.existsSync(path.join(this.packager.stagingDir, folderName))
    if (prepareOnly) {
      await fsp.mkdir(this.packager.stagingDir, { recursive: true })
      albumDir = path.join(this.packager.stagingDir, folderName)
      await fsp.mkdir(albumDir, { recursive: true })
    } else {
      tmpRoot = await fsp.mkdtemp(path.join(os.tmpdir(), 'jonibox_import_'))
      albumDir = path.join(tmpRoot, folderName)
      await fsp.mkdir(albumDir, { recursive: true })
    }

    try {
      await this.downloader.downloadAlbumTracks({
        detail: req.detail,
        outputDir: albumDir,
        onProgress,
        signal: ctrl.signal,
        progressRange: [0.08, 0.8],
        titleOverride: finalTitel,
        artistOverride: finalInterpret,
        coverBytes
      })

      onProgress({
        stage: 'packaging',
        progress: 0.84,
        message: 'Erstelle album.json und optimiere Cover-Bild …',
        current_track: req.detail.tracks.length,
        total_tracks: req.detail.tracks.length,
        track_title: '',
        track_number: null,
        track_status: '',
        track_error: null
      })
      const pkg = await this.packager.assemblePackage({
        albumDir,
        tagId: cleanTag,
        titel: finalTitel,
        interpret: finalInterpret,
        coverBytes,
        audiobook: req.audiobook,
        tracks: req.detail.tracks
      })

      const ffmpeg = findFfmpegExecutable()
      if (ffmpeg && req.normalizeAudio !== false) {
        onProgress({
          stage: 'normalizing',
          progress: 0.87,
          message: 'Analysiere Lautstärke (ReplayGain) …',
          current_track: pkg.trackPaths.length,
          total_tracks: pkg.trackPaths.length,
          track_title: '',
          track_number: null,
          track_status: '',
          track_error: null
        })
        await normalizeAlbumDirectory(albumDir, ffmpeg, {
          targetLufs: DEFAULT_TARGET_LUFS,
          skipIfTagged: false,
          signal: ctrl.signal
        }).catch(() => {})
      }

      if (prepareOnly) {
        onProgress({
          stage: 'completed',
          progress: 1,
          message: `Fertig! „${pkg.titel}“ (${pkg.trackPaths.length} Titel) wurde lokal vorbereitet.`,
          current_track: pkg.trackPaths.length,
          total_tracks: pkg.trackPaths.length,
          track_title: '',
          track_number: null,
          track_status: '',
          track_error: null
        })
        return {
          success: true,
          tag_id: cleanTag,
          titel: pkg.titel,
          interpret: pkg.interpret,
          folder_name: folderName,
          track_count: pkg.trackPaths.length,
          deploy_method: 'staged',
          local_package_path: albumDir,
          error_message: null,
          audiobook: req.audiobook,
          media_type: 'album',
          station_count: 0
        }
      }

      onProgress({
        stage: 'packaging',
        progress: 0.88,
        message: 'Erstelle lokales Upload-Archiv (.zip) …',
        current_track: pkg.trackPaths.length,
        total_tracks: pkg.trackPaths.length,
        track_title: '',
        track_number: null,
        track_status: '',
        track_error: null
      })
      const cachedZip = await this.packager.savePackageToCachedZip(albumDir, folderName, cleanTag)
      const usedMethod = await this.packager.deployPackage({
        albumDir,
        tagId: cleanTag,
        deployMode: req.transferMode,
        smbShareRoot: req.smbShareRoot,
        cachedZipPath: cachedZip,
        onProgress,
        signal: ctrl.signal
      })
      await this.packager.removeCachedZip(cachedZip)

      onProgress({
        stage: 'completed',
        progress: 1,
        message: `Fertig! „${pkg.titel}“ (${pkg.trackPaths.length} Titel) wurde erfolgreich übertragen.`,
        current_track: pkg.trackPaths.length,
        total_tracks: pkg.trackPaths.length,
        track_title: '',
        track_number: null,
        track_status: '',
        track_error: null
      })
      return {
        success: true,
        tag_id: cleanTag,
        titel: pkg.titel,
        interpret: pkg.interpret,
        folder_name: folderName,
        track_count: pkg.trackPaths.length,
        deploy_method: usedMethod,
        local_package_path: null,
        error_message: null,
        audiobook: req.audiobook,
        media_type: 'album',
        station_count: 0
      }
    } catch (err) {
      if (prepareOnly && !preExisted) {
        await fsp.rm(albumDir, { recursive: true, force: true }).catch(() => {})
      }
      const msg = err instanceof Error ? err.message : String(err)
      const cancelled = ctrl.signal.aborted
      onProgress({
        stage: cancelled ? 'cancelled' : 'error',
        progress: cancelled ? 0 : 1,
        message: msg,
        current_track: 0,
        total_tracks: 0,
        track_title: '',
        track_number: null,
        track_status: '',
        track_error: msg
      })
      return {
        success: false,
        tag_id: cleanTag,
        titel: finalTitel,
        interpret: finalInterpret,
        folder_name: folderName,
        track_count: 0,
        deploy_method: '',
        local_package_path: null,
        error_message: msg,
        audiobook: req.audiobook,
        media_type: 'album',
        station_count: 0
      }
    } finally {
      if (tmpRoot) await fsp.rm(tmpRoot, { recursive: true, force: true }).catch(() => {})
    }
  }

  async deployAlbum(
    req: DeployAlbumRequest,
    onProgress: (u: ImportProgressUpdate) => void
  ): Promise<AlbumImportResult> {
    return this.runAlbumPipeline(req, false, onProgress)
  }

  async prepareAlbum(
    req: DeployAlbumRequest,
    onProgress: (u: ImportProgressUpdate) => void
  ): Promise<AlbumImportResult> {
    return this.runAlbumPipeline(req, true, onProgress)
  }

  private async runRadioPipeline(
    req: DeployRadioRequest,
    prepareOnly: boolean,
    onProgress: (u: ImportProgressUpdate) => void
  ): Promise<AlbumImportResult> {
    const cleanTag = normalizeTagId(req.tagId)
    const parsedStations = normalizeRadioStations(
      req.stations,
      req.titel || 'Webradio',
      req.interpret || 'Webradio'
    )
    if (!parsedStations.length) {
      throw new Error('Bitte mindestens eine gültige Stream-URL (http:// oder https://) angeben.')
    }
    const finalTitel = String(req.titel || parsedStations[0].name).trim()
    const finalInterpret = String(
      req.interpret || parsedStations[0].subtitle || 'Webradio'
    ).trim()
    const folderName = buildAlbumSlug(finalTitel, '', cleanTag ? `radio_${cleanTag}` : 'webradio')

    let tmpRoot: string | null = null
    const albumDir = prepareOnly
      ? path.join(this.packager.stagingDir, folderName)
      : path.join((tmpRoot = await fsp.mkdtemp(path.join(os.tmpdir(), 'jonibox_radio_'))), folderName)

    try {
      onProgress({
        stage: 'packaging',
        progress: 0.45,
        message: 'Erstelle Radio-Kachel (album.json & Sender-Logo) …',
        current_track: 0,
        total_tracks: parsedStations.length,
        track_title: '',
        track_number: null,
        track_status: '',
        track_error: null
      })

      const pkg = await this.packager.assembleRadioPackage({
        albumDir,
        tagId: cleanTag,
        titel: finalTitel,
        interpret: finalInterpret,
        stations: parsedStations,
        coverBytes: this.decodeDataUrl(req.coverDataUrl ?? null)
      })

      if (prepareOnly) {
        onProgress({
          stage: 'completed',
          progress: 1,
          message: `Fertig! Radio-Kachel „${pkg.titel}“ (${pkg.stations.length} Sender) lokal vorbereitet.`,
          current_track: pkg.stations.length,
          total_tracks: pkg.stations.length,
          track_title: '',
          track_number: null,
          track_status: '',
          track_error: null
        })
        return {
          success: true,
          tag_id: cleanTag,
          titel: pkg.titel,
          interpret: pkg.interpret,
          folder_name: folderName,
          track_count: 0,
          deploy_method: 'staged',
          local_package_path: albumDir,
          error_message: null,
          audiobook: false,
          media_type: 'radio',
          station_count: pkg.stations.length
        }
      }

      const usedMethod = await this.packager.deployPackage({
        albumDir,
        tagId: cleanTag,
        deployMode: req.transferMode,
        smbShareRoot: req.smbShareRoot,
        onProgress
      })
      onProgress({
        stage: 'completed',
        progress: 1,
        message: `Fertig! Radio-Kachel „${pkg.titel}“ wurde erfolgreich übertragen.`,
        current_track: pkg.stations.length,
        total_tracks: pkg.stations.length,
        track_title: '',
        track_number: null,
        track_status: '',
        track_error: null
      })
      return {
        success: true,
        tag_id: cleanTag,
        titel: pkg.titel,
        interpret: pkg.interpret,
        folder_name: folderName,
        track_count: 0,
        deploy_method: usedMethod,
        local_package_path: null,
        error_message: null,
        audiobook: false,
        media_type: 'radio',
        station_count: pkg.stations.length
      }
    } finally {
      if (tmpRoot) await fsp.rm(tmpRoot, { recursive: true, force: true }).catch(() => {})
    }
  }

  async deployRadioTile(
    req: DeployRadioRequest,
    onProgress: (u: ImportProgressUpdate) => void
  ): Promise<AlbumImportResult> {
    return this.runRadioPipeline(req, false, onProgress)
  }

  async prepareRadioTile(
    req: DeployRadioRequest,
    onProgress: (u: ImportProgressUpdate) => void
  ): Promise<AlbumImportResult> {
    return this.runRadioPipeline(req, true, onProgress)
  }

  async listPreparedAlbums(): Promise<PreparedAlbumEntry[]> {
    return this.packager.listPreparedAlbums()
  }

  async loadPreparedAlbumAsDetail(folderName: string): Promise<AlbumDetail> {
    const dir = this.packager.resolvePreparedAlbumDir(folderName)
    return this.local.getAlbumDetail(dir)
  }

  async deployPreparedAlbum(
    folderName: string,
    transferMode: 'auto' | 'rest' | 'smb',
    smbShareRoot: string | undefined,
    onProgress: (u: ImportProgressUpdate) => void
  ): Promise<AlbumImportResult> {
    const ctrl = this.beginOperation()
    return this.packager.deployPreparedAlbum({
      folderName,
      deployMode: transferMode,
      smbShareRoot,
      onProgress,
      signal: ctrl.signal
    })
  }

  async deployAllPrepared(
    transferMode: 'auto' | 'rest' | 'smb',
    smbShareRoot: string | undefined,
    onProgress: (u: ImportProgressUpdate) => void
  ): Promise<AlbumImportResult[]> {
    const list = await this.listPreparedAlbums()
    const results: AlbumImportResult[] = []
    for (const entry of list) {
      if (!entry.tag_id.trim()) continue
      try {
        results.push(
          await this.deployPreparedAlbum(entry.folder_name, transferMode, smbShareRoot, onProgress)
        )
      } catch (err) {
        results.push({
          success: false,
          tag_id: entry.tag_id,
          titel: entry.titel,
          interpret: entry.interpret,
          folder_name: entry.folder_name,
          track_count: entry.track_count,
          deploy_method: '',
          local_package_path: entry.folder_path,
          error_message: err instanceof Error ? err.message : String(err),
          audiobook: entry.audiobook,
          media_type: entry.media_type,
          station_count: entry.station_count
        })
      }
    }
    return results
  }

  async deletePreparedAlbum(folderName: string): Promise<boolean> {
    return this.packager.deletePreparedAlbum(folderName)
  }

  async normalizeLibraryOverSmb(
    smbShareRoot: string | undefined,
    onProgress: (p: NormalizationProgress) => void
  ): Promise<LibraryNormalizationSummary> {
    const rawRoot =
      smbShareRoot?.trim() || this.transport.smbShareRoot || DEFAULT_SMB_SHARE_ROOT
    const root = await ensureSmbShareAccessible(rawRoot, this.transport)
    if (!root) {
      throw new Error(`SMB-Freigabe „${rawRoot}“ ist nicht erreichbar.`)
    }
    const ffmpeg = findFfmpegExecutable()
    if (!ffmpeg) {
      throw new Error('FFmpeg wurde nicht gefunden und wird für die Lautstärke-Analyse benötigt.')
    }
    return normalizeSmbLibrary(root, ffmpeg, {
      targetLufs: DEFAULT_TARGET_LUFS,
      skipIfTagged: true,
      onProgress
    })
  }
}
