import type { AlbumDetail, AlbumSearchResult, TrackItem } from '../../../shared/types'

const ARD_GRAPHQL_URL = 'https://api.ardaudiothek.de/graphql'

const SEARCH_QUERY = `
query JoniBoxSearch($query: String!, $limit: Int!) {
  search(query: $query, offset: 0, limit: $limit) {
    programSets {
      nodes {
        id
        title
        synopsis
        numberOfElements
        image {
          url1X1
          url
        }
        publicationService {
          title
        }
      }
    }
  }
}
`

const PROGRAM_SET_QUERY = `
query JoniBoxProgramSet($id: ID!) {
  programSet(id: $id) {
    id
    title
    synopsis
    image {
      url1X1
      url
    }
    publicationService {
      title
    }
    items(offset: 0, first: 150) {
      nodes {
        id
        title
        duration
        publishDate
        audios {
          url
          downloadUrl
          mimeType
        }
      }
    }
  }
}
`

const CURATED_QUERIES: Record<string, string> = {
  maus: 'Die Maus',
  hoerspiel: 'Kinderhörspiel',
  gutenacht: 'Ohrenbär',
  wissen: 'Kakadu'
}

function formatArdImageUrl(imageObj: unknown, width = 600): string | null {
  if (!imageObj || typeof imageObj !== 'object') return null
  const img = imageObj as { url1X1?: string; url?: string }
  const raw = String(img.url1X1 || img.url || '').trim()
  return raw ? raw.replace(/\{width\}/g, String(width)) : null
}

function pickDirectAudio(audios: unknown): { url: string; mime: string } {
  if (!Array.isArray(audios)) return { url: '', mime: '' }
  const candidates: Array<{ score: number; url: string; mime: string }> = []
  for (const item of audios) {
    if (!item || typeof item !== 'object') continue
    const obj = item as { url?: string; downloadUrl?: string; mimeType?: string }
    const mime = String(obj.mimeType || '').trim().toLowerCase()
    for (const [isDl, rawUrl] of [
      [true, String(obj.downloadUrl || '').trim()],
      [false, String(obj.url || '').trim()]
    ] as const) {
      if (!rawUrl.startsWith('http://') && !rawUrl.startsWith('https://')) continue
      let pathname = ''
      try {
        pathname = new URL(rawUrl).pathname.toLowerCase()
      } catch {
        continue
      }
      if (pathname.endsWith('.m3u8') || mime.includes('mpegurl')) continue
      const score = (isDl ? 4 : 2) + (pathname.includes('mp3') || mime.includes('mpeg') ? 2 : 0)
      candidates.push({ score, url: rawUrl, mime })
    }
  }
  if (!candidates.length) return { url: '', mime: '' }
  candidates.sort((a, b) => b.score - a.score)
  return { url: candidates[0].url, mime: candidates[0].mime }
}

export class ARDAudiothekProvider {
  canHandleUrl(url: string): boolean {
    try {
      return new URL(url.trim()).hostname.toLowerCase().includes('ardaudiothek.de')
    } catch {
      return false
    }
  }

  extractProgramSetId(itemIdOrUrl: string): string {
    const raw = String(itemIdOrUrl || '').trim()
    if (/^\d+$/.test(raw)) return raw
    const cleaned = raw.split('?')[0].replace(/\/+$/, '')
    const match = cleaned.match(/(\d{5,15})$/)
    return match ? match[1] : raw
  }

  private async postGraphql(query: string, variables: Record<string, unknown>): Promise<Record<string, unknown>> {
    const resp = await fetch(ARD_GRAPHQL_URL, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        'User-Agent': 'JoniBoxManager/2.0'
      },
      body: JSON.stringify({ query, variables }),
      signal: AbortSignal.timeout(10_000)
    })
    if (!resp.ok) throw new Error(`ARD Audiothek HTTP ${resp.status}`)
    const payload = (await resp.json()) as { data?: Record<string, unknown> }
    if (!payload || typeof payload !== 'object' || !payload.data) {
      throw new Error('Ungültige Antwort von der ARD Audiothek.')
    }
    return payload.data
  }

  async searchAlbums(query: string, limit = 20): Promise<AlbumSearchResult[]> {
    const cleanQuery = String(query || '').trim()
    if (!cleanQuery) return []

    const data = await this.postGraphql(SEARCH_QUERY, {
      query: cleanQuery,
      limit: Math.max(1, limit)
    })
    const nodes =
      ((data.search as { programSets?: { nodes?: unknown[] } })?.programSets?.nodes ?? []) as Array<
        Record<string, unknown>
      >

    const results: AlbumSearchResult[] = []
    for (const node of nodes) {
      if (!node || typeof node !== 'object') continue
      const psId = String(node.id || '').trim()
      const title = String(node.title || '').trim()
      const numElems = Number(node.numberOfElements || 0)
      if (!psId || !title || numElems <= 0) continue
      const pub = (node.publicationService as { title?: string } | undefined) ?? {}
      results.push({
        provider_id: 'ard',
        item_id: psId,
        source_url: `https://www.ardaudiothek.de/sendung/jonibox/${psId}/`,
        title,
        artist: String(pub.title || 'ARD Audiothek').trim(),
        item_type: 'series',
        year: null,
        track_count: numElems,
        cover_url: formatArdImageUrl(node.image, 300),
        audiobook_default: true,
        badge_label: 'ARD Audiothek',
        extra: {}
      })
    }
    return results
  }

  async getCuratedCollections(sectionId = 'maus'): Promise<AlbumSearchResult[]> {
    const query = CURATED_QUERIES[sectionId.trim().toLowerCase()] || 'Kinderhörspiel'
    return this.searchAlbums(query, 12)
  }

  async getAlbumDetail(itemIdOrUrl: string): Promise<AlbumDetail> {
    const psId = this.extractProgramSetId(itemIdOrUrl)
    if (!psId) throw new Error('Ungültige ARD-Audiothek-ID.')

    const data = await this.postGraphql(PROGRAM_SET_QUERY, { id: psId })
    const ps = data.programSet as Record<string, unknown> | undefined
    if (!ps || !ps.title) throw new Error('ARD-Audiothek-Reihe nicht gefunden.')

    const pub = (ps.publicationService as { title?: string } | undefined) ?? {}
    const artist = String(pub.title || 'ARD Audiothek').trim()
    const coverUrl = formatArdImageUrl(ps.image, 600)
    const nodes = ((ps.items as { nodes?: unknown[] })?.nodes ?? []) as Array<
      Record<string, unknown>
    >

    const tracks: TrackItem[] = nodes.map((item, idx) => {
      const { url, mime } = pickDirectAudio(item.audios)
      const available = Boolean(url)
      return {
        track_number: idx + 1,
        title: String(item.title || `Folge ${idx + 1}`).trim(),
        artist,
        duration_seconds: Math.max(0, Math.round(Number(item.duration || 0))),
        download_ref: url,
        is_available: available,
        availability_reason: available ? '' : 'Keine direkte Audio-Datei verfügbar',
        chapter_start_sec: null,
        chapter_end_sec: null,
        mime_hint: mime
      }
    })

    return {
      provider_id: 'ard',
      item_id: psId,
      source_url: `https://www.ardaudiothek.de/sendung/jonibox/${psId}/`,
      title: String(ps.title).trim(),
      artist,
      item_type: 'series',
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
