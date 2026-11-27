import { XMLParser } from 'fast-xml-parser'
import type { AlbumDetail, AlbumSearchResult, TrackItem } from '../../../shared/types'

const ITUNES_SEARCH_URL = 'https://itunes.apple.com/search'

export function parseItunesDuration(raw: unknown): number {
  const text = String(raw ?? '').trim()
  if (!text) return 0
  if (/^\d+$/.test(text)) return parseInt(text, 10)
  const parts = text.split(':').map((p) => Number(p))
  if (parts.some((n) => !Number.isFinite(n))) return 0
  if (parts.length === 2) return Math.max(0, Math.round(parts[0] * 60 + parts[1]))
  if (parts.length === 3) return Math.max(0, Math.round(parts[0] * 3600 + parts[1] * 60 + parts[2]))
  return 0
}

export class PodcastProvider {
  canHandleUrl(url: string): boolean {
    const clean = String(url || '').trim().toLowerCase()
    if (!clean.startsWith('http://') && !clean.startsWith('https://')) return false
    try {
      const p = new URL(clean).pathname
      return p.endsWith('.rss') || p.endsWith('.xml') || p.includes('/feed')
    } catch {
      return false
    }
  }

  async searchAlbums(query: string, limit = 20): Promise<AlbumSearchResult[]> {
    const cleanQuery = String(query || '').trim()
    if (!cleanQuery) return []

    const params = new URLSearchParams({
      media: 'podcast',
      entity: 'podcast',
      country: 'DE',
      term: cleanQuery,
      limit: String(Math.max(1, Math.min(50, limit)))
    })
    const resp = await fetch(`${ITUNES_SEARCH_URL}?${params.toString()}`, {
      headers: { 'User-Agent': 'JoniBoxManager/2.0' },
      signal: AbortSignal.timeout(8000)
    })
    if (!resp.ok) throw new Error(`Podcast-Suche HTTP ${resp.status}`)
    const payload = (await resp.json()) as { results?: Array<Record<string, unknown>> }

    const results: AlbumSearchResult[] = []
    for (const item of payload.results ?? []) {
      const feedUrl = String(item.feedUrl || '').trim()
      const title = String(item.collectionName || item.trackName || '').trim()
      if (!feedUrl || !title) continue
      const trackCount = Number(item.trackCount)
      results.push({
        provider_id: 'podcast',
        item_id: feedUrl,
        source_url: feedUrl,
        title,
        artist: String(item.artistName || 'Podcast').trim(),
        item_type: 'podcast',
        year: null,
        track_count: Number.isFinite(trackCount) ? trackCount : null,
        cover_url: String(item.artworkUrl600 || item.artworkUrl100 || '').trim() || null,
        audiobook_default: true,
        badge_label: 'Podcast',
        extra: {}
      })
    }
    return results
  }

  async getAlbumDetail(itemIdOrUrl: string): Promise<AlbumDetail> {
    const feedUrl = String(itemIdOrUrl || '').trim()
    if (!feedUrl.startsWith('http://') && !feedUrl.startsWith('https://')) {
      throw new Error('Bitte eine gültige Podcast-RSS-URL angeben.')
    }

    const resp = await fetch(feedUrl, {
      headers: { 'User-Agent': 'JoniBoxManager/2.0' },
      signal: AbortSignal.timeout(12_000)
    })
    if (!resp.ok) throw new Error(`Podcast-Feed HTTP ${resp.status}`)
    const xml = await resp.text()

    const parser = new XMLParser({
      ignoreAttributes: false,
      attributeNamePrefix: '@_'
    })
    const parsed = parser.parse(xml) as {
      rss?: { channel?: Record<string, unknown> }
    }
    const channel = parsed?.rss?.channel
    if (!channel) throw new Error('Ungültiger Podcast-RSS-Feed (kein <channel>-Element).')

    const showTitle = String(channel.title || '').trim() || 'Podcast'
    const showAuthor = String(channel['itunes:author'] || channel.author || 'Podcast').trim()

    let coverUrl: string | null = null
    const itunesImg = channel['itunes:image'] as { '@_href'?: string } | undefined
    if (itunesImg?.['@_href']) coverUrl = itunesImg['@_href'].trim()
    if (!coverUrl) {
      const img = channel.image as { url?: string } | undefined
      if (img?.url) coverUrl = String(img.url).trim()
    }

    const rawItems = Array.isArray(channel.item)
      ? channel.item
      : channel.item
        ? [channel.item]
        : []

    const tracks: TrackItem[] = []
    for (const entry of rawItems) {
      if (!entry || typeof entry !== 'object') continue
      const itemObj = entry as Record<string, unknown>
      const enc = itemObj.enclosure as { '@_url'?: string; '@_type'?: string } | undefined
      const encUrl = String(enc?.['@_url'] || '').trim()
      if (!encUrl.startsWith('http://') && !encUrl.startsWith('https://')) continue
      const encType = String(enc?.['@_type'] || '').trim().toLowerCase()
      if (encType && !encType.startsWith('audio/') && !encType.includes('mp3') && !encType.includes('mp4')) {
        continue
      }
      tracks.push({
        track_number: tracks.length + 1,
        title: String(itemObj.title || `Folge ${tracks.length + 1}`).trim(),
        artist: String(itemObj['itunes:author'] || showAuthor).trim(),
        duration_seconds: parseItunesDuration(itemObj['itunes:duration']),
        download_ref: encUrl,
        is_available: true,
        availability_reason: '',
        chapter_start_sec: null,
        chapter_end_sec: null,
        mime_hint: encType
      })
      if (tracks.length >= 150) break
    }

    if (!tracks.length) {
      throw new Error('Im Podcast-Feed wurden keine Audio-Episoden gefunden.')
    }

    return {
      provider_id: 'podcast',
      item_id: feedUrl,
      source_url: feedUrl,
      title: showTitle,
      artist: showAuthor,
      item_type: 'podcast',
      year: null,
      cover_url: coverUrl,
      cover_data_url: null,
      tracks,
      audiobook_default: true,
      supports_chapter_split: false,
      chapter_split_enabled: true,
      master_source_ref: '',
      tag_id: ''
    }
  }
}
