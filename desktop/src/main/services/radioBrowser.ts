import sharp from 'sharp'
import type { RadioStationPreset, StreamCheckResult } from '../../shared/types'

const RADIO_BROWSER_ENDPOINTS = [
  'https://de1.api.radio-browser.info/json/stations/search',
  'https://all.api.radio-browser.info/json/stations/search'
]

const PLS_FILE_RE = /^File\d+\s*=\s*(.+)$/i

export const CURATED_KIDS_PRESETS: RadioStationPreset[] = [
  {
    stationuuid: 'curated-maus',
    name: 'Die Maus zum Hören (WDR MausLive)',
    stream_url: 'https://wdr-diemaus-live.icecastssl.wdr.de/wdr/diemaus/live/mp3/128/stream.mp3',
    country: 'DE',
    tags: 'WDR Kinderradio',
    codec: 'MP3',
    bitrate: 128,
    favicon: '',
    votes: 1000,
    homepage: ''
  },
  {
    stationuuid: 'curated-teddy',
    name: 'Radio TEDDY',
    stream_url: 'https://streamtdy.ir-media-tec.com/live/mp3-192/web/play.mp3',
    country: 'DE',
    tags: 'Kinderradio & Hits',
    codec: 'MP3',
    bitrate: 192,
    favicon: '',
    votes: 950,
    homepage: ''
  },
  {
    stationuuid: 'curated-toggo',
    name: 'TOGGO Radio',
    stream_url: 'https://radio.toggo.de/live/mp3-192',
    country: 'DE',
    tags: 'Musik & Wissen für Kinder',
    codec: 'MP3',
    bitrate: 192,
    favicon: '',
    votes: 900,
    homepage: ''
  },
  {
    stationuuid: 'curated-teddy-lieder',
    name: 'Radio TEDDY Kinderlieder',
    stream_url: 'https://streamtdy.ir-media-tec.com/kinderlieder/mp3-192/web/play.mp3',
    country: 'DE',
    tags: 'Lieder zum Mitsingen',
    codec: 'MP3',
    bitrate: 192,
    favicon: '',
    votes: 850,
    homepage: ''
  },
  {
    stationuuid: 'curated-mikado',
    name: 'NDR Info Spezial (Mikado)',
    stream_url: 'https://icecast.ndr.de/ndr/ndrinfospezial/live/mp3/128/stream.mp3',
    country: 'DE',
    tags: 'NDR Kinderprogramm',
    codec: 'MP3',
    bitrate: 128,
    favicon: '',
    votes: 800,
    homepage: ''
  }
]

export function isValidStreamUrl(url: string): boolean {
  try {
    const parsed = new URL(String(url || '').trim())
    return parsed.protocol === 'http:' || parsed.protocol === 'https:'
  } catch {
    return false
  }
}

export async function searchRadioBrowser(
  query: string,
  countryCode = 'DE',
  limit = 15
): Promise<RadioStationPreset[]> {
  const cleanQuery = String(query || '').trim()
  if (!cleanQuery) return CURATED_KIDS_PRESETS

  const params = new URLSearchParams({
    name: cleanQuery,
    limit: String(Math.max(1, Math.min(50, limit))),
    hidebroken: 'true',
    order: 'clickcount',
    reverse: 'true'
  })
  const cleanCountry = String(countryCode || '').trim().toUpperCase()
  if (cleanCountry) params.set('countrycode', cleanCountry)

  let lastErr: unknown = null
  for (const endpoint of RADIO_BROWSER_ENDPOINTS) {
    try {
      const resp = await fetch(`${endpoint}?${params.toString()}`, {
        headers: { 'User-Agent': 'JoniBoxManager/2.0' },
        signal: AbortSignal.timeout(6000)
      })
      if (!resp.ok) throw new Error(`HTTP ${resp.status}`)
      const payload = await resp.json()
      if (!Array.isArray(payload)) continue

      const seen = new Set<string>()
      const results: RadioStationPreset[] = []
      for (const item of payload) {
        if (!item || typeof item !== 'object') continue
        const rawUrl = String(item.url_resolved || item.url || '').trim()
        if (!isValidStreamUrl(rawUrl) || seen.has(rawUrl)) continue
        seen.add(rawUrl)
        const favicon = String(item.favicon || '').trim()
        results.push({
          stationuuid: String(item.stationuuid || rawUrl),
          name: String(item.name || '').trim() || 'Webradio',
          stream_url: rawUrl,
          country: String(item.countrycode || cleanCountry || '').trim(),
          tags: String(item.tags || '').trim(),
          codec: String(item.codec || '').trim().toUpperCase(),
          bitrate: Math.max(0, Number(item.bitrate || 0) || 0),
          favicon: isValidStreamUrl(favicon) ? favicon : '',
          votes: Math.max(0, Number(item.votes || 0) || 0),
          homepage: String(item.homepage || '').trim()
        })
      }
      return results
    } catch (err) {
      lastErr = err
    }
  }
  throw new Error(
    `Sendersuche fehlgeschlagen: ${lastErr instanceof Error ? lastErr.message : String(lastErr)}`
  )
}

export function resolvePlaylistUrl(baseUrl: string, body: string): string | null {
  if (!body) return null
  for (const rawLine of body.split(/\r?\n/)) {
    const line = rawLine.trim()
    if (!line || line.startsWith('#') || line.startsWith('[')) continue
    const plsMatch = PLS_FILE_RE.exec(line)
    const candidate = plsMatch ? plsMatch[1].trim() : line
    if (candidate.startsWith('http://') || candidate.startsWith('https://')) {
      return candidate
    }
    if (candidate.includes('/') && !candidate.includes('=')) {
      try {
        const joined = new URL(candidate, baseUrl).toString()
        if (isValidStreamUrl(joined)) return joined
      } catch {
        // ignore
      }
    }
  }
  return null
}

export async function testRadioStream(rawUrl: string): Promise<StreamCheckResult> {
  const url = String(rawUrl || '').trim()
  if (!isValidStreamUrl(url)) {
    return {
      ok: false,
      resolved_url: url,
      content_type: '',
      status_code: null,
      error_message: 'Bitte eine gültige http:// oder https:// Stream-URL angeben.'
    }
  }

  try {
    const resp = await fetch(url, {
      method: 'GET',
      headers: { 'User-Agent': 'JoniBoxManager/2.0', 'Icy-MetaData': '1' },
      signal: AbortSignal.timeout(7000)
    })
    const contentType = (resp.headers.get('content-type') || '').split(';')[0].trim().toLowerCase()
    const resolvedUrl = resp.url || url

    if (!resp.ok) {
      await resp.body?.cancel().catch(() => {})
      return {
        ok: false,
        resolved_url: resolvedUrl,
        content_type: contentType,
        status_code: resp.status,
        error_message: `Server antwortete mit HTTP ${resp.status}.`
      }
    }

    if (
      contentType.includes('mpegurl') ||
      contentType.includes('scpls') ||
      resolvedUrl.toLowerCase().endsWith('.m3u') ||
      resolvedUrl.toLowerCase().endsWith('.pls')
    ) {
      const text = await resp.text()
      const nested = resolvePlaylistUrl(resolvedUrl, text)
      if (nested && nested !== url) {
        return testRadioStream(nested)
      }
    } else {
      await resp.body?.cancel().catch(() => {})
    }

    return {
      ok: true,
      resolved_url: resolvedUrl,
      content_type: contentType || 'audio/mpeg',
      status_code: resp.status,
      error_message: ''
    }
  } catch (err) {
    return {
      ok: false,
      resolved_url: url,
      content_type: '',
      status_code: null,
      error_message: err instanceof Error ? err.message : String(err)
    }
  }
}

export async function generateRadioFallbackCover(
  titel = 'Webradio',
  interpret = '',
  size = 600
): Promise<Buffer> {
  const safeTitle = (titel || 'Webradio').slice(0, 28).replace(/[<>&"]/g, '')
  const safeSub = (interpret || 'Live Stream').slice(0, 32).replace(/[<>&"]/g, '')
  const svg = `
  <svg width="${size}" height="${size}" viewBox="0 0 ${size} ${size}" xmlns="http://www.w3.org/2000/svg">
    <rect width="100%" height="100%" fill="#1B202B"/>
    <rect x="44" y="44" width="${size - 88}" height="${size - 88}" rx="44" fill="#232A38" stroke="#38BDF8" stroke-width="6"/>
    <circle cx="${size / 2}" cy="${size * 0.42}" r="${size * 0.14}" fill="#38BDF8" fill-opacity="0.2" stroke="#38BDF8" stroke-width="6"/>
    <circle cx="${size / 2}" cy="${size * 0.42}" r="${size * 0.05}" fill="#38BDF8"/>
    <text x="50%" y="${size * 0.70}" font-family="Segoe UI, Arial, sans-serif" font-size="34" font-weight="bold" fill="#F1F5F9" text-anchor="middle">${safeTitle}</text>
    <text x="50%" y="${size * 0.78}" font-family="Segoe UI, Arial, sans-serif" font-size="22" fill="#94A3B8" text-anchor="middle">${safeSub}</text>
  </svg>`
  return sharp(Buffer.from(svg)).jpeg({ quality: 90 }).toBuffer()
}
