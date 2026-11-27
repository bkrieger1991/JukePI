import { Innertube, Log } from 'youtubei.js'
import type {
  AlbumDetail,
  AlbumSearchResult,
  ArtistSearchResult,
  TrackItem
} from '../../../shared/types'

let ytClientPromise: Promise<Innertube> | null = null

try {
  Log.setLevel(Log.Level.ERROR)
} catch {
  // ignore
}

async function getClient(): Promise<Innertube> {
  if (!ytClientPromise) {
    ytClientPromise = Innertube.create({ lang: 'en', location: 'DE' }).catch((err) => {
      ytClientPromise = null
      throw err
    })
  }
  return ytClientPromise
}

function upgradeThumbUrl(thumbnails: unknown, size = 600): string | null {
  if (!Array.isArray(thumbnails) || thumbnails.length === 0) return null
  const valid = thumbnails.filter(
    (t): t is { url: string; width?: number } =>
      Boolean(t && typeof t === 'object' && typeof (t as { url?: unknown }).url === 'string')
  )
  if (!valid.length) return null
  valid.sort((a, b) => Number(b.width || 0) - Number(a.width || 0))
  return valid[0].url.replace(/=w\d+-h\d+[^=&]*/g, `=w${size}-h${size}-l90-rj`)
}

function textOf(val: unknown): string {
  if (!val) return ''
  if (typeof val === 'string') return val.trim()
  if (typeof val === 'object' && val !== null && 'toString' in val) {
    const s = String(val).trim()
    return s === '[object Object]' ? '' : s
  }
  return ''
}

function joinArtists(artists: unknown, fallback = ''): string {
  if (typeof artists === 'string') return artists.trim() || fallback
  if (Array.isArray(artists)) {
    const names = artists
      .map((a) => (a && typeof a === 'object' ? textOf((a as { name?: unknown }).name) : ''))
      .filter(Boolean)
    if (names.length) return names.join(', ')
  }
  return fallback
}

function extractBrowseId(item: Record<string, unknown>): string {
  const direct = textOf(item.id)
  if (direct) return direct
  const ep = item.endpoint as { payload?: { browseId?: unknown; playlistId?: unknown } } | undefined
  return textOf(ep?.payload?.browseId) || textOf(ep?.payload?.playlistId)
}

function parseFlexMeta(item: Record<string, unknown>): {
  artist: string
  year: string | null
  itemType: 'album' | 'single'
} {
  let artist = joinArtists(item.artists) || joinArtists(item.authors) || textOf((item.author as { name?: unknown })?.name)
  let year = textOf(item.year) || null
  let itemType: 'album' | 'single' = 'album'

  const flexCols = Array.isArray(item.flex_columns) ? item.flex_columns : []
  const subCol = flexCols[1] as
    | { title?: { text?: string; runs?: Array<{ text?: string; endpoint?: { payload?: { browseId?: string } } }> } }
    | undefined
  const runs = subCol?.title?.runs ?? []
  const parts = runs.map((r) => textOf(r.text)).filter((s) => s && s !== '•')

  for (const run of runs) {
    const t = textOf(run.text)
    if (!t || t === '•') continue
    if (/^(single|ep)$/i.test(t)) itemType = 'single'
    if (!year && /^\d{4}$/.test(t)) year = t
    if (!artist && run.endpoint?.payload?.browseId) artist = t
  }

  if (!artist && parts.length > 0) {
    const candidate = parts.find(
      (p) => !/^(album|single|ep|show|song|video|playlist|\d{4})$/i.test(p)
    )
    if (candidate) artist = candidate
  }

  return { artist: artist || 'Unbekannter Künstler', year, itemType }
}

function parseDurationSec(raw: unknown): number {
  if (typeof raw === 'number' && Number.isFinite(raw)) return Math.max(0, Math.round(raw))
  if (raw && typeof raw === 'object') {
    const obj = raw as { seconds?: unknown; text?: unknown }
    if (typeof obj.seconds === 'number' && Number.isFinite(obj.seconds)) {
      return Math.max(0, Math.round(obj.seconds))
    }
    if (typeof obj.text === 'string') return parseDurationSec(obj.text)
  }
  if (typeof raw === 'string') {
    const parts = raw
      .trim()
      .split(':')
      .map((p) => Number(p))
      .filter((n) => Number.isFinite(n))
    if (parts.length === 2) return parts[0] * 60 + parts[1]
    if (parts.length === 3) return parts[0] * 3600 + parts[1] * 60 + parts[2]
  }
  return 0
}

export class YTMusicProvider {
  canHandleUrl(url: string): boolean {
    try {
      const host = new URL(url.trim()).hostname.toLowerCase()
      return host === 'music.youtube.com' || host === 'www.music.youtube.com'
    } catch {
      return false
    }
  }

  extractIdFromUrl(itemIdOrUrl: string): { kind: 'album' | 'playlist'; id: string } {
    const raw = String(itemIdOrUrl || '').trim()
    if (!raw.includes('://')) {
      if (raw.startsWith('MPREb_')) return { kind: 'album', id: raw }
      return { kind: 'playlist', id: raw.replace(/^VL/, '') }
    }
    const parsed = new URL(raw)
    const listId = parsed.searchParams.get('list')?.trim() || ''
    const parts = parsed.pathname.split('/').filter(Boolean)
    if (parts.length >= 2 && parts[0].toLowerCase() === 'browse') {
      const bid = parts[1].trim()
      if (bid.startsWith('MPREb_')) return { kind: 'album', id: bid }
      return { kind: 'playlist', id: bid.replace(/^VL/, '') }
    }
    if (listId) return { kind: 'playlist', id: listId }
    return { kind: raw.startsWith('MPREb_') ? 'album' : 'playlist', id: raw }
  }

  private mapAlbumItem(item: Record<string, unknown>, defaultArtist = ''): AlbumSearchResult | null {
    const browseId = extractBrowseId(item)
    const title = textOf(item.title)
    if (!browseId || !title) return null
    const meta = parseFlexMeta(item)
    const artist = meta.artist === 'Unbekannter Künstler' && defaultArtist ? defaultArtist : meta.artist
    const thumbs = (item.thumbnails || (item.thumbnail as { contents?: unknown })?.contents) as unknown
    return {
      provider_id: 'ytmusic',
      item_id: browseId,
      source_url: `https://music.youtube.com/browse/${browseId}`,
      title,
      artist,
      item_type: meta.itemType,
      year: meta.year,
      track_count: null,
      cover_url: upgradeThumbUrl(thumbs, 300),
      audiobook_default: false,
      badge_label: meta.itemType === 'single' ? 'YT Music • Single/EP' : 'YT Music',
      extra: {}
    }
  }

  async searchAlbums(
    query: string,
    limit = 20,
    searchType: 'album' | 'artist' | 'playlist' = 'album'
  ): Promise<{ albums: AlbumSearchResult[]; artists: ArtistSearchResult[] }> {
    const cleanQuery = String(query || '').trim()
    if (!cleanQuery) return { albums: [], artists: [] }

    const yt = await getClient()
    const albums: AlbumSearchResult[] = []
    const artists: ArtistSearchResult[] = []

    if (searchType === 'artist') {
      const res = await yt.music.search(cleanQuery, { type: 'artist' })
      const rawArtists = (res.artists?.contents ?? []) as unknown as Array<Record<string, unknown>>
      for (const item of rawArtists.slice(0, Math.min(15, limit))) {
        const id = extractBrowseId(item)
        const name = textOf(item.name) || textOf(item.title)
        if (!id || !name) continue
        const thumbs = (item.thumbnails || (item.thumbnail as { contents?: unknown })?.contents) as unknown
        artists.push({
          provider_id: 'ytmusic',
          artist_id: id,
          name,
          subtitle: textOf(item.subtitle) || 'Künstler',
          thumbnail_url: upgradeThumbUrl(thumbs, 180)
        })
      }
      return { albums: [], artists }
    }

    if (searchType === 'playlist') {
      const res = await yt.music.search(cleanQuery, { type: 'playlist' })
      const rawPlaylists = (res.playlists?.contents ?? []) as unknown as Array<Record<string, unknown>>
      for (const item of rawPlaylists.slice(0, limit)) {
        const bid = extractBrowseId(item)
        const title = textOf(item.title)
        if (!bid || !title) continue
        const cleanPid = bid.replace(/^VL/, '')
        const thumbs = (item.thumbnails || (item.thumbnail as { contents?: unknown })?.contents) as unknown
        const author =
          textOf((item.author as { name?: unknown })?.name) ||
          joinArtists(item.authors) ||
          'Community Playlist'
        const rawCount = textOf(item.item_count)
        const countNum = rawCount ? parseInt(rawCount.split(/\s+/)[0], 10) : NaN
        albums.push({
          provider_id: 'ytmusic',
          item_id: cleanPid,
          source_url: `https://music.youtube.com/playlist?list=${cleanPid}`,
          title,
          artist: author,
          item_type: 'playlist',
          year: null,
          track_count: Number.isFinite(countNum) ? countNum : null,
          cover_url: upgradeThumbUrl(thumbs, 300),
          audiobook_default: false,
          badge_label: 'YT Music • Playlist',
          extra: {}
        })
      }
      return { albums, artists: [] }
    }

    const res = await yt.music.search(cleanQuery, { type: 'album' })
    const rawAlbums = (res.albums?.contents ?? []) as unknown as Array<Record<string, unknown>>
    const seen = new Set<string>()
    for (const item of rawAlbums.slice(0, limit)) {
      const mapped = this.mapAlbumItem(item)
      if (mapped && !seen.has(mapped.item_id)) {
        seen.add(mapped.item_id)
        albums.push(mapped)
      }
    }

    try {
      const artRes = await yt.music.search(cleanQuery, { type: 'artist' })
      const rawArtists = (artRes.artists?.contents ?? []) as unknown as Array<Record<string, unknown>>
      for (const item of rawArtists.slice(0, 3)) {
        const id = extractBrowseId(item)
        const name = textOf(item.name) || textOf(item.title)
        if (!id || !name) continue
        const thumbs = (item.thumbnails || (item.thumbnail as { contents?: unknown })?.contents) as unknown
        artists.push({
          provider_id: 'ytmusic',
          artist_id: id,
          name,
          subtitle: 'Künstler-Diskografie',
          thumbnail_url: upgradeThumbUrl(thumbs, 180)
        })
      }
    } catch {
      // optional artist lookup
    }

    return { albums, artists }
  }

  async getArtistAlbums(artistId: string, includeSingles = false): Promise<AlbumSearchResult[]> {
    const cleanId = String(artistId || '').trim()
    if (!cleanId) return []

    const yt = await getClient()
    const artist = await yt.music.getArtist(cleanId)
    const artistName = textOf((artist.header as { title?: unknown })?.title) || ''
    const results: AlbumSearchResult[] = []
    const seen = new Set<string>()

    const sections = (artist.sections ?? []) as unknown as Array<{
      header?: { title?: unknown; more_content?: { endpoint?: unknown } }
      contents?: Array<Record<string, unknown>>
    }>

    for (const sec of sections) {
      const headerTitle = textOf(sec.header?.title).toLowerCase()
      const isAlbumSec =
        headerTitle.includes('album') || headerTitle.includes('audiobook') || headerTitle.includes('show')
      const isSingleSec = headerTitle.includes('single') || headerTitle.includes('ep')
      if (!isAlbumSec && !(includeSingles && isSingleSec)) continue

      let items = sec.contents ?? []
      const artistAny = artist as unknown as {
        getAllAlbums?: () => Promise<{ contents?: Array<Record<string, unknown>> }>
      }
      if (sec.header?.more_content?.endpoint && typeof artistAny.getAllAlbums === 'function' && isAlbumSec) {
        try {
          const full = await artistAny.getAllAlbums()
          if (full?.contents?.length) items = full.contents
        } catch {
          // fallback to inline carousel items
        }
      }

      for (const rawItem of items) {
        const mapped = this.mapAlbumItem(rawItem, artistName)
        if (!mapped || seen.has(mapped.item_id)) continue
        if (isSingleSec) {
          mapped.item_type = 'single'
          mapped.badge_label = 'YT Music • Single/EP'
        }
        seen.add(mapped.item_id)
        results.push(mapped)
      }
    }
    return results
  }

  async getAlbumDetail(itemIdOrUrl: string): Promise<AlbumDetail> {
    const { kind, id } = this.extractIdFromUrl(itemIdOrUrl)
    if (!id) throw new Error('Ungültige YouTube-Music-Album- oder Playlist-ID.')

    const yt = await getClient()

    if (kind === 'album') {
      const data = await yt.music.getAlbum(id)
      const header = data.header as unknown as Record<string, unknown> | undefined
      const title = textOf(header?.title)
      if (!title) throw new Error('Keine Album-Metadaten auf YouTube Music gefunden.')

      const subtitleRuns = ((header?.subtitle as { runs?: Array<{ text?: string; endpoint?: unknown }> })?.runs ?? [])
      const strapline = textOf(header?.strapline_text_one)
      const artist =
        strapline ||
        subtitleRuns
          .map((r) => textOf(r.text))
          .find((t) => t && t !== '•' && !/^(album|single|ep|show|\d{4})$/i.test(t)) ||
        'Unbekannter Künstler'
      const year =
        subtitleRuns.map((r) => textOf(r.text)).find((t) => /^\d{4}$/.test(t)) || null
      const thumbs = (header?.thumbnail as { contents?: unknown })?.contents
      const coverUrl = upgradeThumbUrl(thumbs, 600)

      const contents = (data.contents ?? []) as unknown as Array<Record<string, unknown>>
      const tracks: TrackItem[] = contents.map((trk, i) => {
        const vid = textOf(trk.id)
        const trackTitle = textOf(trk.title) || `Titel ${i + 1}`
        const trackArtist =
          joinArtists(trk.artists) || joinArtists(trk.authors) || artist
        const available = Boolean(vid)
        return {
          track_number: i + 1,
          title: trackTitle,
          artist: trackArtist,
          duration_seconds: parseDurationSec(trk.duration),
          download_ref: vid,
          is_available: available,
          availability_reason: available ? '' : 'Auf YouTube Music nicht verfügbar',
          chapter_start_sec: null,
          chapter_end_sec: null,
          mime_hint: ''
        }
      })

      return {
        provider_id: 'ytmusic',
        item_id: id,
        source_url: `https://music.youtube.com/browse/${id}`,
        title,
        artist,
        item_type: 'album',
        year,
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

    const pl = await yt.music.getPlaylist(id)
    const header = pl.header as unknown as Record<string, unknown> | undefined
    const title = textOf(header?.title)
    if (!title) throw new Error('Keine Playlist-Metadaten auf YouTube Music gefunden.')

    const playlistArtist =
      textOf((header?.author as { name?: unknown })?.name) || 'YouTube Music Playlist'
    const thumbs = (header?.thumbnail as { contents?: unknown })?.contents
    const coverUrl = upgradeThumbUrl(thumbs, 600)
    const items = (pl.items ?? pl.contents ?? []) as unknown as Array<Record<string, unknown>>

    const tracks: TrackItem[] = items.map((trk, i) => {
      const vid = textOf(trk.id)
      const trackTitle = textOf(trk.title) || `Titel ${i + 1}`
      const flexArtist = textOf(
        ((trk.flex_columns as Array<{ title?: unknown }> | undefined)?.[1])?.title
      )
      const trackArtist = joinArtists(trk.artists) || flexArtist || playlistArtist
      const available = Boolean(vid)
      return {
        track_number: i + 1,
        title: trackTitle,
        artist: trackArtist,
        duration_seconds: parseDurationSec(trk.duration),
        download_ref: vid,
        is_available: available,
        availability_reason: available ? '' : 'Auf YouTube Music nicht verfügbar',
        chapter_start_sec: null,
        chapter_end_sec: null,
        mime_hint: ''
      }
    })

    return {
      provider_id: 'ytmusic',
      item_id: id,
      source_url: `https://music.youtube.com/playlist?list=${id}`,
      title,
      artist: playlistArtist,
      item_type: 'playlist',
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
}
