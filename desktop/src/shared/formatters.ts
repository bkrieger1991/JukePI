import type { WifiTelemetry } from './types'

export function formatScreenModeDe(
  screenMode: string,
  isPlaying = false,
  isSleeping = false,
  isLive = false,
  radioState: string | null = null
): string {
  const mode = String(screenMode || 'idle').trim().toLowerCase()
  if (mode === 'playing') {
    if (isLive) {
      if (radioState === 'error') return '⚠️ Webradio-Verbindung fehlgeschlagen'
      if (radioState === 'connecting' || radioState === 'buffering') {
        return '◌ Webradio verbindet …'
      }
      return isPlaying ? '🔴 LIVE – Webradio aktiv' : '❚❚ Webradio pausiert'
    }
    return isPlaying ? '▶ Wiedergabe aktiv' : '❚❚ Wiedergabe pausiert'
  }
  if (mode === 'tag_removed_grace') return '⏳ Pausiert (Kachel entfernt – Wartezeit)'
  if (mode === 'idle') {
    return isSleeping ? '🌙 Ruhebildschirm (Display aus)' : '🟢 Bereit (Ruhebildschirm)'
  }
  if (mode === 'bedtime') return '🛌 Schlafenszeit (Gesperrt)'
  if (mode === 'unknown_tag') return '❓ Unbekannte Kachel erkannt'
  if (mode === 'error') return '⚠️ Fehler auf der JoniBox'
  return `ℹ️ Status: ${screenMode}`
}

export function formatDurationMmss(seconds: number): string {
  const total = Math.max(0, Math.round(Number(seconds || 0)))
  const hours = Math.floor(total / 3600)
  const minutes = Math.floor((total % 3600) / 60)
  const secs = total % 60
  const pad = (n: number): string => String(n).padStart(2, '0')
  if (hours > 0) {
    return `${pad(hours)}:${pad(minutes)}:${pad(secs)}`
  }
  return `${pad(minutes)}:${pad(secs)}`
}

export function formatUptimeDe(uptimeSeconds: number): string {
  const total = Math.max(0, Math.floor(Number(uptimeSeconds || 0)))
  const days = Math.floor(total / 86400)
  const hours = Math.floor((total % 86400) / 3600)
  const minutes = Math.floor((total % 3600) / 60)
  const secs = total % 60
  if (days > 0) return `${days} T. ${hours} Std.`
  if (hours > 0) return `${hours} Std. ${minutes} Min.`
  if (minutes > 0) return `${minutes} Min. ${secs} Sek.`
  return `${secs} Sek.`
}

export function formatIdleTimeoutDe(seconds: number): string {
  const total = Math.max(10, Math.floor(Number(seconds || 300)))
  if (total % 60 === 0) return `${total / 60} Min. (${total} Sek.)`
  if (total > 60) {
    const mins = Math.floor(total / 60)
    const secs = total % 60
    return `${mins} Min. ${secs} Sek.`
  }
  return `${total} Sek.`
}

export function formatWifiSummaryDe(wifi: WifiTelemetry): string {
  if (!wifi.connected) {
    return `Nicht verbunden (${wifi.ip_address || 'keine IP'})`
  }
  const parts: string[] = []
  if (wifi.ssid) parts.push(wifi.ssid)
  if (wifi.signal_percent !== null && wifi.signal_percent !== undefined) {
    parts.push(`${wifi.signal_percent}%`)
  } else if (wifi.signal_dbm !== null && wifi.signal_dbm !== undefined) {
    parts.push(`${wifi.signal_dbm} dBm`)
  }
  if (wifi.ip_address) parts.push(wifi.ip_address)
  return parts.length > 0 ? parts.join(' • ') : 'Verbunden'
}

export function formatLastPlayedDe(isoStr: string | null | undefined): string {
  if (!isoStr) return 'Noch nie'
  const date = new Date(isoStr)
  if (Number.isNaN(date.getTime())) return isoStr
  const pad = (n: number): string => String(n).padStart(2, '0')
  return `${pad(date.getDate())}.${pad(date.getMonth() + 1)}.${date.getFullYear()} ${pad(date.getHours())}:${pad(date.getMinutes())}`
}

export function formatListenTimeDe(seconds: number): string {
  const total = Math.max(0, Math.round(Number(seconds || 0)))
  if (total === 0) return '0 Sek.'
  return formatUptimeDe(total)
}
