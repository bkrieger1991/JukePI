import type { AlbumDetail, AlbumSearchResult, TrackItem } from '../../../shared/types'

const LIBRIVOX_API_URL = 'https://librivox.org/api/feed/audiobooks/'

function formatAuthors(authors: unknown): string {
  if (!Array.isArray(authors)) return 'LibriVox'
  const names = authors
    .map((a) => {
      if (!a || typeof a !== 'object') return ''
      const obj = a as { first_name?: string; last_name?: string }
      return [obj.first_name?.trim(), obj.last_name?.trim()].filter(Boolean).join(' ')
    })
    .filter(Boolean)
  return names.join(', ') || 'LibriVox'
}

function deriveArchiveCover(urlIarchive: unknown): string | null {
  const raw = String(urlIarchive || '').trim().replace(/\/+$/, '')
  if (!raw) return null
  const id = raw.split('/').pop()?.trim()
  return id ? `https://archive.org/services/img/${id}` : null
}

export class LibriVoxProvider {
  async searchAlbums(query: string, limit = 20): Promise<AlbumSearchResult[]> {
    const cleanQuery = String(query || '').trim()
    if (!cleanQuery) return []

    const params = new URLSearchParams({
      title: `^${cleanQuery}`,
      format: 'json',
      extended: '1',
      limit: String(Math.max(20, Math.min(60, limit * 2)))
    })
    const resp = await fetch(`${LIBRIVOX_API_URL}?${params.toString()}`, {
      headers: { 'User-Agent': 'JoniBoxManager/2.0' },
      signal: AbortSignal.timeout(10_000)
    })
    if (!resp.ok) return []
    const payload = (await resp.json()) as { books?: Array<Record<string, unknown>> }
    const books = payload.books ?? []

    const germanBooks = books.filter((b) => {
      const lang = String(b.language || '').trim().toLowerCase()
      return lang === 'german' || lang === 'deutsch'
    })

    return germanBooks.slice(0, Math.max(1, limit)).map((book) => {
      const bookId = String(book.id || '').trim()
      const sections = Array.isArray(book.sections) ? book.sections : []
      const numSec = Number(book.num_sections || sections.length || 0)
      return {
        provider_id: 'librivox',
        item_id: bookId,
        source_url: String(book.url_librivox || `https://librivox.org/book/${bookId}`),
        title: String(book.title || '').trim(),
        artist: formatAuthors(book.authors),
        item_type: 'audiobook',
        year: String(book.copyright_year || '').trim() || null,
        track_count: numSec > 0 ? numSec : null,
        cover_url: deriveArchiveCover(book.url_iarchive),
        audiobook_default: true,
        badge_label: 'LibriVox',
        extra: {}
      }
    })
  }

  async getCuratedCollections(): Promise<AlbumSearchResult[]> {
    return this.searchAlbums('Märchen', 12)
  }

  async getAlbumDetail(itemIdOrUrl: string): Promise<AlbumDetail> {
    const bookId = String(itemIdOrUrl || '').trim()
    if (!bookId) throw new Error('Ungültige LibriVox-Buch-ID.')

    const params = new URLSearchParams({ id: bookId, format: 'json', extended: '1' })
    const resp = await fetch(`${LIBRIVOX_API_URL}?${params.toString()}`, {
      headers: { 'User-Agent': 'JoniBoxManager/2.0' },
      signal: AbortSignal.timeout(10_000)
    })
    if (!resp.ok) throw new Error(`LibriVox HTTP ${resp.status}`)
    const payload = (await resp.json()) as { books?: Array<Record<string, unknown>> }
    const book = payload.books?.[0]
    if (!book) throw new Error('LibriVox-Hörbuch wurde nicht gefunden.')

    const author = formatAuthors(book.authors)
    const sections = Array.isArray(book.sections) ? book.sections : []
    const tracks: TrackItem[] = sections.map((sec, idx) => {
      const s = sec as Record<string, unknown>
      const mp3Url = String(s.listen_url || '').trim()
      const available = mp3Url.startsWith('http://') || mp3Url.startsWith('https://')
      const secNum = parseInt(String(s.section_number || idx + 1), 10)
      return {
        track_number: Number.isFinite(secNum) && secNum > 0 ? secNum : idx + 1,
        title: String(s.title || `Kapitel ${idx + 1}`).trim(),
        artist: author,
        duration_seconds: Math.max(0, Math.round(Number(s.playtime || 0) || 0)),
        download_ref: mp3Url,
        is_available: available,
        availability_reason: available ? '' : 'Kein MP3-Link vorhanden',
        chapter_start_sec: null,
        chapter_end_sec: null,
        mime_hint: 'audio/mpeg'
      }
    })

    return {
      provider_id: 'librivox',
      item_id: String(book.id || bookId),
      source_url: String(book.url_librivox || `https://librivox.org/book/${bookId}`),
      title: String(book.title || '').trim(),
      artist: author,
      item_type: 'audiobook',
      year: String(book.copyright_year || '').trim() || null,
      cover_url: deriveArchiveCover(book.url_iarchive),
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
