import {
  Alert,
  Badge,
  Button,
  Card,
  Grid,
  Group,
  Paper,
  Progress,
  Select,
  SimpleGrid,
  Stack,
  Switch,
  Text,
  TextInput,
  Title
} from '@mantine/core'
import { modals } from '@mantine/modals'
import { notifications } from '@mantine/notifications'
import { useQueryClient } from '@tanstack/react-query'
import {
  AlarmClock,
  FolderSync,
  Megaphone,
  Power,
  QrCode,
  RefreshCw,
  Send,
  Volume2,
  Wifi,
  X
} from 'lucide-react'
import { useState } from 'react'
import {
  formatDurationMmss,
  formatScreenModeDe,
  formatUptimeDe,
  formatWifiSummaryDe
} from '../../shared/formatters'
import type { AnnouncementPreset } from '../../shared/types'
import { SmartphoneQrModal } from '../components/SmartphoneQrModal'
import { StatisticsPanel } from '../components/StatisticsPanel'
import {
  useAnnouncementPresetsQuery,
  useStatisticsQuery,
  useStatusQuery
} from '../hooks/useJoniBox'
import { useConnectionStore } from '../store/connectionStore'

const FALLBACK_PRESETS: AnnouncementPreset[] = [
  { id: 'essen', icon: '🍽️', text: 'Essen ist fertig!', label: 'Essen ist fertig!' },
  { id: 'zaehne', icon: '🦷', text: 'Zeit zum Zähneputzen!', label: 'Zähneputzen' },
  { id: 'schlafen', icon: '🛏️', text: 'Gleich ist Schlafenszeit!', label: 'Schlafenszeit' },
  { id: 'kommen', icon: '👋', text: 'Komm bitte kurz zu Mama & Papa!', label: 'Kurz kommen' },
  { id: 'los', icon: '🧥', text: 'Wir müssen los – bitte Schuhe anziehen!', label: 'Schuhe anziehen' }
]

export function DashboardView() {
  const queryClient = useQueryClient()
  const connected = useConnectionStore((s) => s.connected)
  const setFooter = useConnectionStore((s) => s.setFooter)
  const { data: status } = useStatusQuery()
  const { data: stats } = useStatisticsQuery()
  const { data: apiPresets } = useAnnouncementPresetsQuery()

  const [announceText, setAnnounceText] = useState('')
  const [announceIcon, setAnnounceIcon] = useState('📢')
  const [resumePlayback, setResumePlayback] = useState(true)
  const [sendingAnnounce, setSendingAnnounce] = useState(false)
  const [qrOpened, setQrOpened] = useState(false)

  const presets = apiPresets?.length ? apiPresets : FALLBACK_PRESETS
  const playback = status?.playback
  const progressPct =
    playback && playback.duration > 0
      ? Math.min(100, Math.max(0, (playback.time_pos / playback.duration) * 100))
      : 0

  const sendAnnouncement = async (text: string, icon: string, presetId?: string) => {
    if (!text.trim() && !presetId) return
    setSendingAnnounce(true)
    try {
      await window.jonibox.transport.sendTtsAnnouncement({
        text,
        icon,
        preset_id: presetId,
        resume_playback: resumePlayback
      })
      notifications.show({
        title: 'Durchsage gesendet',
        message: `${icon} ${text}`,
        color: 'green'
      })
      setAnnounceText('')
      void queryClient.invalidateQueries({ queryKey: ['status'] })
    } catch (err) {
      notifications.show({
        title: 'Durchsage fehlgeschlagen',
        message: err instanceof Error ? err.message : String(err),
        color: 'red'
      })
    } finally {
      setSendingAnnounce(false)
    }
  }

  const confirmReboot = () => {
    modals.openConfirmModal({
      title: 'JoniBox neu starten?',
      children: (
        <Text size="sm">Möchtest du den Raspberry Pi (JoniBox) wirklich neu starten?</Text>
      ),
      labels: { confirm: 'Neu starten', cancel: 'Abbrechen' },
      confirmProps: { color: 'red' },
      onConfirm: async () => {
        const ok = await window.jonibox.transport.rebootDevice()
        setFooter(
          ok ? 'Neustart-Befehl gesendet.' : 'Neustart fehlgeschlagen.',
          ok ? 'warning' : 'danger'
        )
      }
    })
  }

  return (
    <Grid gap="md">
      <Grid.Col span={{ base: 12, lg: 5 }}>
        <Stack gap="md">
          {status?.alarm && (status.alarm.state === 'ringing' || status.alarm.state === 'snoozed') && (
            <Alert
              color="orange"
              variant="filled"
              icon={<AlarmClock size={18} />}
              title={`Wecker aktiv: ${status.alarm.label || status.alarm.time}`}
            >
              <Group gap="xs" mt="xs">
                <Button
                  size="xs"
                  color="dark"
                  onClick={async () => {
                    await window.jonibox.transport.snoozeAlarm()
                    void queryClient.invalidateQueries({ queryKey: ['status'] })
                  }}
                >
                  Schlummern ({status.alarm.snooze_minutes} Min.)
                </Button>
                <Button
                  size="xs"
                  color="red"
                  onClick={async () => {
                    await window.jonibox.transport.dismissAlarm()
                    void queryClient.invalidateQueries({ queryKey: ['status'] })
                  }}
                >
                  Wecker ausschalten
                </Button>
              </Group>
            </Alert>
          )}

          <Card bg="#1B202B">
            <Group justify="space-between" mb="xs">
              <Title order={5}>Aktuelle Wiedergabe</Title>
              <Badge
                variant="light"
                color={
                  !connected
                    ? 'gray'
                    : status?.is_playing
                      ? 'green'
                      : status?.screen_mode === 'error'
                        ? 'red'
                        : 'blue'
                }
              >
                {connected && status
                  ? formatScreenModeDe(
                      status.screen_mode,
                      status.is_playing,
                      status.is_sleeping,
                      status.is_live,
                      status.radio_state
                    )
                  : 'Nicht verbunden'}
              </Badge>
            </Group>

            <Text fw={700} size="lg" truncate>
              {status?.is_live
                ? status.station_name || playback?.track_title || 'Webradio'
                : playback?.track_title || 'Kein Titel aktiv'}
            </Text>
            <Text size="sm" c="dimmed" truncate mb="sm">
              {status?.is_live
                ? playback?.track_album || 'Live Webradio'
                : [playback?.track_artist, playback?.track_album].filter(Boolean).join(' • ') ||
                  'Lege eine Kachel auf die JoniBox'}
            </Text>

            <Progress
              value={status?.is_live ? 100 : progressPct}
              animated={Boolean(status?.is_playing)}
              mb={6}
            />
            <Group justify="space-between">
              <Text size="xs" c="dimmed">
                Aktive Kachel: {status?.current_tag || 'Keine'}
              </Text>
              <Text size="xs" fw={600}>
                {status?.is_live
                  ? 'LIVE'
                  : `${formatDurationMmss(playback?.time_pos ?? 0)} / ${formatDurationMmss(playback?.duration ?? 0)}`}
              </Text>
            </Group>
          </Card>

          <Card bg="#1B202B">
            <Group justify="space-between" mb="xs">
              <Group gap="xs">
                <Megaphone size={18} color="#2B7DE9" />
                <Title order={5}>Durchsage senden</Title>
              </Group>
              {status?.announcement.active && (
                <Button
                  size="compact-xs"
                  color="red"
                  leftSection={<X size={12} />}
                  onClick={async () => {
                    await window.jonibox.transport.dismissAnnouncement()
                    void queryClient.invalidateQueries({ queryKey: ['status'] })
                  }}
                >
                  Beenden
                </Button>
              )}
            </Group>

            {status?.announcement.active && (
              <Paper p="xs" mb="sm" bg="#232A38" withBorder>
                <Text size="sm" fw={600}>
                  Aktiv: {status.announcement.icon} {status.announcement.text}
                </Text>
              </Paper>
            )}

            <SimpleGrid cols={2} spacing="xs" mb="sm">
              {presets.map((p) => (
                <Button
                  key={p.id}
                  size="xs"
                  variant="light"
                  disabled={!connected || sendingAnnounce}
                  onClick={() => void sendAnnouncement(p.text, p.icon, p.id)}
                >
                  {p.icon} {p.label}
                </Button>
              ))}
            </SimpleGrid>

            <Group gap="xs" mb="xs">
              <Select
                size="xs"
                w={72}
                value={announceIcon}
                onChange={(v) => v && setAnnounceIcon(v)}
                data={['📢', '🍽️', '🦷', '🛏️', '👋', '❤️']}
              />
              <TextInput
                size="xs"
                placeholder="Eigene Durchsage eintippen …"
                value={announceText}
                onChange={(e) => setAnnounceText(e.currentTarget.value)}
                onKeyDown={(e) => {
                  if (e.key === 'Enter' && connected) {
                    void sendAnnouncement(announceText, announceIcon)
                  }
                }}
                style={{ flex: 1 }}
              />
              <Button
                size="xs"
                disabled={!connected || !announceText.trim()}
                loading={sendingAnnounce}
                leftSection={<Send size={14} />}
                onClick={() => void sendAnnouncement(announceText, announceIcon)}
              >
                Senden
              </Button>
            </Group>

            <Switch
              size="xs"
              label="Wiedergabe nach Durchsage fortsetzen"
              checked={resumePlayback}
              onChange={(e) => setResumePlayback(e.currentTarget.checked)}
            />
          </Card>

          <Card bg="#1B202B">
            <Title order={5} mb="sm">
              System & Wartung
            </Title>
            <SimpleGrid cols={2} spacing="xs" mb="md">
              <Paper p="xs" bg="#232A38">
                <Group gap={6}>
                  <Volume2 size={14} color="#38BDF8" />
                  <Text size="xs" c="dimmed">
                    Lautstärke
                  </Text>
                </Group>
                <Text size="sm" fw={600}>
                  {status
                    ? `${status.volume.virtual_volume}% (Max ${status.volume.max_hardware_limit}%)`
                    : '–'}
                </Text>
              </Paper>
              <Paper p="xs" bg="#232A38">
                <Group gap={6}>
                  <Wifi size={14} color="#2ECC71" />
                  <Text size="xs" c="dimmed">
                    WLAN / IP
                  </Text>
                </Group>
                <Text size="xs" fw={600} truncate>
                  {status ? formatWifiSummaryDe(status.wifi) : '–'}
                </Text>
              </Paper>
              <Paper p="xs" bg="#232A38">
                <Text size="xs" c="dimmed">
                  Laufzeit (Uptime)
                </Text>
                <Text size="sm" fw={600}>
                  {status ? formatUptimeDe(status.system.uptime_seconds) : '–'}
                </Text>
              </Paper>
              <Paper p="xs" bg="#232A38">
                <Text size="xs" c="dimmed">
                  Bibliothek
                </Text>
                <Text size="sm" fw={600}>
                  {status ? `${status.system.library_album_count} Alben` : '–'}
                </Text>
              </Paper>
            </SimpleGrid>

            <SimpleGrid cols={2} spacing="xs">
              <Button
                size="xs"
                variant="light"
                disabled={!connected}
                leftSection={<FolderSync size={14} />}
                onClick={async () => {
                  const ok = await window.jonibox.transport.rescanLibrary()
                  setFooter(
                    ok ? 'Musikbibliothek neu eingelesen.' : 'Rescan fehlgeschlagen.',
                    ok ? 'success' : 'danger'
                  )
                  void queryClient.invalidateQueries({ queryKey: ['library'] })
                }}
              >
                Bibliothek scannen
              </Button>
              <Button
                size="xs"
                variant="light"
                disabled={!connected}
                leftSection={<RefreshCw size={14} />}
                onClick={async () => {
                  const ok = await window.jonibox.transport.restartPlayer()
                  setFooter(
                    ok ? 'Player wird neu gestartet.' : 'Neustart fehlgeschlagen.',
                    ok ? 'success' : 'danger'
                  )
                }}
              >
                Player neu starten
              </Button>
              <Button
                size="xs"
                variant="light"
                color="cyan"
                disabled={!connected}
                leftSection={<QrCode size={14} />}
                onClick={() => setQrOpened(true)}
              >
                Smartphone-App (QR)
              </Button>
              <Button
                size="xs"
                variant="light"
                color="red"
                disabled={!connected}
                leftSection={<Power size={14} />}
                onClick={confirmReboot}
              >
                Box neu starten
              </Button>
            </SimpleGrid>
          </Card>
        </Stack>
      </Grid.Col>

      <Grid.Col span={{ base: 12, lg: 7 }}>
        <StatisticsPanel
          stats={stats}
          connected={connected}
          onRefresh={() => void queryClient.invalidateQueries({ queryKey: ['statistics'] })}
          onResetAlbumStats={async (albumId) => {
            await window.jonibox.transport.resetAlbumStatistics(albumId)
            void queryClient.invalidateQueries({ queryKey: ['statistics'] })
          }}
        />
      </Grid.Col>

      <SmartphoneQrModal opened={qrOpened} onClose={() => setQrOpened(false)} />
    </Grid>
  )
}
