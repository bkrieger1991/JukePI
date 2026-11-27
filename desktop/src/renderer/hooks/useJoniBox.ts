import { useQuery } from '@tanstack/react-query'
import { useEffect } from 'react'
import { useConnectionStore } from '../store/connectionStore'

export function useStatusQuery() {
  const connected = useConnectionStore((s) => s.connected)
  const markSynced = useConnectionStore((s) => s.markSynced)
  const applyHealth = useConnectionStore((s) => s.applyHealth)
  const host = useConnectionStore((s) => s.host)
  const port = useConnectionStore((s) => s.port)

  const query = useQuery({
    queryKey: ['status', host, port],
    queryFn: () => window.jonibox.transport.getStatus(),
    enabled: connected,
    refetchInterval: connected ? 2000 : false,
    retry: false
  })

  useEffect(() => {
    if (query.data) {
      markSynced()
    }
  }, [query.data, markSynced])

  useEffect(() => {
    if (query.error && connected) {
      applyHealth({
        connected: false,
        host,
        port,
        ip_address: null,
        device_name: 'JoniBox',
        latency_ms: null,
        auth_required: false,
        error_message:
          query.error instanceof Error ? query.error.message : String(query.error),
        use_https: false
      })
    }
  }, [query.error, connected, host, port, applyHealth])

  return query
}

export function useLibraryQuery() {
  const connected = useConnectionStore((s) => s.connected)
  return useQuery({
    queryKey: ['library'],
    queryFn: () => window.jonibox.transport.getLibrary(),
    enabled: connected
  })
}

export function useStatisticsQuery() {
  const connected = useConnectionStore((s) => s.connected)
  return useQuery({
    queryKey: ['statistics'],
    queryFn: () => window.jonibox.transport.getStatistics(),
    enabled: connected
  })
}

export function useAlarmsQuery() {
  const connected = useConnectionStore((s) => s.connected)
  return useQuery({
    queryKey: ['alarms'],
    queryFn: () => window.jonibox.transport.getAlarms(),
    enabled: connected
  })
}

export function useAlarmSoundsQuery() {
  const connected = useConnectionStore((s) => s.connected)
  return useQuery({
    queryKey: ['alarmSounds'],
    queryFn: () => window.jonibox.transport.getAlarmSounds(),
    enabled: connected
  })
}

export function useSettingsQuery() {
  const connected = useConnectionStore((s) => s.connected)
  return useQuery({
    queryKey: ['settings'],
    queryFn: () => window.jonibox.transport.getSettings(),
    enabled: connected
  })
}

export function useAnnouncementPresetsQuery() {
  const connected = useConnectionStore((s) => s.connected)
  return useQuery({
    queryKey: ['announcementPresets'],
    queryFn: () => window.jonibox.transport.getAnnouncementPresets(),
    enabled: connected
  })
}

export function usePreparedAlbumsQuery() {
  return useQuery({
    queryKey: ['preparedAlbums'],
    queryFn: () => window.jonibox.media.listPreparedAlbums()
  })
}
