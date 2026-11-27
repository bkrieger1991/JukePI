import { describe, expect, it, vi } from 'vitest'
import { LocalNetworkTransport, normalizeHostPort } from '../src/main/services/transport'

describe('LocalNetworkTransport', () => {
  it('normalizes host and port cleanly', () => {
    expect(normalizeHostPort('http://192.168.1.50:9090/')).toEqual(['192.168.1.50', 9090])
    expect(normalizeHostPort('jonibox.local', 8080)).toEqual(['jonibox.local', 8080])
    expect(normalizeHostPort('', 8080)).toEqual(['jonibox.local', 8080])
  })

  it('sends auth headers and parses /api/status', async () => {
    const mockFetch = vi.fn(async () => {
      return new Response(
        JSON.stringify({
          status: 'ok',
          device_name: 'Kinderzimmer',
          screen_mode: 'playing',
          is_playing: true,
          playback: { track_title: 'Intro', time_pos: 12, duration: 60 },
          volume: { virtual_volume: 45, real_volume: 27, max_hardware_limit: 60 },
          wifi: { connected: true, ssid: 'Home', ip_address: '192.168.1.25' },
          system: { uptime_seconds: 120, platform: 'rpi', library_album_count: 5 }
        }),
        { status: 200, headers: { 'content-type': 'application/json' } }
      )
    })

    const transport = new LocalNetworkTransport({
      host: '192.168.1.25',
      port: 8080,
      apiToken: 'secret123',
      fetchImpl: mockFetch as unknown as typeof fetch
    })

    const health = await transport.checkConnection()
    expect(health.connected).toBe(true)
    expect(health.device_name).toBe('Kinderzimmer')
    expect(health.ip_address).toBe('192.168.1.25')

    const status = await transport.getStatus()
    expect(status.playback.track_title).toBe('Intro')
    expect(status.volume.max_hardware_limit).toBe(60)

    const [, init] = mockFetch.mock.calls[0] as unknown as [string, RequestInit]
    const headers = init.headers as Record<string, string>
    expect(headers['Authorization']).toBe('Bearer secret123')
    expect(headers['X-API-Token']).toBe('secret123')
  })

  it('reports auth_required on HTTP 401', async () => {
    const mockFetch = vi.fn(async () => new Response('Unauthorized', { status: 401 }))
    const transport = new LocalNetworkTransport({
      host: 'jonibox.local',
      fetchImpl: mockFetch as unknown as typeof fetch
    })
    const health = await transport.checkConnection()
    expect(health.connected).toBe(false)
    expect(health.auth_required).toBe(true)
  })
})
