import { create } from 'zustand'
import type { AlbumDetail, ConnectionHealth, ImportProgressUpdate } from '../../shared/types'

export type AppTab = 'dashboard' | 'discover' | 'library' | 'alarms' | 'settings'
export type FooterTone = 'muted' | 'success' | 'warning' | 'danger'

interface PersistedConn {
  host: string
  port: number
}

function loadPersistedConn(): PersistedConn {
  try {
    const raw = localStorage.getItem('jonibox_conn')
    if (raw) {
      const parsed = JSON.parse(raw) as Partial<PersistedConn>
      return {
        host: String(parsed.host || 'jonibox.local'),
        port: Number(parsed.port) || 8080
      }
    }
  } catch {
    // ignore
  }
  return { host: 'jonibox.local', port: 8080 }
}

const initialConn = loadPersistedConn()

interface ConnectionState {
  host: string
  port: number
  apiToken: string
  connected: boolean
  searching: boolean
  health: ConnectionHealth | null
  activeTab: AppTab
  footerMessage: string
  footerTone: FooterTone
  lastSync: string
  importProgress: ImportProgressUpdate | null
  importActive: boolean
  draftDetail: AlbumDetail | null

  setParams: (host: string, port: number, apiToken: string) => void
  setActiveTab: (tab: AppTab) => void
  setFooter: (message: string, tone?: FooterTone) => void
  markSynced: () => void
  setImportProgress: (update: ImportProgressUpdate | null, active?: boolean) => void
  setDraftDetail: (detail: AlbumDetail | null) => void
  applyHealth: (health: ConnectionHealth) => void
  connectManual: () => Promise<ConnectionHealth>
  autoDiscover: () => Promise<ConnectionHealth>
}

export const useConnectionStore = create<ConnectionState>((set, get) => ({
  host: initialConn.host,
  port: initialConn.port,
  apiToken: '',
  connected: false,
  searching: false,
  health: null,
  activeTab: 'dashboard',
  footerMessage: 'Bereit. Klicke auf „Auto-Suche (mDNS)“ oder „Verbinden“.',
  footerTone: 'muted',
  lastSync: '–',
  importProgress: null,
  importActive: false,
  draftDetail: null,

  setParams: (host, port, apiToken) => {
    try {
      localStorage.setItem('jonibox_conn', JSON.stringify({ host, port }))
    } catch {
      // ignore
    }
    set({ host, port, apiToken })
  },

  setActiveTab: (activeTab) => set({ activeTab }),

  setFooter: (footerMessage, footerTone = 'muted') => set({ footerMessage, footerTone }),

  markSynced: () => {
    const now = new Date()
    const pad = (n: number): string => String(n).padStart(2, '0')
    set({ lastSync: `${pad(now.getHours())}:${pad(now.getMinutes())}:${pad(now.getSeconds())}` })
  },

  setImportProgress: (importProgress, active) =>
    set((s) => ({
      importProgress,
      importActive: active !== undefined ? active : s.importActive
    })),

  setDraftDetail: (draftDetail) => set({ draftDetail }),

  applyHealth: (health) => {
    if (health.connected) {
      try {
        localStorage.setItem(
          'jonibox_conn',
          JSON.stringify({ host: health.host, port: health.port })
        )
      } catch {
        // ignore
      }
      set({
        host: health.host,
        port: health.port,
        connected: true,
        searching: false,
        health,
        footerMessage: `Verbunden mit ${health.device_name} (${health.ip_address || health.host}:${health.port}).`,
        footerTone: 'success'
      })
    } else {
      set({
        connected: false,
        searching: false,
        health,
        footerMessage: health.error_message || 'Verbindung zur JoniBox fehlgeschlagen.',
        footerTone: health.auth_required ? 'warning' : 'danger'
      })
    }
  },

  connectManual: async () => {
    const { host, port, apiToken } = get()
    await window.jonibox.transport.configure({ host, port, apiToken })
    const health = await window.jonibox.transport.checkConnection()
    get().applyHealth(health)
    if (health.connected) get().markSynced()
    return health
  },

  autoDiscover: async () => {
    const { host, port, apiToken } = get()
    set({ searching: true })
    try {
      const health = await window.jonibox.discovery.discover({ host, port, apiToken })
      get().applyHealth(health)
      if (health.connected) get().markSynced()
      return health
    } finally {
      set({ searching: false })
    }
  }
}))
