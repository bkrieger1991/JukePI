import {
  Alert,
  AppShell,
  Badge,
  Box,
  Button,
  Group,
  Paper,
  PasswordInput,
  Stack,
  Text,
  UnstyledButton
} from '@mantine/core'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { AlarmClock, Home, Library, Megaphone, RefreshCw, Settings } from 'lucide-react'
import { useEffect, useState } from 'react'
import { api, setApiCallbacks, setToken } from './api'
import { AlarmsView } from './views/AlarmsView'
import { AnnounceView } from './views/AnnounceView'
import { HomeView } from './views/HomeView'
import { LibraryView } from './views/LibraryView'
import { SettingsView } from './views/SettingsView'

type MobileTab = 'home' | 'announce' | 'alarms' | 'library' | 'settings'

const NAV_ITEMS: Array<{ id: MobileTab; label: string; icon: React.ReactNode }> = [
  { id: 'home', label: 'Start', icon: <Home size={18} /> },
  { id: 'announce', label: 'Durchs.', icon: <Megaphone size={18} /> },
  { id: 'alarms', label: 'Wecker', icon: <AlarmClock size={18} /> },
  { id: 'library', label: 'Bib.', icon: <Library size={18} /> },
  { id: 'settings', label: 'Mehr', icon: <Settings size={18} /> }
]

export function App() {
  const queryClient = useQueryClient()
  const [activeTab, setActiveTab] = useState<MobileTab>('home')
  const [authRequired, setAuthRequired] = useState(false)
  const [offline, setOffline] = useState(false)
  const [tokenInput, setTokenInput] = useState('')

  useEffect(() => {
    setApiCallbacks({
      onAuthRequired: (req) => setAuthRequired(req),
      onNetworkError: () => setOffline(true),
      onOnlineRecovered: () => setOffline(false)
    })
  }, [])

  const { data: status } = useQuery({
    queryKey: ['pwa-status'],
    queryFn: () => api.getStatus(),
    refetchInterval: 2500,
    retry: false
  })

  const refreshStatus = () => {
    void queryClient.invalidateQueries({ queryKey: ['pwa-status'] })
  }

  const pb = status?.playback
  const miniTrackText = !status
    ? 'Warte auf Status …'
    : status.is_bedtime
      ? '🛌 Schlafenszeit aktiv'
      : status.is_playing || pb?.track_title
        ? pb?.is_live
          ? `🔴 ${status.station_name || pb.track_title || 'Webradio'}`
          : pb?.track_title || pb?.track_album || 'Wiedergabe'
        : 'Bereit für die nächste Kachel'

  const modeBadge = !status
    ? 'Bereit'
    : status.is_bedtime
      ? 'Schlafenszeit'
      : status.is_playing
        ? pb?.is_live
          ? 'LIVE'
          : 'Läuft'
        : 'Bereit'

  return (
    <AppShell
      header={{ height: 64 }}
      footer={{ height: 62 }}
      padding="sm"
      styles={{
        main: { backgroundColor: '#12151C', paddingBottom: 78 },
        header: { backgroundColor: '#1B202B', borderBottom: '1px solid #2E374A' },
        footer: { backgroundColor: '#1B202B', borderTop: '1px solid #2E374A' }
      }}
    >
      <AppShell.Header px="sm">
        <Group justify="space-between" h="100%" maw={640} mx="auto" wrap="nowrap">
          <Group gap="xs" wrap="nowrap" style={{ minWidth: 0 }}>
            <Text size="xl">🎵</Text>
            <div style={{ minWidth: 0 }}>
              <Group gap={6} wrap="nowrap">
                <Text fw={700} size="sm" truncate>
                  {status?.device_name || 'JoniBox'}
                </Text>
                <Badge size="xs" color={offline ? 'red' : status ? 'green' : 'gray'} variant="dot">
                  {offline ? 'Offline' : status ? 'Online' : 'Verbinde …'}
                </Badge>
              </Group>
              <Text size="xs" c="dimmed" truncate>
                {miniTrackText}
              </Text>
            </div>
          </Group>
          <Badge size="sm" variant="light" color={status?.is_playing ? 'green' : 'blue'}>
            {modeBadge}
          </Badge>
        </Group>
      </AppShell.Header>

      <AppShell.Main>
        <Stack gap="sm" maw={640} mx="auto">
          {offline && (
            <Alert color="red" title="JoniBox nicht erreichbar">
              <Group justify="space-between" mt={4}>
                <Text size="xs">Bist du im Heim-WLAN?</Text>
                <Button
                  size="compact-xs"
                  variant="white"
                  color="red"
                  leftSection={<RefreshCw size={12} />}
                  onClick={refreshStatus}
                >
                  Erneut prüfen
                </Button>
              </Group>
            </Alert>
          )}

          {authRequired && (
            <Paper withBorder p="sm" bg="#232A38">
              <Text fw={600} size="sm" mb={4}>
                🔐 API-Token erforderlich
              </Text>
              <Group gap="xs">
                <PasswordInput
                  size="xs"
                  placeholder="API-Token eingeben …"
                  value={tokenInput}
                  onChange={(e) => setTokenInput(e.currentTarget.value)}
                  style={{ flex: 1 }}
                />
                <Button
                  size="xs"
                  onClick={() => {
                    setToken(tokenInput)
                    setAuthRequired(false)
                    void queryClient.invalidateQueries()
                  }}
                >
                  Speichern
                </Button>
              </Group>
            </Paper>
          )}

          {status?.alarm && (status.alarm.state === 'ringing' || status.alarm.state === 'snoozed') && (
            <Alert
              color="orange"
              variant="filled"
              title={`⏰ Wecker: ${status.alarm.label || status.alarm.time}`}
            >
              <Group gap="xs" mt="xs">
                <Button
                  size="xs"
                  color="dark"
                  onClick={async () => {
                    await api.snoozeAlarm()
                    refreshStatus()
                  }}
                >
                  Schlummern ({status.alarm.snooze_minutes ?? 5} Min.)
                </Button>
                <Button
                  size="xs"
                  color="red"
                  onClick={async () => {
                    await api.dismissAlarm()
                    refreshStatus()
                  }}
                >
                  Ausschalten
                </Button>
              </Group>
            </Alert>
          )}

          {status?.announcement?.active && (
            <Alert
              color="blue"
              title={`${status.announcement.icon || '📢'} Durchsage aktiv: ${status.announcement.text || ''}`}
            >
              <Button
                size="compact-xs"
                color="red"
                mt="xs"
                onClick={async () => {
                  await api.dismissAnnouncement()
                  refreshStatus()
                }}
              >
                Durchsage beenden
              </Button>
            </Alert>
          )}

          <Box>
            {activeTab === 'home' && <HomeView status={status} />}
            {activeTab === 'announce' && <AnnounceView onRefreshStatus={refreshStatus} />}
            {activeTab === 'alarms' && <AlarmsView onRefreshStatus={refreshStatus} />}
            {activeTab === 'library' && <LibraryView onRefreshStatus={refreshStatus} />}
            {activeTab === 'settings' && <SettingsView onRefreshStatus={refreshStatus} />}
          </Box>
        </Stack>
      </AppShell.Main>

      <AppShell.Footer className="pwa-bottom-nav">
        <Group grow h="100%" maw={640} mx="auto" gap={0}>
          {NAV_ITEMS.map((item) => {
            const active = activeTab === item.id
            return (
              <UnstyledButton
                key={item.id}
                onClick={() => setActiveTab(item.id)}
                style={{
                  display: 'flex',
                  flexDirection: 'column',
                  alignItems: 'center',
                  justifyContent: 'center',
                  height: '100%',
                  color: active ? '#2B7DE9' : '#94A3B8',
                  fontWeight: active ? 700 : 500
                }}
              >
                {item.icon}
                <Text size="11px" mt={2}>
                  {item.label}
                </Text>
              </UnstyledButton>
            )
          })}
        </Group>
      </AppShell.Footer>
    </AppShell>
  )
}
