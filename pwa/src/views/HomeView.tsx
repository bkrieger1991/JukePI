import { Card, Group, Paper, Progress, SimpleGrid, Stack, Text, Title } from '@mantine/core'
import { Disc3, Library, Volume2, Wifi } from 'lucide-react'
import type { DeviceStatus } from '../types'

function formatDuration(seconds: number | undefined): string {
  const s = Math.max(0, Math.floor(Number(seconds) || 0))
  const m = Math.floor(s / 60)
  const rem = s % 60
  return `${String(m).padStart(2, '0')}:${String(rem).padStart(2, '0')}`
}

export function HomeView({ status }: { status: DeviceStatus | undefined }) {
  const pb = status?.playback ?? {}
  const vol = status?.volume ?? {}
  const wifi = status?.wifi ?? {}

  const title = !status
    ? 'Lade Status …'
    : status.is_bedtime
      ? '🛌 Schlafenszeit aktiv'
      : status.is_playing || pb.track_title
        ? pb.track_title || pb.track_album || 'Wiedergabe'
        : 'Bereit für die nächste Kachel'

  const meta = !status
    ? ''
    : status.is_bedtime
      ? 'Wiedergabe ist außerhalb der erlaubten Zeiten gesperrt.'
      : status.is_playing || pb.track_title
        ? [pb.track_artist, pb.track_album].filter(Boolean).join(' • ') || 'Aktiv'
        : 'Aktuell läuft kein Hörspiel oder Album.'

  const timeText = pb.is_live
    ? `🔴 LIVE • ${formatDuration(pb.time_pos)}`
    : `${formatDuration(pb.time_pos)} / ${formatDuration(pb.duration)}`

  const pct =
    !pb.is_live && pb.duration && pb.duration > 0
      ? Math.min(100, Math.max(0, ((pb.time_pos || 0) / pb.duration) * 100))
      : 0

  return (
    <Stack gap="sm">
      <Card bg="#1B202B">
        <Group gap="xs" mb="xs">
          <Disc3 size={18} color="#2B7DE9" />
          <Title order={5}>Aktuelle Wiedergabe</Title>
        </Group>

        <Text fw={700} size="lg" lineClamp={2}>
          {title}
        </Text>
        {meta && (
          <Text size="sm" c="dimmed" mt={2} mb="sm">
            {meta}
          </Text>
        )}

        <Progress value={pb.is_live ? 100 : pct} animated={Boolean(status?.is_playing)} my="xs" />

        <SimpleGrid cols={2} spacing="xs" mt="sm">
          <Paper p="xs" bg="#232A38">
            <Text size="xs" c="dimmed">
              Position
            </Text>
            <Text size="sm" fw={600}>
              {timeText}
            </Text>
          </Paper>

          <Paper p="xs" bg="#232A38">
            <Group gap={4}>
              <Volume2 size={13} color="#38BDF8" />
              <Text size="xs" c="dimmed">
                Lautstärke
              </Text>
            </Group>
            <Text size="sm" fw={600}>
              {vol.virtual_volume ?? 0}% (Max {vol.max_hardware_limit ?? 60}%)
            </Text>
          </Paper>

          <Paper p="xs" bg="#232A38">
            <Group gap={4}>
              <Wifi size={13} color="#2ECC71" />
              <Text size="xs" c="dimmed">
                Netzwerk
              </Text>
            </Group>
            <Text size="xs" fw={600} truncate>
              {wifi.connected ? `${wifi.ssid || 'WLAN'} (${wifi.ip_address || ''})` : 'Nicht verbunden'}
            </Text>
          </Paper>

          <Paper p="xs" bg="#232A38">
            <Group gap={4}>
              <Library size={13} color="#2B7DE9" />
              <Text size="xs" c="dimmed">
                Bibliothek
              </Text>
            </Group>
            <Text size="sm" fw={600}>
              {status?.system?.library_album_count ?? 0} Kacheln
            </Text>
          </Paper>
        </SimpleGrid>
      </Card>
    </Stack>
  )
}
