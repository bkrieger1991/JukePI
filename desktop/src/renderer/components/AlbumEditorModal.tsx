import {
  ActionIcon,
  Badge,
  Button,
  Checkbox,
  Divider,
  Group,
  Image,
  Modal,
  Paper,
  Stack,
  Switch,
  Text,
  TextInput
} from '@mantine/core'
import { modals } from '@mantine/modals'
import { notifications } from '@mantine/notifications'
import { Disc3, ImagePlus, Plus, Radio, RotateCcw, Save, Search, Tag, Trash2 } from 'lucide-react'
import { useEffect, useState } from 'react'
import type { LibraryAlbum, RadioStationEntry } from '../../shared/types'

interface AlbumEditorModalProps {
  album: LibraryAlbum | null
  lastUnknownTag: string | null
  onClose: () => void
  onSaved: () => void
}

export function AlbumEditorModal({
  album,
  lastUnknownTag,
  onClose,
  onSaved
}: AlbumEditorModalProps) {
  const [titel, setTitel] = useState('')
  const [interpret, setInterpret] = useState('')
  const [tagId, setTagId] = useState('')
  const [forceReassign, setForceReassign] = useState(false)
  const [audiobook, setAudiobook] = useState(false)
  const [tracks, setTracks] = useState<Array<{ filename: string; title: string; track_number: number }>>([])
  const [stations, setStations] = useState<RadioStationEntry[]>([])
  const [coverDataUrl, setCoverDataUrl] = useState<string | null>(null)
  const [pendingCoverDataUrl, setPendingCoverDataUrl] = useState<string | null>(null)
  const [saving, setSaving] = useState(false)

  useEffect(() => {
    if (!album) return
    setTitel(album.titel || '')
    setInterpret(album.interpret || '')
    setTagId(album.tag_id || '')
    setForceReassign(false)
    setAudiobook(Boolean(album.audiobook))
    setTracks(
      (album.tracks || []).map((t, idx) => ({
        filename: t.filename,
        title: t.title,
        track_number: t.track_number || idx + 1
      }))
    )
    setStations(album.stations ? [...album.stations] : [])
    setCoverDataUrl(null)
    setPendingCoverDataUrl(null)

    void window.jonibox.transport.getAlbumCoverDataUrl(album.id).then((url) => {
      if (url) setCoverDataUrl(url)
    })
  }, [album])

  if (!album) return null
  const isRadio = album.media_type === 'radio'

  const handleSave = async () => {
    setSaving(true)
    try {
      await window.jonibox.transport.updateAlbum(album.id, {
        titel,
        interpret,
        tag_id: tagId.trim(),
        force_reassign: forceReassign,
        audiobook: isRadio ? false : audiobook,
        ...(isRadio
          ? {
              stations,
              stream_url: stations[0]?.stream_url || ''
            }
          : { tracks })
      })
      if (pendingCoverDataUrl) {
        await window.jonibox.transport.uploadAlbumCover(album.id, pendingCoverDataUrl)
      }
      notifications.show({
        title: 'Gespeichert',
        message: `„${titel}“ wurde aktualisiert.`,
        color: 'green'
      })
      onSaved()
      onClose()
    } catch (err) {
      notifications.show({
        title: 'Speichern fehlgeschlagen',
        message: err instanceof Error ? err.message : String(err),
        color: 'red'
      })
    } finally {
      setSaving(false)
    }
  }

  const handleDelete = () => {
    modals.openConfirmModal({
      title: 'Kachel / Album löschen?',
      children: (
        <Text size="sm">
          Möchtest du „{album.titel}“ wirklich dauerhaft von der JoniBox löschen?
        </Text>
      ),
      labels: { confirm: 'Endgültig löschen', cancel: 'Abbrechen' },
      confirmProps: { color: 'red' },
      onConfirm: async () => {
        const ok = await window.jonibox.transport.deleteAlbum(album.id)
        if (ok) {
          notifications.show({
            title: 'Gelöscht',
            message: `„${album.titel}“ wurde entfernt.`,
            color: 'green'
          })
          onSaved()
          onClose()
        }
      }
    })
  }

  return (
    <Modal
      opened={Boolean(album)}
      onClose={onClose}
      title={`Kachel bearbeiten – ${album.titel}`}
      size="lg"
    >
      <Stack gap="md">
        <Group align="flex-start" gap="md">
          <Stack align="center" gap="xs">
            <Paper
              w={128}
              h={128}
              bg="#232A38"
              withBorder
              style={{
                display: 'flex',
                alignItems: 'center',
                justifyContent: 'center',
                overflow: 'hidden'
              }}
            >
              {pendingCoverDataUrl || coverDataUrl ? (
                <Image src={pendingCoverDataUrl || coverDataUrl} w={128} h={128} fit="cover" />
              ) : isRadio ? (
                <Radio size={36} color="#38BDF8" />
              ) : (
                <Disc3 size={36} color="#2B7DE9" />
              )}
            </Paper>
            <Button
              size="compact-xs"
              variant="light"
              leftSection={<ImagePlus size={12} />}
              onClick={async () => {
                const url = await window.jonibox.system.pickImageDataUrl()
                if (url) setPendingCoverDataUrl(url)
              }}
            >
              Bild wählen
            </Button>
            <Button
              size="compact-xs"
              variant="subtle"
              leftSection={<Search size={12} />}
              onClick={async () => {
                const url = await window.jonibox.media.lookupCoverOnline(titel, interpret)
                if (url) setPendingCoverDataUrl(url)
                else {
                  notifications.show({
                    title: 'Kein Cover gefunden',
                    message: 'Online-Suche lieferte kein Cover.',
                    color: 'orange'
                  })
                }
              }}
            >
              Cover suchen
            </Button>
          </Stack>

          <Stack gap="xs" style={{ flex: 1 }}>
            <TextInput label="Titel" size="xs" value={titel} onChange={(e) => setTitel(e.currentTarget.value)} />
            <TextInput
              label="Interpret / Untertitel"
              size="xs"
              value={interpret}
              onChange={(e) => setInterpret(e.currentTarget.value)}
            />
            {!isRadio && (
              <Group justify="space-between" mt="xs">
                <Switch
                  label="Als Hörbuch behandeln (Position merken)"
                  checked={audiobook}
                  onChange={(e) => setAudiobook(e.currentTarget.checked)}
                />
                {audiobook && (
                  <Button
                    size="compact-xs"
                    variant="subtle"
                    color="orange"
                    leftSection={<RotateCcw size={12} />}
                    onClick={async () => {
                      await window.jonibox.transport.resetAlbumProgress(album.id)
                      notifications.show({
                        title: 'Zurückgesetzt',
                        message: 'Hörbuch-Fortschritt wurde auf 00:00 gesetzt.',
                        color: 'green'
                      })
                      onSaved()
                    }}
                  >
                    Fortschritt zurücksetzen
                  </Button>
                )}
              </Group>
            )}
          </Stack>
        </Group>

        <Divider label="NFC-Kachel-Zuweisung" />
        <Group gap="xs" align="flex-end">
          <TextInput
            label="NFC-Tag-ID"
            size="xs"
            value={tagId}
            onChange={(e) => setTagId(e.currentTarget.value)}
            style={{ flex: 1 }}
          />
          <Button
            size="xs"
            variant="light"
            disabled={!lastUnknownTag}
            leftSection={<Tag size={14} />}
            onClick={() => lastUnknownTag && setTagId(lastUnknownTag)}
          >
            Unbekannte Kachel übernehmen
          </Button>
        </Group>
        <Checkbox
          size="xs"
          label="Bestehende Kachel-Zuweisung erzwingen (falls ID schon vergeben)"
          checked={forceReassign}
          onChange={(e) => setForceReassign(e.currentTarget.checked)}
        />

        {isRadio ? (
          <>
            <Divider label="Webradio-Sender" />
            <Stack gap="xs" mah={200} style={{ overflowY: 'auto' }}>
              {stations.map((st, idx) => (
                <Group key={idx} gap="xs" wrap="nowrap">
                  <Badge size="xs">{idx + 1}</Badge>
                  <TextInput
                    size="xs"
                    placeholder="Name"
                    value={st.name}
                    onChange={(e) =>
                      setStations((prev) =>
                        prev.map((item, i) => (i === idx ? { ...item, name: e.currentTarget.value } : item))
                      )
                    }
                    w={150}
                  />
                  <TextInput
                    size="xs"
                    placeholder="Stream-URL"
                    value={st.stream_url}
                    onChange={(e) =>
                      setStations((prev) =>
                        prev.map((item, i) =>
                          i === idx ? { ...item, stream_url: e.currentTarget.value } : item
                        )
                      )
                    }
                    style={{ flex: 1 }}
                  />
                  <ActionIcon
                    size="sm"
                    color="red"
                    variant="subtle"
                    onClick={() => setStations((prev) => prev.filter((_, i) => i !== idx))}
                  >
                    <Trash2 size={14} />
                  </ActionIcon>
                </Group>
              ))}
            </Stack>
            <Button
              size="xs"
              variant="subtle"
              leftSection={<Plus size={14} />}
              onClick={() =>
                setStations((prev) => [...prev, { name: 'Neuer Sender', stream_url: '', subtitle: '' }])
              }
            >
              Sender hinzufügen
            </Button>
          </>
        ) : (
          <>
            <Divider label={`Titel (${tracks.length})`} />
            <Stack gap={4} mah={200} style={{ overflowY: 'auto' }}>
              {tracks.map((trk, idx) => (
                <Group key={trk.filename} gap="xs" wrap="nowrap">
                  <Badge size="xs" w={32}>
                    {trk.track_number}
                  </Badge>
                  <TextInput
                    size="xs"
                    value={trk.title}
                    onChange={(e) =>
                      setTracks((prev) =>
                        prev.map((t, i) => (i === idx ? { ...t, title: e.currentTarget.value } : t))
                      )
                    }
                    style={{ flex: 1 }}
                  />
                </Group>
              ))}
            </Stack>
          </>
        )}

        <Group justify="space-between" mt="sm">
          <Button
            color="red"
            variant="light"
            leftSection={<Trash2 size={16} />}
            onClick={handleDelete}
          >
            Löschen
          </Button>
          <Group gap="xs">
            <Button variant="subtle" onClick={onClose}>
              Abbrechen
            </Button>
            <Button
              leftSection={<Save size={16} />}
              loading={saving}
              onClick={() => void handleSave()}
            >
              Speichern
            </Button>
          </Group>
        </Group>
      </Stack>
    </Modal>
  )
}
