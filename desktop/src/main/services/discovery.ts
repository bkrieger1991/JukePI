import dns from 'dns/promises'
import Bonjour, { Service } from 'bonjour-service'
import type { ConnectionHealth } from '../../shared/types'
import { LocalNetworkTransport, normalizeHostPort } from './transport'

const DEFAULT_DISCOVERY_HOSTS = ['jonibox.local', 'jonibox']
const MATCH_TOKENS = ['jonibox']

export class JoniBoxDiscovery {
  defaultPort: number

  constructor(defaultPort = 8080) {
    this.defaultPort = Math.max(1, Math.min(65535, Math.trunc(defaultPort || 8080)))
  }

  async resolveMdnsHostname(hostname: string, port = 8080): Promise<string | null> {
    const [cleanHost] = normalizeHostPort(hostname, port)
    try {
      const res = await dns.lookup(cleanHost, { family: 4 })
      return res.address || null
    } catch {
      return null
    }
  }

  async discoverBonjourHosts(timeoutMs = 1200): Promise<Array<[string, number]>> {
    return new Promise((resolve) => {
      const candidates: Array<[string, number]> = []
      const seen = new Set<string>()
      let bonjour: Bonjour | null = null

      const addService = (svc: Service, typeName: string): void => {
        const hostName = String(svc.host || '').replace(/\.$/, '').toLowerCase()
        const svcName = String(svc.name || '').toLowerCase()
        const isJoniBox =
          typeName === 'jonibox' ||
          MATCH_TOKENS.some((tok) => svcName.includes(tok) || hostName.includes(tok))
        if (!isJoniBox) return

        const port = svc.port || this.defaultPort
        const ipv4s = (svc.addresses || []).filter((addr) => /^\d+\.\d+\.\d+\.\d+$/.test(addr))
        const targets = [...ipv4s]
        if (hostName && !targets.includes(hostName)) targets.push(hostName)

        for (const t of targets) {
          const key = `${t}:${port}`
          if (!seen.has(key)) {
            seen.add(key)
            candidates.push([t, port])
          }
        }
      }

      try {
        bonjour = new Bonjour()
        const b1 = bonjour.find({ type: 'jonibox' }, (svc) => addService(svc, 'jonibox'))
        const b2 = bonjour.find({ type: 'http' }, (svc) => addService(svc, 'http'))
        setTimeout(() => {
          try {
            b1.stop()
            b2.stop()
            bonjour?.destroy()
          } catch {
            // ignore
          }
          resolve(candidates)
        }, Math.max(200, timeoutMs))
      } catch {
        try {
          bonjour?.destroy()
        } catch {
          // ignore
        }
        resolve(candidates)
      }
    })
  }

  async probeCandidate(
    host: string,
    port = 8080,
    apiToken = '',
    timeoutMs = 1500
  ): Promise<ConnectionHealth> {
    const [cleanHost, cleanPort] = normalizeHostPort(host, port)
    const transport = new LocalNetworkTransport({
      host: cleanHost,
      port: cleanPort,
      apiToken,
      timeoutMs
    })
    const health = await transport.checkConnection()
    if (!health.ip_address) {
      health.ip_address = await this.resolveMdnsHostname(cleanHost, cleanPort)
    }
    return health
  }

  async discoverJoniBox(options?: {
    port?: number
    apiToken?: string
    extraHosts?: string[]
    timeoutMs?: number
  }): Promise<ConnectionHealth> {
    const targetPort = options?.port ?? this.defaultPort
    const apiToken = options?.apiToken ?? ''
    const timeoutMs = options?.timeoutMs ?? 1500

    const seen = new Set<string>()
    const directCandidates: Array<[string, number]> = []

    for (const h of options?.extraHosts ?? []) {
      if (String(h || '').trim()) directCandidates.push([String(h).trim(), targetPort])
    }
    for (const h of DEFAULT_DISCOVERY_HOSTS) {
      directCandidates.push([h, targetPort])
    }

    for (const [rawHost, rawPort] of directCandidates) {
      const [h, p] = normalizeHostPort(rawHost, rawPort)
      const key = `${h}:${p}`
      if (seen.has(key)) continue
      seen.add(key)
      const health = await this.probeCandidate(h, p, apiToken, timeoutMs)
      if (health.connected || health.auth_required) return health
    }

    const bonjourCandidates = await this.discoverBonjourHosts(1200)
    for (const [rawHost, rawPort] of bonjourCandidates) {
      const [h, p] = normalizeHostPort(rawHost, rawPort)
      const key = `${h}:${p}`
      if (seen.has(key)) continue
      seen.add(key)
      const health = await this.probeCandidate(h, p, apiToken, timeoutMs)
      if (health.connected || health.auth_required) return health
    }

    return {
      connected: false,
      host: DEFAULT_DISCOVERY_HOSTS[0],
      port: targetPort,
      ip_address: null,
      device_name: 'JoniBox',
      latency_ms: null,
      auth_required: false,
      error_message:
        'Keine JoniBox im lokalen Netzwerk gefunden. Bitte Hostnamen oder IP-Adresse manuell eingeben.',
      use_https: false
    }
  }
}
