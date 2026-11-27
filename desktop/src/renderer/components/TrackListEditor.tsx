import {
  ActionIcon,
  Badge,
  Button,
  Checkbox,
  Group,
  Paper,
  Stack,
  Table,
  Text,
  TextInput
} from '@mantine/core'
import { AlertCircle, ArrowDown, ArrowUp, CheckCircle2, Loader2 } from 'lucide-react'
import { formatDurationMmss } from '../../shared/formatters'
import type { TrackItem } from '../../shared/types'

export interface TrackUiState {
  included: boolean
  status?: '' | 'active' | 'success' | 'error'
  error?: string | null
}

interface TrackListEditorProps {
  tracks: TrackItem[]
  trackStates: Record<number, TrackUiState>
  onToggleTrack: (trackNumber: number, included: boolean) => void
  onSelectAll: (included: boolean) => void
  onRenameTrack: (index: number, newTitle: string) => void
  onMoveTrack: (index: number, delta: -1 | 1) => void
}

export function TrackListEditor({
  tracks,
  trackStates,
  onToggleTrack,
  onSelectAll,
  onRenameTrack,
  onMoveTrack
}: TrackListEditorProps) {
  const availableTracks = tracks.filter((t) => t.is_available)
  const selectedCount = availableTracks.filter(
    (t) => trackStates[t.track_number]?.included !== false
  ).length

  return (
    <Paper withBorder p="xs" bg="#1B202B">
      <Group justify="space-between" mb="xs">
        <Text size="xs" c="dimmed">
          {selectedCount} von {tracks.length} Titeln ausgewählt
        </Text>
        <Group gap="xs">
          <Button size="compact-xs" variant="subtle" onClick={() => onSelectAll(true)}>
            Alle auswählen
          </Button>
          <Button size="compact-xs" variant="subtle" color="gray" onClick={() => onSelectAll(false)}>
            Keine
          </Button>
        </Group>
      </Group>

      <Stack gap={0} mah={340} style={{ overflowY: 'auto' }}>
        <Table fz="xs" verticalSpacing={4} highlightOnHover>
          <Table.Thead>
            <Table.Tr>
              <Table.Th w={32} />
              <Table.Th w={36}>#</Table.Th>
              <Table.Th>Titel</Table.Th>
              <Table.Th w={65} ta="right">
                Dauer
              </Table.Th>
              <Table.Th w={72} ta="center">
                Reihenfolge
              </Table.Th>
              <Table.Th w={36} ta="center">
                Status
              </Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {tracks.map((trk, idx) => {
              const st = trackStates[trk.track_number]
              const checked = trk.is_available && st?.included !== false
              return (
                <Table.Tr
                  key={`${trk.track_number}-${idx}`}
                  style={{ opacity: trk.is_available ? 1 : 0.5 }}
                >
                  <Table.Td>
                    <Checkbox
                      size="xs"
                      disabled={!trk.is_available}
                      checked={checked}
                      onChange={(e) => onToggleTrack(trk.track_number, e.currentTarget.checked)}
                    />
                  </Table.Td>
                  <Table.Td>{trk.track_number}</Table.Td>
                  <Table.Td>
                    <TextInput
                      size="xs"
                      variant="unstyled"
                      value={trk.title}
                      disabled={!trk.is_available}
                      onChange={(e) => onRenameTrack(idx, e.currentTarget.value)}
                    />
                    {!trk.is_available && (
                      <Badge size="xs" color="red" variant="light">
                        {trk.availability_reason || 'Nicht verfügbar'}
                      </Badge>
                    )}
                  </Table.Td>
                  <Table.Td ta="right">
                    {trk.duration_seconds > 0 ? formatDurationMmss(trk.duration_seconds) : '–'}
                  </Table.Td>
                  <Table.Td>
                    <Group gap={2} justify="center" wrap="nowrap">
                      <ActionIcon
                        size="xs"
                        variant="subtle"
                        disabled={idx === 0}
                        onClick={() => onMoveTrack(idx, -1)}
                      >
                        <ArrowUp size={12} />
                      </ActionIcon>
                      <ActionIcon
                        size="xs"
                        variant="subtle"
                        disabled={idx === tracks.length - 1}
                        onClick={() => onMoveTrack(idx, 1)}
                      >
                        <ArrowDown size={12} />
                      </ActionIcon>
                    </Group>
                  </Table.Td>
                  <Table.Td ta="center">
                    {st?.status === 'active' && <Loader2 size={14} color="#2B7DE9" />}
                    {st?.status === 'success' && <CheckCircle2 size={14} color="#2ECC71" />}
                    {st?.status === 'error' && (
                      <span title={st.error || 'Fehler'}>
                        <AlertCircle size={14} color="#E74C3C" />
                      </span>
                    )}
                  </Table.Td>
                </Table.Tr>
              )
            })}
          </Table.Tbody>
        </Table>
      </Stack>
    </Paper>
  )
}
