import {
  Alert,
  Avatar,
  Badge,
  Button,
  Card,
  Group,
  Image,
  Paper,
  Progress,
  SegmentedControl,
  Select,
  SimpleGrid,
  Stack,
  Switch,
  Tabs,
  Text,
  TextInput
} from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { useQueryClient } from '@tanstack/react-query'
import {
  ArrowLeft,
  Disc3,
  FolderOpen,
  ImagePlus,
  Link2,
  Music,
  Podcast,
  Radio,
  RotateCcw,
  Search,
  Square,
  Tag,
  Upload
} from 'lucide-react'
import { useEffect, useState } from 'react'
import type {
  AlbumDetail,
  AlbumSearchResult,
  ArtistSearchResult
} from '../../shared/types'
import { AlbumCard } from '../components/AlbumCard'
import { RadioBuilderPanel } from '../components/RadioBuilderPanel'
import { TrackListEditor, type TrackUiState } from '../components/TrackListEditor'
import { useStatusQuery } from '../hooks/useJoniBox'
import { useConnectionStore } from '../store/connectionStore'

export function MediaDiscoveryView() {
  const queryClient = useQueryClient()
  const connected = useConnectionStore((s) => s.connected)
  const importProgress = useConnectionStore((s) => s.importProgress)
  const importActive = useConnectionStore((s) => s.importActive)
  const setImportProgress = useConnectionStore((s) => s.setImportProgress)
  const draftDetail = useConnectionStore((s) => s.draftDetail)
  const setDraftDetail = useConnectionStore((s) => s.setDraftDetail)
  const { data: status } = useStatusQuery()

  const [sourceTab, setSourceTab] = useState<string>('music')
  const [musicQuery, setMusicQuery] = useState('')
  const [musicType, setMusicType] = useState<'album' | 'artist' | 'playlist'>('album')
  const [musicAlbums, setMusicAlbums] = useState<AlbumSearchResult[]>([])
  const [musicArtists, setMusicArtists] = useState<ArtistSearchResult[]>([])
  const [selectedArtistName, setSelectedArtistName] = useState<string | null>(null)

  const [audioQuery, setAudioQuery] = useState('')
  const [audioSource, setAudioSource] = useState('all')
  const [audioResults, setAudioResults] = useState<AlbumSearchResult[]>([])
  const [audioWarnings, setAudioWarnings] = useState<string[]>([])

  const [linkUrl, setLinkUrl] = useState('')
  const [localFolder, setLocalFolder] = useState('')
  const [searching, setSearching] = useState(false)

  // Stage 2: Detail & Import
  const [detail, setDetail] = useState<AlbumDetail | null>(null)
  const [titel, setTitel] = useState('')
  const [interpret, setInterpret] = useState('')
  const [tagId, setTagId] = useState('')
  const [audiobook, setAudiobook] = useState(false)
  const [chapterSplit, setChapterSplit] = useState(true)
  const [trackStates, setTrackStates] = useState<Record<number, TrackUiState>>({})
  const [transferMode, setTransferMode] = useState<'auto' | 'rest' | 'smb'>('auto')
  const [smbShareRoot, setSmbShareRoot] = useState('\\\\jonibox\\Musik')

  useEffect(() => {
    void window.jonibox.system.getDefaultPaths().then((p) => {
      if (p.smbShareRoot) setSmbShareRoot(p.smbShareRoot)
    })
  }, [])

  const applyDetail = (d: AlbumDetail) => {
    setDetail(d)
    setTitel(d.title)
    setInterpret(d.artist)
    setTagId(d.tag_id || '')
    setAudiobook(d.audiobook_default)
    setChapterSplit(d.chapter_split_enabled)
    const initialStates: Record<number, TrackUiState> = {}
    for (const trk of d.tracks) {
      initialStates[trk.track_number] = { included: trk.is_available, status: '' }
    }
    setTrackStates(initialStates)
    setImportProgress(null, false)
  }

  useEffect(() => {
    if (draftDetail) {
      applyDetail(draftDetail)
      setDraftDetail(null)
    }
  }, [draftDetail, setDraftDetail])

  // Sync per-track progress updates into trackStates
  useEffect(() => {
    if (!importProgress?.track_number || !importProgress.track_status) return
    const trkNum = importProgress.track_number
    setTrackStates((prev) => ({
      ...prev,
      [trkNum]: {
        included: prev[trkNum]?.included ?? true,
        status: importProgress.track_status as TrackUiState['status'],
        error: importProgress.track_error
      }
    }))
  }, [importProgress])

  const runMusicSearch = async () => {
    if (!musicQuery.trim()) return
    setSearching(true)
    setSelectedArtistName(null)
    try {
      const res = await window.jonibox.media.searchMusic(musicQuery, musicType, 20)
      setMusicAlbums(res.albums)
      setMusicArtists(res.artists)
    } catch (err) {
      notifications.show({
        title: 'Musik-Suche fehlgeschlagen',
        message: err instanceof Error ? err.message : String(err),
        color: 'red'
      })
    } finally {
      setSearching(false)
    }
  }

  const openArtist = async (artist: ArtistSearchResult) => {
    setSearching(true)
    try {
      const albums = await window.jonibox.media.getArtistAlbums(artist.artist_id, true)
      setMusicAlbums(albums)
      setSelectedArtistName(artist.name)
    } catch (err) {
      notifications.show({
        title: 'Künstler konnte nicht geladen werden',
        message: err instanceof Error ? err.message : String(err),
        color: 'red'
      })
    } finally {
      setSearching(false)
    }
  }

  const runAudioSearch = async () => {
    if (!audioQuery.trim()) return
    setSearching(true)
    try {
      const res = await window.jonibox.media.searchAudiobooks(audioQuery, audioSource, 15)
      setAudioResults(res.results)
      setAudioWarnings(res.warnings)
    } catch (err) {
      notifications.show({
        title: 'Hörspiel-Suche fehlgeschlagen',
        message: err instanceof Error ? err.message : String(err),
        color: 'red'
      })
    } finally {
      setSearching(false)
    }
  }

  const loadCurated = async (section: string) => {
    setSearching(true)
    try {
      const res = await window.jonibox.media.getCuratedSection(section)
      setAudioResults(res)
      setAudioWarnings([])
    } catch (err) {
      notifications.show({
        title: 'Laden fehlgeschlagen',
        message: err instanceof Error ? err.message : String(err),
        color: 'red'
      })
    } finally {
      setSearching(false)
    }
  }

  const openSearchResult = async (item: AlbumSearchResult) => {
    setSearching(true)
    try {
      const loaded = await window.jonibox.media.getAlbumDetail(
        item.provider_id,
        item.item_id,
        item.extra
      )
      applyDetail(loaded)
    } catch (err) {
      notifications.show({
        title: 'Album konnte nicht geladen werden',
        message: err instanceof Error ? err.message : String(err),
        color: 'red'
      })
    } finally {
      setSearching(false)
    }
  }

  const startImport = async (prepareOnly: boolean, onlyFailed = false) => {
    if (!detail) return
    const filteredTracks = detail.tracks.map((t) => {
      const st = trackStates[t.track_number]
      const included = onlyFailed
        ? st?.status === 'error'
        : t.is_available && st?.included !== false
      return { ...t, is_available: included }
    })

    if (!filteredTracks.some((t) => t.is_available)) {
      notifications.show({
        title: 'Keine Titel ausgewählt',
        message: onlyFailed
          ? 'Keine fehlgeschlagenen Titel gefunden.'
          : 'Bitte mindestens einen Titel auswählen.',
        color: 'orange'
      })
      return
    }

    setImportProgress(
      {
        stage: 'downloading',
        progress: 0.02,
        message: 'Starte Import …',
        current_track: 0,
        total_tracks: filteredTracks.filter((t) => t.is_available).length,
        track_title: '',
        track_number: null,
        track_status: '',
        track_error: null
      },
      true
    )

    try {
      const req = {
        detail: { ...detail, tracks: filteredTracks, chapter_split_enabled: chapterSplit },
        tagId,
        titel,
        interpret,
        audiobook,
        transferMode,
        smbShareRoot,
        normalizeAudio: true
      }
      const res = prepareOnly
        ? await window.jonibox.media.prepareAlbum(req)
        : await window.jonibox.media.deployAlbum(req)

      setImportProgress(null, false)
      if (!res.success) {
        throw new Error(res.error_message || 'Import fehlgeschlagen.')
      }
      notifications.show({
        title: prepareOnly ? 'Lokal vorbereitet' : 'Auf JoniBox übertragen',
        message: `„${res.titel}“ (${res.track_count} Titel) abgeschlossen.`,
        color: 'green'
      })
      void queryClient.invalidateQueries({ queryKey: ['preparedAlbums'] })
      if (!prepareOnly) void queryClient.invalidateQueries({ queryKey: ['library'] })
    } catch (err) {
      setImportProgress(null, false)
      notifications.show({
        title: 'Import fehlgeschlagen',
        message: err instanceof Error ? err.message : String(err),
        color: 'red'
      })
    }
  }

  const hasFailedTracks = Object.values(trackStates).some((s) => s.status === 'error')

  if (detail) {
    return (
      <Stack gap="md">
        <Group justify="space-between">
          <Button
            variant="subtle"
            size="xs"
            leftSection={<ArrowLeft size={14} />}
            disabled={importActive}
            onClick={() => setDetail(null)}
          >
            Zurück zur Suche
          </Button>
          <Badge variant="light">{detail.provider_id.toUpperCase()}</Badge>
        </Group>

        <Card bg="#1B202B">
          <Group align="flex-start" gap="md" mb="md">
            <Stack align="center" gap="xs">
              <Paper
                w={136}
                h={136}
                bg="#232A38"
                withBorder
                style={{
                  display: 'flex',
                  alignItems: 'center',
                  justifyContent: 'center',
                  overflow: 'hidden'
                }}
              >
                {detail.cover_data_url || detail.cover_url ? (
                  <Image
                    src={detail.cover_data_url || detail.cover_url}
                    w={136}
                    h={136}
                    fit="cover"
                  />
                ) : (
                  <Disc3 size={40} color="#2B7DE9" />
                )}
              </Paper>
              <Group gap={4}>
                <Button
                  size="compact-xs"
                  variant="light"
                  leftSection={<ImagePlus size={12} />}
                  onClick={async () => {
                    const url = await window.jonibox.system.pickImageDataUrl()
                    if (url) setDetail((d) => (d ? { ...d, cover_data_url: url } : d))
                  }}
                >
                  Bild
                </Button>
                <Button
                  size="compact-xs"
                  variant="subtle"
                  leftSection={<Search size={12} />}
                  onClick={async () => {
                    const url = await window.jonibox.media.lookupCoverOnline(titel, interpret)
                    if (url) setDetail((d) => (d ? { ...d, cover_data_url: url } : d))
                  }}
                >
                  Online
                </Button>
              </Group>
            </Stack>

            <Stack gap="xs" style={{ flex: 1 }}>
              <Group grow>
                <TextInput
                  size="xs"
                  label="Titel"
                  value={titel}
                  onChange={(e) => setTitel(e.currentTarget.value)}
                />
                <TextInput
                  size="xs"
                  label="Interpret / Autor"
                  value={interpret}
                  onChange={(e) => setInterpret(e.currentTarget.value)}
                />
              </Group>

              <Group gap="xs" align="flex-end">
                <TextInput
                  size="xs"
                  label="NFC-Kachel-ID (leer lassen zum Vorbereiten)"
                  placeholder="z. B. 584191175012"
                  value={tagId}
                  onChange={(e) => setTagId(e.currentTarget.value)}
                  style={{ flex: 1 }}
                />
                <Button
                  size="xs"
                  variant="light"
                  disabled={!status?.last_unknown_tag}
                  leftSection={<Tag size={14} />}
                  onClick={() => status?.last_unknown_tag && setTagId(status.last_unknown_tag)}
                >
                  Unbekannte Kachel übernehmen
                </Button>
              </Group>

              <Group gap="lg" mt={4}>
                <Switch
                  size="xs"
                  label="Als Hörbuch behandeln (Position merken)"
                  checked={audiobook}
                  onChange={(e) => setAudiobook(e.currentTarget.checked)}
                />
                {detail.supports_chapter_split && (
                  <Switch
                    size="xs"
                    label="Kapitel in einzelne Tracks schneiden"
                    checked={chapterSplit}
                    onChange={(e) => setChapterSplit(e.currentTarget.checked)}
                  />
                )}
              </Group>

              <Group grow mt={4}>
                <Select
                  size="xs"
                  label="Übertragungsweg"
                  value={transferMode}
                  onChange={(v) => v && setTransferMode(v as 'auto' | 'rest' | 'smb')}
                  data={[
                    { value: 'auto', label: 'Automatisch (SMB / REST-API)' },
                    { value: 'rest', label: 'REST-API Upload (HTTP ZIP)' },
                    { value: 'smb', label: 'Direkter SMB-Transfer (Netzlaufwerk)' }
                  ]}
                />
                <TextInput
                  size="xs"
                  label="SMB-Freigabe"
                  value={smbShareRoot}
                  onChange={(e) => setSmbShareRoot(e.currentTarget.value)}
                />
              </Group>
            </Stack>
          </Group>

          <TrackListEditor
            tracks={detail.tracks}
            trackStates={trackStates}
            onToggleTrack={(num, inc) =>
              setTrackStates((prev) => ({ ...prev, [num]: { ...prev[num], included: inc } }))
            }
            onSelectAll={(inc) =>
              setTrackStates((prev) => {
                const next = { ...prev }
                for (const t of detail.tracks) {
                  next[t.track_number] = { ...next[t.track_number], included: inc && t.is_available }
                }
                return next
              })
            }
            onRenameTrack={(idx, newTitle) =>
              setDetail((prev) =>
                prev
                  ? {
                      ...prev,
                      tracks: prev.tracks.map((t, i) => (i === idx ? { ...t, title: newTitle } : t))
                    }
                  : prev
              )
            }
            onMoveTrack={(idx, delta) =>
              setDetail((prev) => {
                if (!prev) return prev
                const arr = [...prev.tracks]
                const target = idx + delta
                if (target < 0 || target >= arr.length) return prev
                ;[arr[idx], arr[target]] = [arr[target], arr[idx]]
                const renumbered = arr.map((t, i) => ({ ...t, track_number: i + 1 }))
                return { ...prev, tracks: renumbered }
              })
            }
          />

          {importProgress && (
            <Paper withBorder p="xs" mt="md" bg="#232A38">
              <Group justify="space-between" mb={4}>
                <Text size="xs" fw={500}>
                  {importProgress.message}
                </Text>
                <Text size="xs" c="dimmed">
                  {Math.round(importProgress.progress * 100)}%
                </Text>
              </Group>
              <Progress value={importProgress.progress * 100} animated />
            </Paper>
          )}

          <Group justify="space-between" mt="md">
            <Group gap="xs">
              {importActive && (
                <Button
                  size="xs"
                  color="red"
                  variant="light"
                  leftSection={<Square size={14} />}
                  onClick={() => void window.jonibox.media.cancelImport()}
                >
                  Abbrechen
                </Button>
              )}
              {!importActive && hasFailedTracks && (
                <Button
                  size="xs"
                  color="orange"
                  variant="light"
                  leftSection={<RotateCcw size={14} />}
                  onClick={() => void startImport(false, true)}
                >
                  Fehlgeschlagene Titel wiederholen
                </Button>
              )}
            </Group>

            <Group gap="xs">
              <Button
                variant="light"
                disabled={importActive}
                onClick={() => void startImport(true)}
              >
                Lokal vorbereiten
              </Button>
              <Button
                leftSection={<Upload size={16} />}
                disabled={!connected || importActive}
                onClick={() => void startImport(false)}
              >
                Auf JoniBox übertragen
              </Button>
            </Group>
          </Group>
        </Card>
      </Stack>
    )
  }

  return (
    <Tabs value={sourceTab} onChange={(v) => v && setSourceTab(v)}>
      <Tabs.List mb="md">
        <Tabs.Tab value="music" leftSection={<Music size={14} />}>
          Musik (YT Music)
        </Tabs.Tab>
        <Tabs.Tab value="audiobooks" leftSection={<Podcast size={14} />}>
          Hörspiele & Podcasts
        </Tabs.Tab>
        <Tabs.Tab value="link" leftSection={<Link2 size={14} />}>
          Link / URL
        </Tabs.Tab>
        <Tabs.Tab value="local" leftSection={<FolderOpen size={14} />}>
          Lokaler Ordner
        </Tabs.Tab>
        <Tabs.Tab value="radio" leftSection={<Radio size={14} />}>
          Webradio-Kachel
        </Tabs.Tab>
      </Tabs.List>

      <Tabs.Panel value="music">
        <Stack gap="md">
          <Card bg="#1B202B">
            <Group gap="xs">
              <TextInput
                size="xs"
                placeholder="Album, Künstler oder Kinderlieder suchen …"
                value={musicQuery}
                onChange={(e) => setMusicQuery(e.currentTarget.value)}
                onKeyDown={(e) => {
                  if (e.key === 'Enter') void runMusicSearch()
                }}
                style={{ flex: 1 }}
              />
              <SegmentedControl
                size="xs"
                value={musicType}
                onChange={(v) => setMusicType(v as 'album' | 'artist' | 'playlist')}
                data={[
                  { value: 'album', label: 'Alben' },
                  { value: 'artist', label: 'Künstler' },
                  { value: 'playlist', label: 'Playlists' }
                ]}
              />
              <Button
                size="xs"
                leftSection={<Search size={14} />}
                loading={searching}
                onClick={() => void runMusicSearch()}
              >
                Suchen
              </Button>
            </Group>
          </Card>

          {musicArtists.length > 0 && (
            <Group gap="xs">
              {musicArtists.map((art) => (
                <Button
                  key={art.artist_id}
                  size="xs"
                  variant="light"
                  leftSection={<Avatar src={art.thumbnail_url} size={18} radius="xl" />}
                  onClick={() => void openArtist(art)}
                >
                  {art.name}
                </Button>
              ))}
            </Group>
          )}

          {selectedArtistName && (
            <Badge size="lg" variant="light">
              Diskografie: {selectedArtistName}
            </Badge>
          )}

          <SimpleGrid cols={{ base: 1, md: 2, xl: 3 }} spacing="sm">
            {musicAlbums.map((alb) => (
              <AlbumCard
                key={`${alb.provider_id}-${alb.item_id}`}
                id={alb.item_id}
                titel={alb.title}
                interpret={alb.artist}
                mediaType="album"
                audiobook={alb.audiobook_default}
                tagId={alb.year || alb.badge_label}
                trackCount={alb.track_count ?? 0}
                initialCoverUrl={alb.cover_url}
                onClick={() => void openSearchResult(alb)}
              />
            ))}
          </SimpleGrid>
        </Stack>
      </Tabs.Panel>

      <Tabs.Panel value="audiobooks">
        <Stack gap="md">
          <Card bg="#1B202B">
            <Group gap="xs" mb="xs">
              <TextInput
                size="xs"
                placeholder="Hörspiel, Podcast oder Märchen suchen …"
                value={audioQuery}
                onChange={(e) => setAudioQuery(e.currentTarget.value)}
                onKeyDown={(e) => {
                  if (e.key === 'Enter') void runAudioSearch()
                }}
                style={{ flex: 1 }}
              />
              <Select
                size="xs"
                w={160}
                value={audioSource}
                onChange={(v) => v && setAudioSource(v)}
                data={[
                  { value: 'all', label: 'Alle Quellen' },
                  { value: 'ard', label: 'ARD Audiothek' },
                  { value: 'podcast', label: 'Podcasts' },
                  { value: 'librivox', label: 'LibriVox' }
                ]}
              />
              <Button
                size="xs"
                leftSection={<Search size={14} />}
                loading={searching}
                onClick={() => void runAudioSearch()}
              >
                Suchen
              </Button>
            </Group>

            <Group gap="xs">
              <Text size="xs" c="dimmed">
                Entdecken:
              </Text>
              {[
                ['maus', '🐭 Die Maus'],
                ['hoerspiel', '🎧 Kinderhörspiele'],
                ['gutenacht', '🌙 Gute Nacht'],
                ['wissen', '🧠 Wissen'],
                ['klassiker', '📖 Märchen (LibriVox)']
              ].map(([id, label]) => (
                <Button
                  key={id}
                  size="compact-xs"
                  variant="light"
                  onClick={() => void loadCurated(id)}
                >
                  {label}
                </Button>
              ))}
            </Group>
          </Card>

          {audioWarnings.length > 0 && (
            <Alert color="yellow" title="Hinweise">
              {audioWarnings.join(' | ')}
            </Alert>
          )}

          <SimpleGrid cols={{ base: 1, md: 2, xl: 3 }} spacing="sm">
            {audioResults.map((item) => (
              <AlbumCard
                key={`${item.provider_id}-${item.item_id}`}
                id={item.item_id}
                titel={item.title}
                interpret={item.artist}
                audiobook
                tagId={item.badge_label}
                trackCount={item.track_count ?? 0}
                initialCoverUrl={item.cover_url}
                onClick={() => void openSearchResult(item)}
              />
            ))}
          </SimpleGrid>
        </Stack>
      </Tabs.Panel>

      <Tabs.Panel value="link">
        <Card bg="#1B202B">
          <Text fw={600} mb="xs">
            Universal-Link importieren
          </Text>
          <Text size="xs" c="dimmed" mb="sm">
            Unterstützt YouTube, YouTube Music, ARD Audiothek, Bandcamp, SoundCloud und Podcast-RSS-Feeds.
          </Text>
          <Group gap="xs">
            <TextInput
              size="xs"
              placeholder="https://..."
              value={linkUrl}
              onChange={(e) => setLinkUrl(e.currentTarget.value)}
              style={{ flex: 1 }}
            />
            <Button
              size="xs"
              loading={searching}
              onClick={async () => {
                setSearching(true)
                try {
                  applyDetail(await window.jonibox.media.loadFromLink(linkUrl))
                } catch (err) {
                  notifications.show({
                    title: 'Link-Import fehlgeschlagen',
                    message: err instanceof Error ? err.message : String(err),
                    color: 'red'
                  })
                } finally {
                  setSearching(false)
                }
              }}
            >
              Link laden
            </Button>
          </Group>
        </Card>
      </Tabs.Panel>

      <Tabs.Panel value="local">
        <Card bg="#1B202B">
          <Text fw={600} mb="xs">
            Lokalen Ordner oder .m4b Hörbuch importieren
          </Text>
          <Group gap="xs">
            <TextInput
              size="xs"
              placeholder="C:\Musik\MeinAlbum"
              value={localFolder}
              onChange={(e) => setLocalFolder(e.currentTarget.value)}
              style={{ flex: 1 }}
            />
            <Button
              size="xs"
              variant="light"
              leftSection={<FolderOpen size={14} />}
              onClick={async () => {
                const picked = await window.jonibox.system.pickFolder('Album-Ordner auswählen')
                if (picked) setLocalFolder(picked)
              }}
            >
              Ordner wählen
            </Button>
            <Button
              size="xs"
              loading={searching}
              onClick={async () => {
                setSearching(true)
                try {
                  applyDetail(await window.jonibox.media.loadLocalFolder(localFolder))
                } catch (err) {
                  notifications.show({
                    title: 'Ordner konnte nicht gelesen werden',
                    message: err instanceof Error ? err.message : String(err),
                    color: 'red'
                  })
                } finally {
                  setSearching(false)
                }
              }}
            >
              Einlesen
            </Button>
          </Group>
        </Card>
      </Tabs.Panel>

      <Tabs.Panel value="radio">
        <RadioBuilderPanel
          connected={connected}
          lastUnknownTag={status?.last_unknown_tag ?? null}
          transferMode={transferMode}
          smbShareRoot={smbShareRoot}
          onFinished={() => {
            void queryClient.invalidateQueries({ queryKey: ['preparedAlbums'] })
            void queryClient.invalidateQueries({ queryKey: ['library'] })
          }}
        />
      </Tabs.Panel>
    </Tabs>
  )
}
