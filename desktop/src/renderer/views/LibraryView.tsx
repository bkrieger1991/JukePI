import {
  Button,
  Card,
  Group,
  Progress,
  SegmentedControl,
  Select,
  SimpleGrid,
  Stack,
  Text,
  TextInput
} from '@mantine/core'
import { modals } from '@mantine/modals'
import { notifications } from '@mantine/notifications'
import { useQueryClient } from '@tanstack/react-query'
import { Edit, RefreshCw, Send, Trash2, Upload } from 'lucide-react'
import { useEffect, useMemo, useState } from 'react'
import type { LibraryAlbum } from '../../shared/types'
import { AlbumCard } from '../components/AlbumCard'
import { AlbumEditorModal } from '../components/AlbumEditorModal'
import {
  useLibraryQuery,
  usePreparedAlbumsQuery,
  useStatusQuery
} from '../hooks/useJoniBox'
import { useConnectionStore } from '../store/connectionStore'

export function LibraryView() {
  const queryClient = useQueryClient()
  const connected = useConnectionStore((s) => s.connected)
  const setActiveTab = useConnectionStore((s) => s.setActiveTab)
  const setDraftDetail = useConnectionStore((s) => s.setDraftDetail)
  const importProgress = useConnectionStore((s) => s.importProgress)

  const { data: status } = useStatusQuery()
  const { data: library = [], isFetching: loadingBox } = useLibraryQuery()
  const { data: prepared = [], isFetching: loadingPrepared } = usePreparedAlbumsQuery()

  const [subview, setSubview] = useState<'box' | 'prepared'>('box')
  const [search, setSearch] = useState('')
  const [filter, setFilter] = useState('all')
  const [editingAlbum, setEditingAlbum] = useState<LibraryAlbum | null>(null)
  const [transferMode, setTransferMode] = useState<'auto' | 'rest' | 'smb'>('auto')
  const [smbShareRoot, setSmbShareRoot] = useState('\\\\jonibox\\Musik')
  const [busyPrepared, setBusyPrepared] = useState(false)

  useEffect(() => {
    void window.jonibox.system.getDefaultPaths().then((p) => {
      if (p.smbShareRoot) setSmbShareRoot(p.smbShareRoot)
    })
  }, [])

  const filteredBox = useMemo(() => {
    const q = search.trim().toLowerCase()
    return library.filter((a) => {
      if (filter === 'unassigned' && a.tag_id.trim()) return false
      if (filter === 'albums' && (a.media_type === 'radio' || a.audiobook)) return false
      if (filter === 'audiobooks' && (a.media_type === 'radio' || !a.audiobook)) return false
      if (filter === 'radio' && a.media_type !== 'radio') return false
      if (!q) return true
      return (
        a.titel.toLowerCase().includes(q) ||
        a.interpret.toLowerCase().includes(q) ||
        a.tag_id.toLowerCase().includes(q)
      )
    })
  }, [library, search, filter])

  const deployPrepared = async (folderName: string) => {
    setBusyPrepared(true)
    try {
      const res = await window.jonibox.media.deployPreparedAlbum(
        folderName,
        transferMode,
        smbShareRoot
      )
      notifications.show({
        title: 'Übertragen',
        message: `„${res.titel}“ wurde auf die JoniBox übertragen.`,
        color: 'green'
      })
      void queryClient.invalidateQueries({ queryKey: ['library'] })
    } catch (err) {
      notifications.show({
        title: 'Übertragung fehlgeschlagen',
        message: err instanceof Error ? err.message : String(err),
        color: 'red'
      })
    } finally {
      setBusyPrepared(false)
    }
  }

  return (
    <Stack gap="md">
      <Group justify="space-between">
        <SegmentedControl
          value={subview}
          onChange={(v) => setSubview(v as 'box' | 'prepared')}
          data={[
            { value: 'box', label: `📦 Auf der JoniBox (${library.length})` },
            { value: 'prepared', label: `💾 Offline-Vorrat (${prepared.length})` }
          ]}
        />
        <Button
          size="xs"
          variant="light"
          leftSection={<RefreshCw size={14} />}
          loading={subview === 'box' ? loadingBox : loadingPrepared}
          onClick={() =>
            void queryClient.invalidateQueries({
              queryKey: [subview === 'box' ? 'library' : 'preparedAlbums']
            })
          }
        >
          Aktualisieren
        </Button>
      </Group>

      {subview === 'box' ? (
        <>
          <Card bg="#1B202B">
            <Group gap="xs">
              <TextInput
                size="xs"
                placeholder="Bibliothek durchsuchen (Titel, Interpret, Kachel-ID) …"
                value={search}
                onChange={(e) => setSearch(e.currentTarget.value)}
                style={{ flex: 1 }}
              />
              <Select
                size="xs"
                w={180}
                value={filter}
                onChange={(v) => v && setFilter(v)}
                data={[
                  { value: 'all', label: 'Alle' },
                  { value: 'unassigned', label: '⚠️ Ohne Kachel' },
                  { value: 'albums', label: '🎵 Alben' },
                  { value: 'audiobooks', label: '📖 Hörbücher' },
                  { value: 'radio', label: '📻 Radio' }
                ]}
              />
            </Group>
          </Card>

          {!connected ? (
            <Text size="sm" c="dimmed">
              Bitte zuerst mit der JoniBox verbinden, um die Bibliothek anzuzeigen.
            </Text>
          ) : filteredBox.length === 0 ? (
            <Text size="sm" c="dimmed">
              Keine passenden Alben auf der JoniBox gefunden.
            </Text>
          ) : (
            <SimpleGrid cols={{ base: 1, md: 2, xl: 3 }} spacing="sm">
              {filteredBox.map((alb) => (
                <AlbumCard
                  key={alb.id}
                  id={alb.id}
                  titel={alb.titel}
                  interpret={alb.interpret}
                  mediaType={alb.media_type}
                  audiobook={alb.audiobook}
                  tagId={alb.tag_id}
                  trackCount={alb.track_count}
                  stationCount={alb.station_count}
                  fetchCoverFromBox={alb.has_cover}
                  onClick={() => setEditingAlbum(alb)}
                  actions={
                    <Button
                      size="compact-xs"
                      variant="light"
                      leftSection={<Edit size={12} />}
                      onClick={() => setEditingAlbum(alb)}
                    >
                      Bearbeiten
                    </Button>
                  }
                />
              ))}
            </SimpleGrid>
          )}
        </>
      ) : (
        <>
          <Card bg="#1B202B">
            <Group justify="space-between" wrap="wrap" gap="xs">
              <Group gap="xs" style={{ flex: 1 }}>
                <Select
                  size="xs"
                  w={220}
                  value={transferMode}
                  onChange={(v) => v && setTransferMode(v as 'auto' | 'rest' | 'smb')}
                  data={[
                    { value: 'auto', label: 'Automatisch (SMB / REST)' },
                    { value: 'rest', label: 'REST-API Upload' },
                    { value: 'smb', label: 'Direkter SMB-Transfer' }
                  ]}
                />
                <TextInput
                  size="xs"
                  value={smbShareRoot}
                  onChange={(e) => setSmbShareRoot(e.currentTarget.value)}
                  w={220}
                />
              </Group>
              <Button
                size="xs"
                disabled={!connected || prepared.every((p) => !p.tag_id.trim())}
                loading={busyPrepared}
                leftSection={<Send size={14} />}
                onClick={async () => {
                  setBusyPrepared(true)
                  try {
                    const results = await window.jonibox.media.deployAllPrepared(
                      transferMode,
                      smbShareRoot
                    )
                    const okCount = results.filter((r) => r.success).length
                    notifications.show({
                      title: 'Batch-Übertragung fertig',
                      message: `${okCount} von ${results.length} Alben übertragen.`,
                      color: okCount === results.length ? 'green' : 'orange'
                    })
                    void queryClient.invalidateQueries({ queryKey: ['library'] })
                  } finally {
                    setBusyPrepared(false)
                  }
                }}
              >
                Alle mit Kachel übertragen
              </Button>
            </Group>

            {busyPrepared && importProgress && (
              <Progress value={importProgress.progress * 100} animated mt="sm" />
            )}
          </Card>

          {prepared.length === 0 ? (
            <Text size="sm" c="dimmed">
              Noch keine Alben lokal im Offline-Vorrat gespeichert.
            </Text>
          ) : (
            <SimpleGrid cols={{ base: 1, md: 2, xl: 3 }} spacing="sm">
              {prepared.map((p) => (
                <AlbumCard
                  key={p.folder_name}
                  id={p.folder_name}
                  titel={p.titel}
                  interpret={p.interpret}
                  mediaType={p.media_type}
                  audiobook={p.audiobook}
                  tagId={p.tag_id}
                  trackCount={p.track_count}
                  stationCount={p.station_count}
                  initialCoverUrl={p.cover_data_url ?? null}
                  actions={
                    <>
                      <Button
                        size="compact-xs"
                        variant="subtle"
                        color="red"
                        leftSection={<Trash2 size={12} />}
                        onClick={() => {
                          modals.openConfirmModal({
                            title: 'Vorbereitetes Paket löschen?',
                            children: <Text size="sm">„{p.titel}“ lokal entfernen?</Text>,
                            labels: { confirm: 'Löschen', cancel: 'Abbrechen' },
                            confirmProps: { color: 'red' },
                            onConfirm: async () => {
                              await window.jonibox.media.deletePreparedAlbum(p.folder_name)
                              void queryClient.invalidateQueries({ queryKey: ['preparedAlbums'] })
                            }
                          })
                        }}
                      >
                        Löschen
                      </Button>
                      {p.media_type !== 'radio' && (
                        <Button
                          size="compact-xs"
                          variant="light"
                          leftSection={<Edit size={12} />}
                          onClick={async () => {
                            const detail = await window.jonibox.media.loadPreparedAlbumAsDetail(
                              p.folder_name
                            )
                            setDraftDetail(detail)
                            setActiveTab('discover')
                          }}
                        >
                          Bearbeiten
                        </Button>
                      )}
                      <Button
                        size="compact-xs"
                        disabled={!connected || !p.tag_id.trim() || busyPrepared}
                        leftSection={<Upload size={12} />}
                        onClick={() => void deployPrepared(p.folder_name)}
                      >
                        Übertragen
                      </Button>
                    </>
                  }
                />
              ))}
            </SimpleGrid>
          )}
        </>
      )}

      <AlbumEditorModal
        album={editingAlbum}
        lastUnknownTag={status?.last_unknown_tag ?? null}
        onClose={() => setEditingAlbum(null)}
        onSaved={() => void queryClient.invalidateQueries({ queryKey: ['library'] })}
      />
    </Stack>
  )
}
