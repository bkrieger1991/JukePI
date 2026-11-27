import {
  ActionIcon,
  Badge,
  Button,
  Card,
  Group,
  Image,
  Paper,
  Select,
  Stack,
  Text,
  TextInput
} from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { CheckCircle2, ImagePlus, Plus, Radio, Search, Tag, Trash2, Upload } from 'lucide-react'
import { useEffect, useState } from 'react'
import type { RadioStationEntry, RadioStationPreset } from '../../shared/types'

interface RadioBuilderPanelProps {
  connected: boolean
  lastUnknownTag: string | null
  transferMode: 'auto' | 'rest' | 'smb'
  smbShareRoot: string
  onFinished: () => void
}

export function RadioBuilderPanel({
  connected,
  lastUnknownTag,
  transferMode,
  smbShareRoot,
  onFinished
}: RadioBuilderPanelProps) {
  const [titel, setTitel] = useState('Kinder-Webradio')
  const [interpret, setInterpret] = useState('Webradio')
  const [tagId, setTagId] = useState('')
  const [coverDataUrl, setCoverDataUrl] = useState<string | null>(null)
  const [stations, setStations] = useState<RadioStationEntry[]>([])
  const [newName, setNewName] = useState('')
  const [newUrl, setNewUrl] = useState('')
  const [newSubtitle, setNewSubtitle] = useState('')

  const [searchQuery, setSearchQuery] = useState('')
  const [presets, setPresets] = useState<RadioStationPreset[]>([])
  const [searching, setSearching] = useState(false)
  const [testingUrl, setTestingUrl] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)

  useEffect(() => {
    void window.jonibox.media
      .searchRadioBrowser('', 'DE', 15)
      .then(setPresets)
      .catch(() => {})
  }, [])

  const handleSearch = async () => {
    setSearching(true)
    try {
      const res = await window.jonibox.media.searchRadioBrowser(searchQuery, 'DE', 15)
      setPresets(res)
    } catch (err) {
      notifications.show({
        title: 'Sendersuche fehlgeschlagen',
        message: err instanceof Error ? err.message : String(err),
        color: 'red'
      })
    } finally {
      setSearching(false)
    }
  }

  const addStation = (name: string, streamUrl: string, subtitle = '') => {
    const cleanUrl = streamUrl.trim()
    if (!cleanUrl.startsWith('http://') && !cleanUrl.startsWith('https://')) {
      notifications.show({
        title: 'Ungültige URL',
        message: 'Bitte eine gültige http:// oder https:// Stream-URL eingeben.',
        color: 'orange'
      })
      return
    }
    setStations((prev) => [...prev, { name: name.trim() || 'Webradio', stream_url: cleanUrl, subtitle }])
  }

  const testStream = async (url: string) => {
    setTestingUrl(url)
    try {
      const res = await window.jonibox.media.testRadioStream(url)
      notifications.show({
        title: res.ok ? 'Stream erreichbar' : 'Stream fehlgeschlagen',
        message: res.ok
          ? `${res.content_type || 'Audio'} • ${res.resolved_url}`
          : res.error_message || 'Stream nicht erreichbar',
        color: res.ok ? 'green' : 'red'
      })
    } finally {
      setTestingUrl(null)
    }
  }

  const handleDeploy = async (prepareOnly: boolean) => {
    if (!stations.length) {
      notifications.show({
        title: 'Kein Sender',
        message: 'Bitte mindestens einen Webradio-Sender zur Kachel hinzufügen.',
        color: 'orange'
      })
      return
    }
    setBusy(true)
    try {
      const req = {
        titel,
        interpret,
        tagId,
        stations,
        coverDataUrl,
        transferMode,
        smbShareRoot
      }
      const res = prepareOnly
        ? await window.jonibox.media.prepareRadioTile(req)
        : await window.jonibox.media.deployRadioTile(req)
      if (!res.success) {
        throw new Error(res.error_message || 'Radio-Kachel konnte nicht gespeichert werden.')
      }
      notifications.show({
        title: prepareOnly ? 'Lokal vorbereitet' : 'Auf JoniBox übertragen',
        message: `Radio-Kachel „${res.titel}“ (${res.station_count} Sender) fertig.`,
        color: 'green'
      })
      onFinished()
    } catch (err) {
      notifications.show({
        title: 'Fehler',
        message: err instanceof Error ? err.message : String(err),
        color: 'red'
      })
    } finally {
      setBusy(false)
    }
  }

  return (
    <Stack gap="md">
      <Card bg="#1B202B">
        <Group justify="space-between" mb="xs">
          <Group gap="xs">
            <Radio size={18} color="#38BDF8" />
            <Text fw={600}>Sender suchen & Vorlagen (Radio-Browser)</Text>
          </Group>
        </Group>

        <Group gap="xs" mb="sm">
          <TextInput
            size="xs"
            placeholder="Kinderradio, WDR Maus, Radio TEDDY …"
            value={searchQuery}
            onChange={(e) => setSearchQuery(e.currentTarget.value)}
            onKeyDown={(e) => {
              if (e.key === 'Enter') void handleSearch()
            }}
            style={{ flex: 1 }}
          />
          <Button
            size="xs"
            leftSection={<Search size={14} />}
            loading={searching}
            onClick={() => void handleSearch()}
          >
            Suchen
          </Button>
        </Group>

        <Stack gap={6} mah={220} style={{ overflowY: 'auto' }}>
          {presets.map((p) => (
            <Paper key={p.stationuuid + p.stream_url} withBorder p="xs" bg="#232A38">
              <Group justify="space-between" wrap="nowrap">
                <div style={{ minWidth: 0 }}>
                  <Text size="sm" fw={500} truncate>
                    {p.name}
                  </Text>
                  <Text size="xs" c="dimmed" truncate>
                    {[p.tags, p.codec, p.bitrate ? `${p.bitrate}k` : ''].filter(Boolean).join(' • ')}
                  </Text>
                </div>
                <Group gap="xs" wrap="nowrap">
                  <Button
                    size="compact-xs"
                    variant="subtle"
                    loading={testingUrl === p.stream_url}
                    onClick={() => void testStream(p.stream_url)}
                  >
                    Testen
                  </Button>
                  <Button
                    size="compact-xs"
                    variant="light"
                    leftSection={<Plus size={12} />}
                    onClick={() => addStation(p.name, p.stream_url, p.tags)}
                  >
                    Hinzufügen
                  </Button>
                </Group>
              </Group>
            </Paper>
          ))}
        </Stack>
      </Card>

      <Card bg="#1B202B">
        <Text fw={600} mb="sm">
          Radio-Kachel zusammenstellen
        </Text>

        <Group align="flex-start" gap="md" mb="md">
          <Stack align="center" gap="xs">
            <Paper
              w={110}
              h={110}
              bg="#232A38"
              withBorder
              style={{
                display: 'flex',
                alignItems: 'center',
                justifyContent: 'center',
                overflow: 'hidden'
              }}
            >
              {coverDataUrl ? (
                <Image src={coverDataUrl} w={110} h={110} fit="cover" />
              ) : (
                <Radio size={36} color="#38BDF8" />
              )}
            </Paper>
            <Button
              size="compact-xs"
              variant="light"
              leftSection={<ImagePlus size={12} />}
              onClick={async () => {
                const url = await window.jonibox.system.pickImageDataUrl()
                if (url) setCoverDataUrl(url)
              }}
            >
              Cover wählen
            </Button>
          </Stack>

          <Stack gap="xs" style={{ flex: 1 }}>
            <TextInput
              size="xs"
              label="Kachel-Titel"
              value={titel}
              onChange={(e) => setTitel(e.currentTarget.value)}
            />
            <TextInput
              size="xs"
              label="Untertitel / Beschreibung"
              value={interpret}
              onChange={(e) => setInterpret(e.currentTarget.value)}
            />
            <Group gap="xs" align="flex-end">
              <TextInput
                size="xs"
                label="NFC-Kachel-ID (optional zum Vorbereiten)"
                placeholder="z. B. 584191175012"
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
          </Stack>
        </Group>

        <Text size="xs" fw={600} mb={4}>
          Eigene Stream-URL manuell hinzufügen
        </Text>
        <Group gap="xs" mb="md">
          <TextInput
            size="xs"
            placeholder="Sendername"
            value={newName}
            onChange={(e) => setNewName(e.currentTarget.value)}
            w={160}
          />
          <TextInput
            size="xs"
            placeholder="https://.../stream.mp3"
            value={newUrl}
            onChange={(e) => setNewUrl(e.currentTarget.value)}
            style={{ flex: 1 }}
          />
          <TextInput
            size="xs"
            placeholder="Untertitel (optional)"
            value={newSubtitle}
            onChange={(e) => setNewSubtitle(e.currentTarget.value)}
            w={150}
          />
          <Button
            size="xs"
            variant="light"
            leftSection={<Plus size={14} />}
            onClick={() => {
              addStation(newName, newUrl, newSubtitle)
              setNewName('')
              setNewUrl('')
              setNewSubtitle('')
            }}
          >
            Hinzufügen
          </Button>
        </Group>

        <Stack gap={6} mb="md">
          {stations.length === 0 ? (
            <Text size="xs" c="dimmed">
              Noch keine Sender hinzugefügt. Wähle oben Sender aus oder gib eine URL ein.
            </Text>
          ) : (
            stations.map((s, idx) => (
              <Paper key={`${s.stream_url}-${idx}`} withBorder p="xs" bg="#232A38">
                <Group justify="space-between" wrap="nowrap">
                  <div style={{ minWidth: 0 }}>
                    <Group gap="xs">
                      <Badge size="xs">{idx + 1}</Badge>
                      <Text size="sm" fw={500} truncate>
                        {s.name}
                      </Text>
                    </Group>
                    <Text size="xs" c="dimmed" truncate>
                      {s.stream_url}
                    </Text>
                  </div>
                  <Group gap="xs">
                    <Button
                      size="compact-xs"
                      variant="subtle"
                      loading={testingUrl === s.stream_url}
                      onClick={() => void testStream(s.stream_url)}
                    >
                      Test
                    </Button>
                    <ActionIcon
                      size="sm"
                      color="red"
                      variant="subtle"
                      onClick={() => setStations((prev) => prev.filter((_, i) => i !== idx))}
                    >
                      <Trash2 size={14} />
                    </ActionIcon>
                  </Group>
                </Group>
              </Paper>
            ))
          )}
        </Stack>

        <Group justify="flex-end" gap="xs">
          <Button
            variant="light"
            loading={busy}
            onClick={() => void handleDeploy(true)}
          >
            Lokal vorbereiten
          </Button>
          <Button
            leftSection={<Upload size={16} />}
            loading={busy}
            disabled={!connected}
            onClick={() => void handleDeploy(false)}
          >
            Auf JoniBox übertragen
          </Button>
        </Group>
      </Card>
    </Stack>
  )
}
