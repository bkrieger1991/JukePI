import { BarChart } from '@mantine/charts'
import {
  ActionIcon,
  Badge,
  Button,
  Card,
  Group,
  Paper,
  Select,
  SimpleGrid,
  Stack,
  Table,
  Text,
  Title
} from '@mantine/core'
import { modals } from '@mantine/modals'
import { notifications } from '@mantine/notifications'
import { BarChart3, RefreshCw, RotateCcw } from 'lucide-react'
import { useMemo, useState } from 'react'
import { formatLastPlayedDe, formatListenTimeDe } from '../../shared/formatters'
import type { AlbumStatisticsEntry, LibraryStatisticsOverview } from '../../shared/types'

interface StatisticsPanelProps {
  stats: LibraryStatisticsOverview | undefined
  connected: boolean
  onRefresh: () => void
  onResetAlbumStats: (albumId: string) => Promise<void>
}

export function StatisticsPanel({
  stats,
  connected,
  onRefresh,
  onResetAlbumStats
}: StatisticsPanelProps) {
  const [selectedAlbumId, setSelectedAlbumId] = useState<string | null>(null)

  const sortedAlbums = useMemo<AlbumStatisticsEntry[]>(() => {
    if (!stats?.albums) return []
    return [...stats.albums].sort(
      (a, b) =>
        b.album_stats.play_count - a.album_stats.play_count ||
        b.album_stats.total_listen_seconds - a.album_stats.total_listen_seconds
    )
  }, [stats])

  const topAlbumsChartData = useMemo(() => {
    return sortedAlbums
      .filter((a) => a.album_stats.play_count > 0 || a.album_stats.total_listen_seconds > 0)
      .slice(0, 8)
      .map((a) => ({
        name: a.titel.length > 22 ? `${a.titel.slice(0, 20)}…` : a.titel,
        Starts: a.album_stats.play_count,
        Minuten: Math.round(a.album_stats.total_listen_seconds / 60)
      }))
  }, [sortedAlbums])

  const topTracks = useMemo(() => {
    const all = sortedAlbums.flatMap((a) =>
      a.tracks.map((t) => ({
        albumTitle: a.titel,
        ...t
      }))
    )
    return all
      .filter((t) => t.play_count > 0)
      .sort((a, b) => b.play_count - a.play_count || b.total_listen_seconds - a.total_listen_seconds)
      .slice(0, 10)
  }, [sortedAlbums])

  const activeAlbum = useMemo(() => {
    if (!sortedAlbums.length) return null
    return sortedAlbums.find((a) => a.id === selectedAlbumId) ?? sortedAlbums[0]
  }, [sortedAlbums, selectedAlbumId])

  const confirmReset = (album: AlbumStatisticsEntry) => {
    modals.openConfirmModal({
      title: 'Statistik zurücksetzen?',
      children: (
        <Text size="sm">
          Möchtest du wirklich alle Wiedergabe-Statistiken für „{album.titel}“ zurücksetzen?
        </Text>
      ),
      labels: { confirm: 'Zurücksetzen', cancel: 'Abbrechen' },
      confirmProps: { color: 'red' },
      onConfirm: async () => {
        await onResetAlbumStats(album.id)
        notifications.show({
          title: 'Zurückgesetzt',
          message: `Statistiken für „${album.titel}“ zurückgesetzt.`,
          color: 'green'
        })
      }
    })
  }

  return (
    <Stack gap="md">
      <Card bg="#1B202B">
        <Group justify="space-between" mb="sm">
          <Group gap="xs">
            <BarChart3 size={18} color="#2B7DE9" />
            <Title order={5}>Hör-Statistiken</Title>
          </Group>
          <ActionIcon
            variant="light"
            disabled={!connected}
            onClick={onRefresh}
            title="Statistiken aktualisieren"
          >
            <RefreshCw size={16} />
          </ActionIcon>
        </Group>

        <SimpleGrid cols={{ base: 2, sm: 4 }} spacing="xs">
          <Paper p="xs" bg="#232A38" radius="md">
            <Text size="xs" c="dimmed">
              Alben gespielt
            </Text>
            <Text size="lg" fw={700}>
              {stats?.albums_played ?? 0} / {stats?.total_albums ?? 0}
            </Text>
          </Paper>
          <Paper p="xs" bg="#232A38" radius="md">
            <Text size="xs" c="dimmed">
              Gesamt-Hörzeit
            </Text>
            <Text size="lg" fw={700}>
              {formatListenTimeDe(stats?.total_listen_seconds ?? 0)}
            </Text>
          </Paper>
          <Paper p="xs" bg="#232A38" radius="md">
            <Text size="xs" c="dimmed">
              Album-Starts
            </Text>
            <Text size="lg" fw={700}>
              {stats?.total_album_plays ?? 0}
            </Text>
          </Paper>
          <Paper p="xs" bg="#232A38" radius="md">
            <Text size="xs" c="dimmed">
              Titel durchgehört
            </Text>
            <Text size="lg" fw={700}>
              {stats?.total_track_completions ?? 0}
            </Text>
          </Paper>
        </SimpleGrid>
      </Card>

      <Card bg="#1B202B">
        <Title order={6} mb="sm">
          Beliebteste Alben & Hörspiele
        </Title>
        {topAlbumsChartData.length > 0 ? (
          <BarChart
            h={220}
            data={topAlbumsChartData}
            dataKey="name"
            series={[
              { name: 'Starts', color: 'blue.6' },
              { name: 'Minuten', color: 'teal.6' }
            ]}
            tickLine="y"
          />
        ) : (
          <Text size="sm" c="dimmed">
            Noch keine Wiedergabedaten vorhanden.
          </Text>
        )}
      </Card>

      <Card bg="#1B202B">
        <Title order={6} mb="xs">
          Top-Titel
        </Title>
        {topTracks.length > 0 ? (
          <Table striped highlightOnHover fz="xs">
            <Table.Thead>
              <Table.Tr>
                <Table.Th>Titel</Table.Th>
                <Table.Th>Album</Table.Th>
                <Table.Th ta="right">Plays</Table.Th>
                <Table.Th ta="right">Hörzeit</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {topTracks.map((t, idx) => (
                <Table.Tr key={`${t.albumTitle}-${t.filename}-${idx}`}>
                  <Table.Td>{t.filename}</Table.Td>
                  <Table.Td c="dimmed">{t.albumTitle}</Table.Td>
                  <Table.Td ta="right">{t.play_count}</Table.Td>
                  <Table.Td ta="right">{formatListenTimeDe(t.total_listen_seconds)}</Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        ) : (
          <Text size="sm" c="dimmed">
            Noch keine Titel-Statistiken vorhanden.
          </Text>
        )}
      </Card>

      <Card bg="#1B202B">
        <Group justify="space-between" mb="sm" wrap="wrap">
          <Select
            placeholder="Album auswählen …"
            data={sortedAlbums.map((a) => ({ value: a.id, label: a.titel }))}
            value={activeAlbum?.id ?? null}
            onChange={setSelectedAlbumId}
            searchable
            style={{ flex: 1 }}
            size="xs"
          />
          {activeAlbum && (
            <Button
              size="xs"
              color="red"
              variant="light"
              leftSection={<RotateCcw size={14} />}
              onClick={() => confirmReset(activeAlbum)}
            >
              Statistik zurücksetzen
            </Button>
          )}
        </Group>

        {activeAlbum && (
          <Stack gap="xs">
            <Group gap="xs">
              <Badge variant="light">{activeAlbum.album_stats.play_count}× gestartet</Badge>
              <Badge variant="light" color="green">
                {activeAlbum.album_stats.completed_count}× komplett
              </Badge>
              <Badge variant="light" color="cyan">
                {formatListenTimeDe(activeAlbum.album_stats.total_listen_seconds)}
              </Badge>
              <Text size="xs" c="dimmed">
                Zuletzt: {formatLastPlayedDe(activeAlbum.album_stats.last_played_at)}
              </Text>
            </Group>

            {activeAlbum.tracks.length > 0 && (
              <Table fz="xs" highlightOnHover>
                <Table.Thead>
                  <Table.Tr>
                    <Table.Th>#</Table.Th>
                    <Table.Th>Datei</Table.Th>
                    <Table.Th ta="right">Plays</Table.Th>
                    <Table.Th ta="right">Fertig</Table.Th>
                    <Table.Th ta="right">Skips</Table.Th>
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {activeAlbum.tracks.map((trk, i) => (
                    <Table.Tr key={`${trk.filename}-${i}`}>
                      <Table.Td>{trk.track_index + 1}</Table.Td>
                      <Table.Td>{trk.filename}</Table.Td>
                      <Table.Td ta="right">{trk.play_count}</Table.Td>
                      <Table.Td ta="right">{trk.completed_count}</Table.Td>
                      <Table.Td ta="right">{trk.skipped_count}</Table.Td>
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
            )}
          </Stack>
        )}
      </Card>
    </Stack>
  )
}
