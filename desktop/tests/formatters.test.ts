import { describe, expect, it } from 'vitest'
import {
  formatDurationMmss,
  formatIdleTimeoutDe,
  formatScreenModeDe,
  formatUptimeDe,
  formatWifiSummaryDe
} from '../src/shared/formatters'

describe('formatters', () => {
  it('formats durations as MM:SS and HH:MM:SS', () => {
    expect(formatDurationMmss(0)).toBe('00:00')
    expect(formatDurationMmss(125)).toBe('02:05')
    expect(formatDurationMmss(3665)).toBe('01:01:05')
  })

  it('formats uptime and idle timeouts in German', () => {
    expect(formatUptimeDe(45)).toBe('45 Sek.')
    expect(formatUptimeDe(125)).toBe('2 Min. 5 Sek.')
    expect(formatUptimeDe(3720)).toBe('1 Std. 2 Min.')
    expect(formatUptimeDe(90000)).toBe('1 T. 1 Std.')
    expect(formatIdleTimeoutDe(300)).toBe('5 Min. (300 Sek.)')
    expect(formatIdleTimeoutDe(90)).toBe('1 Min. 30 Sek.')
  })

  it('formats screen modes and WiFi summaries', () => {
    expect(formatScreenModeDe('playing', true, false, false, null)).toContain('Wiedergabe aktiv')
    expect(formatScreenModeDe('playing', true, false, true, 'playing')).toContain('LIVE')
    expect(formatScreenModeDe('bedtime')).toContain('Schlafenszeit')
    expect(
      formatWifiSummaryDe({
        connected: true,
        ssid: 'FamilienWLAN',
        signal_dbm: -55,
        signal_percent: 82,
        ip_address: '192.168.1.42',
        hostname: 'jonibox'
      })
    ).toBe('FamilienWLAN • 82% • 192.168.1.42')
  })
})
