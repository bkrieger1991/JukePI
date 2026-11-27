import { execFile } from 'child_process'
import { promisify } from 'util'
import type { AlbumDetail, TrackItem } from '../../../shared/types'
import { findYtdlpExecutable } from '../binaries'
import type { ARDAudiothekProvider } from './ard'
import type { PodcastProvider } from './podcast'
import type { YTMusicProvider } from './ytmusic'

const execFileAsync = promisify(execFile)

async function extractWithYtdlp(url: string): Promise<Record<string, unknown>> {
  const ytdlpExe = findYtdlpExecutable()
  if (!ytdlpExe) {
    throw new Error('yt-dlp.exe wurde nicht gefunden.')
  }
  const { stdout } = await execFileAsync(
    ytdlpExe,
    ['--dump-single-json', '--no-warnings', '--flat-playlist', '--skip-download', url],
    { windowsHide: true, timeout: 45_000, maxBuffer: 16 * 1024 * 1024 }
  )
  const parsed = JSON.parse(stdout)
  if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
    throw new Error('Die eingegebene URL konnte nicht ausgewertet werden.')
  }
  return parsed as Record<string, unknown>
}

export class UniversalLinkProvider {
  constructor(
    private ytmusic: YTMusicProvider,
    private ard: ARDAudiothekProvider,
    private podcast: PodcastProvider
  ) {}

  private detectSource(url: string): string {
    try {
      const host = new URL(url).hostname.toLowerCase()
      if (host.includes('bandcamp.com')) return 'bandcamp'
      if (host.includes('soundcloud.com')) return 'soundcloud'
    } catch {
      // ignore
    }
    return 'youtube'
  }

  async getAlbumDetail(rawUrl: string): Promise<AlbumDetail> {
    const url = String(rawUrl || '').trim()
    if (!url.startsWith('http://') && !url.startsWith('https://')) {
      throw new Error(
        'Bitte eine gültige URL eingeben (z. B. YouTube, Bandcamp, SoundCloud, ARD oder Podcast-RSS).'
      )
    }

    if (this.ytmusic.canHandleUrl(url)) return this.ytmusic.getAlbumDetail(url)
    if (this.ard.canHandleUrl(url)) return this.ard.getAlbumDetail(url)
    if (this.podcast.canHandleUrl(url)) return this.podcast.getAlbumDetail(url)

    const info = await extractWithYtdlp(url)
    const sourceId = this.detectSource(url)
    const title = String(info.title || 'Link-Import').trim()
    const artist = String(
      info.artist || info.uploader || info.channel || 'Unbekannter Künstler'
    ).trim()
    const coverUrl = String(info.thumbnail || '').trim() || null

    if (Array.isArray(info.entries) && info.entries.length > 0) {
      const tracks: TrackItem[] = info.entries
        .filter((e): e is Record<string, unknown> => Boolean(e && typeof e === 'object'))
        .map((entry, idx) => {
          let entryUrl = String(entry.webpage_url || entry.url || entry.id || '').trim()
          if (entryUrl && !entryUrl.includes('://') && sourceId === 'youtube') {
            entryUrl = `https://www.youtube.com/watch?v=${entryUrl}`
          }
          const avail = Boolean(entryUrl)
          return {
            track_number: idx + 1,
            title: String(entry.title || `Titel ${idx + 1}`).trim(),
            artist: String(entry.artist || entry.uploader || artist).trim(),
            duration_seconds: Math.max(0, Math.round(Number(entry.duration || 0) || 0)),
            download_ref: entryUrl,
            is_available: avail,
            availability_reason: avail ? '' : 'Keine gültige Track-URL',
            chapter_start_sec: null,
            chapter_end_sec: null,
            mime_hint: ''
          }
        })
      if (!tracks.length) {
        throw new Error('Die verlinkte Playlist enthält keine abrufbaren Titel.')
      }
      return {
        provider_id: sourceId,
        item_id: String(info.id || url),
        source_url: url,
        title,
        artist,
        item_type: sourceId === 'youtube' ? 'playlist' : 'album',
        year: null,
        cover_url: coverUrl,
        cover_data_url: null,
        tracks,
        audiobook_default: false,
        supports_chapter_split: false,
        chapter_split_enabled: true,
        master_source_ref: '',
        tag_id: ''
      }
    }

    const webpageUrl = String(info.webpage_url || url).trim()
    if (Array.isArray(info.chapters) && info.chapters.length >= 2) {
      const chapterTracks: TrackItem[] = info.chapters
        .filter((c): c is Record<string, unknown> => Boolean(c && typeof c === 'object'))
        .map((ch, idx) => {
          const startSec = Number(ch.start_time || 0) || 0
          const endVal = ch.end_time !== undefined && ch.end_time !== null ? Number(ch.end_time) : null
          const dur = endVal !== null ? Math.max(0, Math.round(endVal - startSec)) : 0
          return {
            track_number: idx + 1,
            title: String(ch.title || `Kapitel ${idx + 1}`).trim(),
            artist,
            duration_seconds: dur,
            download_ref: webpageUrl,
            is_available: true,
            availability_reason: '',
            chapter_start_sec: startSec,
            chapter_end_sec: endVal,
            mime_hint: ''
          }
        })
      if (chapterTracks.length > 0) {
        return {
          provider_id: sourceId,
          item_id: String(info.id || url),
          source_url: webpageUrl,
          title,
          artist,
          item_type: 'audiobook',
          year: null,
          cover_url: coverUrl,
          cover_data_url: null,
          tracks: chapterTracks,
          audiobook_default: true,
          supports_chapter_split: true,
          chapter_split_enabled: true,
          master_source_ref: webpageUrl,
          tag_id: ''
        }
      }
    }

    const duration = Math.max(0, Math.round(Number(info.duration || 0) || 0))
    return {
      provider_id: sourceId,
      item_id: String(info.id || url),
      source_url: webpageUrl,
      title,
      artist,
      item_type: duration >= 1200 ? 'audiobook' : 'album',
      year: null,
      cover_url: coverUrl,
      cover_data_url: null,
      tracks: [
        {
          track_number: 1,
          title,
          artist,
          duration_seconds: duration,
          download_ref: webpageUrl,
          is_available: true,
          availability_reason: '',
          chapter_start_sec: null,
          chapter_end_sec: null,
          mime_hint: ''
        }
      ],
      audiobook_default: duration >= 1200,
      supports_chapter_split: false,
      chapter_split_enabled: true,
      master_source_ref: '',
      tag_id: ''
    }
  }
}
