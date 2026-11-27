import {
  Alert,
  Badge,
  Box,
  Button,
  Card,
  Chip,
  Divider,
  Group,
  Image,
  Modal,
  Paper,
  Stack,
  Switch,
  Text,
  TextInput,
  Title
} from '@mantine/core'
import { modals } from '@mantine/modals'
import { notifications } from '@mantine/notifications'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { Disc3, Edit, Nfc, Radio, RefreshCw, RotateCcw, Save, Trash2, Upload, Zap } from 'lucide-react'
import { useEffect, useMemo, useRef, useState } from 'react'
import { api, ApiError, buildCoverUrl } from '../api'
import type { LibraryAlbum } from '../types'

interface NdefReaderLike {
  scan: (options?: { signal?: AbortSignal }) => Promise<void>
  onreading: ((ev: { serialNumber?: string }) => void) | null
}

function formatProgressTime(seconds: number): string {
  const total = Math.max(0, Math.floor(Number(seconds || 0)))
  const mins = Math.floor(total / 60)
  const secs = total % 60
  return `${String(mins).padStart(2, '0')}:${String(secs).padStart(2, '0')}`
}

function formatMinutesDe(seconds: number): string {
  const total = Math.max(0, Math.round(Number(seconds || 0)))
  if (total < 60) return `${total} Sek.`
  const mins = Math.round(total / 60)
  if (mins < 60) return `${mins} Min.`
  const hrs = Math.floor(mins / 60)
  const rem = mins % 60
  return rem ? `${hrs} Std. ${rem} Min.` : `${hrs} Std.`
}

export function LibraryView({ onRefreshStatus }: { onRefreshStatus: () => void }) {
  const queryClient = useQueryClient()
  const { data: libRes, isFetching } = useQuery({
    queryKey: ['pwa-library'],
    queryFn: () => api.getLibrary()
  })
  const albums = libRes?.albums ?? []

  const [search, setSearch] = useState('')
  const [filter, setFilter] = useState<'all' | 'unassigned' | 'album' | 'audiobook' | 'radio'>('all')

  // Edit modal state
  const [editing, setEditing] = useState<LibraryAlbum | null>(null)
  const [titel, setTitel] = useState('')
  const [interpret, setInterpret] = useState('')
  const [audiobook, setAudiobook] = useState(false)
  const [tagId, setTagId] = useState('')
  const [nfcStatus, setNfcStatus] = useState('')
  const [statsText, setStatsText] = useState('📊 Lade Hörstatistik …')
  const [saving, setSaving] = useState(false)
  const [scanningWebNfc, setScanningWebNfc] = useState(false)
  const [pollingBoxTag, setPollingBoxTag] = useState(false)

  const coverInputRef = useRef<HTMLInputElement | null>(null)
  const nfcAbortRef = useRef<AbortController | null>(null)
  const pollTimerRef = useRef<number | null>(null)

  const supportsWebNfc = typeof window !== 'undefined' && 'NDEFReader' in window

  const stopScanners = () => {
    if (nfcAbortRef.current) {
      nfcAbortRef.current.abort()
      nfcAbortRef.current = null
    }
    if (pollTimerRef.current !== null) {
      window.clearInterval(pollTimerRef.current)
      pollTimerRef.current = null
    }
    setScanningWebNfc(false)
    setPollingBoxTag(false)
  }

  useEffect(() => () => stopScanners(), [])

  const unassignedCount = useMemo(() => albums.filter((a) => !a.tag_id).length, [albums])

  const filtered = useMemo(() => {
    const q = search.trim().toLowerCase()
    return albums.filter((alb) => {
      if (filter === 'unassigned' && alb.tag_id) return false
      if (filter === 'radio' && alb.media_type !== 'radio') return false
      if (filter === 'audiobook' && (!alb.audiobook || alb.media_type === 'radio')) return false
      if (filter === 'album' && (alb.audiobook || alb.media_type === 'radio')) return false
      if (!q) return true
      return (
        (alb.titel || '').toLowerCase().includes(q) ||
        (alb.interpret || '').toLowerCase().includes(q) ||
        (alb.tag_id || '').toLowerCase().includes(q)
      )
    })
  }, [albums, filter, search])

  const openEditModal = (alb: LibraryAlbum, autoStartNfc = false) => {
    stopScanners()
    setEditing(alb)
    setTitel(alb.titel || alb.folder || '')
    setInterpret(alb.interpret || '')
    setAudiobook(Boolean(alb.audiobook))
    setTagId(alb.tag_id || '')
    setNfcStatus(
      supportsWebNfc
        ? 'Tipp: Halte eine leere NFC-Kachel direkt an die Rückseite deines Handys.'
        : 'Hinweis: Auf diesem Gerät Kachel auf die JoniBox legen oder Seriennummer einfügen.'
    )
    setStatsText('📊 Lade Hörstatistik …')

    const albumId = alb.id || alb.folder
    void api
      .getAlbumStatistics(albumId)
      .then((res) => {
        const s = res.album_stats ?? {}
        setStatsText(
          `📊 ${s.play_count ?? 0}× gestartet • ${s.completed_count ?? 0}× komplett • ${formatMinutesDe(s.total_listen_seconds ?? 0)}`
        )
      })
      .catch(() => setStatsText('📊 Keine Statistik verfügbar'))

    if (autoStartNfc) {
      if (supportsWebNfc) void startWebNfcScan()
      else startBoxTapPolling()
    }
  }

  const startWebNfcScan = async () => {
    if (!supportsWebNfc) return
    stopScanners()
    try {
      const NdefCtor = (window as unknown as { NDEFReader: new () => NdefReaderLike }).NDEFReader
      const ndef = new NdefCtor()
      const ctrl = new AbortController()
      nfcAbortRef.current = ctrl
      setScanningWebNfc(true)
      setNfcStatus('📡 Bitte NFC-Kachel jetzt ans Handy halten …')
      await ndef.scan({ signal: ctrl.signal })
      ndef.onreading = (ev) => {
        const serial = String(ev.serialNumber || '').trim()
        if (serial) {
          setTagId(serial)
          setNfcStatus(`✓ Kachel erkannt: ${serial}`)
          stopScanners()
        }
      }
    } catch (err) {
      setScanningWebNfc(false)
      setNfcStatus(`✗ Web NFC fehlgeschlagen: ${err instanceof Error ? err.message : String(err)}`)
    }
  }

  const startBoxTapPolling = () => {
    stopScanners()
    setPollingBoxTag(true)
    setNfcStatus('⚡ Lege jetzt eine leere NFC-Kachel auf die JoniBox …')
    const initialTag = tagId
    pollTimerRef.current = window.setInterval(async () => {
      try {
        const res = await api.getLastUnknownTag()
        const found = String(res.tag_id || '').trim()
        if (found && found !== initialTag) {
          setTagId(found)
          setNfcStatus(`✓ Kachel von JoniBox erkannt: ${found}`)
          stopScanners()
        }
      } catch {
        // ignore transient poll error
      }
    }, 1200)
  }

  const handleSave = async (forceReassign = false) => {
    if (!editing) return
    const albumId = editing.id || editing.folder
    setSaving(true)
    try {
      await api.updateAlbum(albumId, {
        titel: titel.trim(),
        interpret: interpret.trim(),
        tag_id: tagId.trim(),
        force_reassign: forceReassign,
        ...(editing.media_type !== 'radio' ? { audiobook } : {})
      })
      notifications.show({ title: 'Gespeichert', message: `„${titel}“ aktualisiert.`, color: 'green' })
      stopScanners()
      setEditing(null)
      void queryClient.invalidateQueries({ queryKey: ['pwa-library'] })
      onRefreshStatus()
    } catch (err) {
      if (err instanceof ApiError && err.status === 409 && !forceReassign) {
        modals.openConfirmModal({
          title: 'Kachel bereits zugewiesen',
          children: <Text size="sm">{err.message} Trotzdem neu zuweisen?</Text>,
          labels: { confirm: 'Neu zuweisen', cancel: 'Abbrechen' },
          onConfirm: () => void handleSave(true)
        })
      } else {
        notifications.show({
          title: 'Speichern fehlgeschlagen',
          message: err instanceof Error ? err.message : String(err),
          color: 'red'
        })
      }
    } finally {
      setSaving(false)
    }
  }

  return (
    <Stack gap="sm">
      <Card bg="#1B202B">
        <Group justify="space-between" mb="xs">
          <Title order={5}>📚 Bibliothek</Title>
          <Button
            size="xs"
            variant="light"
            loading={isFetching}
            leftSection={<RefreshCw size={13} />}
            onClick={async () => {
              await api.rescanLibrary()
              void queryClient.invalidateQueries({ queryKey: ['pwa-library'] })
              onRefreshStatus()
            }}
          >
            Neu einlesen
          </Button>
        </Group>

        <TextInput
          type="search"
          placeholder="Suchen nach Titel, Interpret oder Kachel-ID …"
          value={search}
          onChange={(e) => setSearch(e.currentTarget.value)}
          mb="xs"
        />

        <Chip.Group
          value={filter}
          onChange={(val) => setFilter((val as typeof filter) || 'all')}
        >
          <Group gap={6}>
            <Chip value="all" size="xs">
              Alle
            </Chip>
            <Chip value="unassigned" size="xs" color="orange">
              ⚠️ Ohne Kachel ({unassignedCount})
            </Chip>
            <Chip value="album" size="xs">
              🎵 Alben
            </Chip>
            <Chip value="audiobook" size="xs">
              📖 Hörbücher
            </Chip>
            <Chip value="radio" size="xs">
              📻 Radio
            </Chip>
          </Group>
        </Chip.Group>

        {unassignedCount > 0 && filter !== 'unassigned' && (
          <Alert
            color="orange"
            mt="xs"
            style={{ cursor: 'pointer' }}
            onClick={() => setFilter('unassigned')}
          >
            ⚠️ {unassignedCount} {unassignedCount === 1 ? 'Upload wartet' : 'Uploads warten'} noch auf eine NFC-Kachel →
          </Alert>
        )}
      </Card>

      {filtered.length === 0 ? (
        <Text size="sm" c="dimmed" ta="center" py="md">
          Keine passenden Kacheln gefunden.
        </Text>
      ) : (
        filtered.map((alb) => {
          const albumId = alb.id || alb.folder
          const isRadio = alb.media_type === 'radio'
          const countInfo = isRadio
            ? `${Math.max(1, alb.station_count || 1)} Sender`
            : `${alb.track_count || 0} Titel`
          const hasProgress =
            !isRadio &&
            alb.audiobook &&
            (Number(alb.saved_track_index || 0) > 0 || Number(alb.saved_time_pos || 0) > 0)

          return (
            <Card
              key={albumId}
              bg="#1B202B"
              padding="sm"
              style={{ cursor: 'pointer' }}
              onClick={() => openEditModal(alb)}
            >
              <Group wrap="nowrap" align="flex-start" gap="sm">
                <Box
                  w={64}
                  h={64}
                  style={{
                    borderRadius: 8,
                    overflow: 'hidden',
                    backgroundColor: '#232A38',
                    flexShrink: 0,
                    display: 'flex',
                    alignItems: 'center',
                    justifyContent: 'center'
                  }}
                >
                  {alb.has_cover ? (
                    <Image
                      src={buildCoverUrl(albumId, alb.cover_url || '')}
                      w={64}
                      h={64}
                      fit="cover"
                      alt={alb.titel}
                    />
                  ) : isRadio ? (
                    <Radio size={26} color="#38BDF8" />
                  ) : (
                    <Disc3 size={26} color="#2B7DE9" />
                  )}
                </Box>
                <div style={{ flex: 1, minWidth: 0 }}>
                  <Group justify="space-between" wrap="nowrap" gap={4}>
                    <Text fw={700} size="sm" truncate>
                      {alb.titel || alb.folder}
                    </Text>
                    <Badge size="xs" variant="light" color={isRadio ? 'cyan' : alb.audiobook ? 'grape' : 'blue'}>
                      {isRadio ? 'Radio' : alb.audiobook ? 'Hörbuch' : 'Album'}
                    </Badge>
                  </Group>
                  <Text size="xs" c="dimmed" truncate>
                    {alb.interpret || ''}
                  </Text>
                  <Text size="xs" c="dimmed" mt={2}>
                    {countInfo}
                    {hasProgress
                      ? ` • 🔖 Kap. ${Number(alb.saved_track_index || 0) + 1} (${formatProgressTime(alb.saved_time_pos)})`
                      : ''}
                  </Text>
                </div>
              </Group>

              <Group justify="space-between" mt="xs" onClick={(e) => e.stopPropagation()}>
                <Badge size="sm" variant="light" color={alb.tag_id ? 'green' : 'orange'}>
                  {alb.tag_id ? `🏷️ ${alb.tag_id}` : '⚠️ Keine Kachel'}
                </Badge>
                <Group gap="xs">
                  {!alb.tag_id && (
                    <Button
                      size="compact-xs"
                      color="orange"
                      variant="light"
                      onClick={() => openEditModal(alb, true)}
                    >
                      📡 Zuweisen
                    </Button>
                  )}
                  <Button
                    size="compact-xs"
                    variant="light"
                    leftSection={<Edit size={12} />}
                    onClick={() => openEditModal(alb)}
                  >
                    Bearbeiten
                  </Button>
                </Group>
              </Group>
            </Card>
          )
        })
      )}

      <Modal
        opened={Boolean(editing)}
        onClose={() => {
          stopScanners()
          setEditing(null)
        }}
        title="✏️ Kachel bearbeiten"
      >
        {editing && (
          <Stack gap="sm">
            <Group wrap="nowrap">
              <Box
                w={72}
                h={72}
                style={{
                  borderRadius: 8,
                  overflow: 'hidden',
                  backgroundColor: '#232A38',
                  flexShrink: 0,
                  display: 'flex',
                  alignItems: 'center',
                  justifyContent: 'center'
                }}
              >
                {editing.has_cover ? (
                  <Image
                    src={buildCoverUrl(editing.id || editing.folder, editing.cover_url || '')}
                    w={72}
                    h={72}
                    fit="cover"
                  />
                ) : (
                  <Disc3 size={28} color="#2B7DE9" />
                )}
              </Box>
              <div style={{ flex: 1, minWidth: 0 }}>
                <Text fw={700} size="sm" truncate>
                  {editing.titel || editing.folder}
                </Text>
                <input
                  ref={coverInputRef}
                  type="file"
                  accept="image/*"
                  style={{ display: 'none' }}
                  onChange={async (e) => {
                    const file = e.currentTarget.files?.[0]
                    if (!file) return
                    await api.uploadAlbumCover(editing.id || editing.folder, file)
                    notifications.show({ title: 'Cover aktualisiert', message: 'Neues Cover gespeichert.', color: 'green' })
                    void queryClient.invalidateQueries({ queryKey: ['pwa-library'] })
                  }}
                />
                <Button
                  size="compact-xs"
                  variant="light"
                  mt="xs"
                  leftSection={<Upload size={12} />}
                  onClick={() => coverInputRef.current?.click()}
                >
                  Cover ändern
                </Button>
              </div>
            </Group>

            <TextInput label="Titel" value={titel} onChange={(e) => setTitel(e.currentTarget.value)} />
            <TextInput
              label={editing.media_type === 'radio' ? 'Untertitel / Senderinfo' : 'Interpret / Sprecher'}
              value={interpret}
              onChange={(e) => setInterpret(e.currentTarget.value)}
            />

            {editing.media_type !== 'radio' && (
              <Switch
                label="📖 Als Hörbuch markieren (Fortschritt speichern)"
                checked={audiobook}
                onChange={(e) => setAudiobook(e.currentTarget.checked)}
              />
            )}

            <Divider label="📡 NFC-Kachel zuweisen" />
            <Group gap="xs" align="flex-end">
              <TextInput
                placeholder="Noch keine Kachel zugewiesen"
                value={tagId}
                onChange={(e) => setTagId(e.currentTarget.value)}
                style={{ flex: 1 }}
              />
              <Button size="xs" variant="subtle" color="gray" onClick={() => setTagId('')}>
                Lösen
              </Button>
            </Group>

            <Group gap="xs">
              {supportsWebNfc && (
                <Button
                  size="xs"
                  variant="light"
                  loading={scanningWebNfc}
                  leftSection={<Nfc size={14} />}
                  onClick={() => void startWebNfcScan()}
                >
                  Ans Handy halten
                </Button>
              )}
              <Button
                size="xs"
                color="orange"
                variant="light"
                loading={pollingBoxTag}
                leftSection={<Zap size={14} />}
                onClick={startBoxTapPolling}
              >
                Auf JoniBox legen
              </Button>
            </Group>
            <Text size="xs" c="dimmed">
              {nfcStatus}
            </Text>

            <Paper p="xs" bg="#232A38">
              <Text size="xs">{statsText}</Text>
            </Paper>

            {editing.media_type !== 'radio' && (
              <Button
                size="xs"
                variant="subtle"
                color="orange"
                leftSection={<RotateCcw size={13} />}
                onClick={async () => {
                  await api.resetAlbumProgress(editing.id || editing.folder)
                  notifications.show({
                    title: 'Zurückgesetzt',
                    message: 'Hörbuch-Fortschritt zurückgesetzt.',
                    color: 'green'
                  })
                  void queryClient.invalidateQueries({ queryKey: ['pwa-library'] })
                }}
              >
                Hörbuch-Fortschritt zurücksetzen
              </Button>
            )}

            <Group justify="space-between" mt="xs">
              <Button
                color="red"
                variant="light"
                leftSection={<Trash2 size={15} />}
                onClick={() => {
                  modals.openConfirmModal({
                    title: 'Kachel löschen?',
                    children: <Text size="sm">„{editing.titel}“ dauerhaft löschen?</Text>,
                    labels: { confirm: 'Löschen', cancel: 'Abbrechen' },
                    confirmProps: { color: 'red' },
                    onConfirm: async () => {
                      await api.deleteAlbum(editing.id || editing.folder)
                      stopScanners()
                      setEditing(null)
                      void queryClient.invalidateQueries({ queryKey: ['pwa-library'] })
                    }
                  })
                }}
              >
                Löschen
              </Button>
              <Button
                color="green"
                loading={saving}
                leftSection={<Save size={15} />}
                onClick={() => void handleSave(false)}
              >
                Speichern
              </Button>
            </Group>
          </Stack>
        )}
      </Modal>
    </Stack>
  )
}
