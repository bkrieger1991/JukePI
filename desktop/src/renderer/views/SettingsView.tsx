import {
  Button,
  Card,
  Group,
  NumberInput,
  Paper,
  Progress,
  Select,
  SimpleGrid,
  Slider,
  Stack,
  Switch,
  Text,
  TextInput,
  Title
} from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { useQueryClient } from '@tanstack/react-query'
import { ArchiveRestore, Download, FolderOpen, RefreshCw, Save, Volume2 } from 'lucide-react'
import { useEffect, useState } from 'react'
import type { BackupRestorePreview, JoniBoxConfig, NormalizationProgress } from '../../shared/types'
import { BackupRestoreModal } from '../components/BackupRestoreModal'
import { useSettingsQuery } from '../hooks/useJoniBox'
import { useConnectionStore } from '../store/connectionStore'

export function SettingsView() {
  const queryClient = useQueryClient()
  const connected = useConnectionStore((s) => s.connected)
  const { data: loadedConfig, isFetching } = useSettingsQuery()

  const [cfg, setCfg] = useState<JoniBoxConfig | null>(null)
  const [saving, setSaving] = useState(false)

  // Backup & SMB state
  const [backupDir, setBackupDir] = useState('')
  const [smbShareRoot, setSmbShareRoot] = useState('\\\\jonibox\\Musik')
  const [normBusy, setNormBusy] = useState(false)
  const [normProgress, setNormProgress] = useState<NormalizationProgress | null>(null)

  const [restorePreview, setRestorePreview] = useState<{
    zipPath: string
    filename: string
    preview: BackupRestorePreview
  } | null>(null)

  useEffect(() => {
    if (loadedConfig) setCfg(loadedConfig)
  }, [loadedConfig])

  useEffect(() => {
    void window.jonibox.system.getDefaultPaths().then((p) => {
      setBackupDir(p.backupDir)
      setSmbShareRoot(p.smbShareRoot)
    })
    return window.jonibox.events.onNormalizationProgress(setNormProgress)
  }, [])

  const handleSave = async () => {
    if (!cfg) return
    setSaving(true)
    try {
      const updated = await window.jonibox.transport.updateSettings(
        cfg as unknown as Record<string, unknown>
      )
      setCfg(updated)
      notifications.show({
        title: 'Gespeichert',
        message: 'Einstellungen erfolgreich auf der JoniBox gespeichert.',
        color: 'green'
      })
      void queryClient.invalidateQueries({ queryKey: ['status'] })
    } catch (err) {
      notifications.show({
        title: 'Fehler beim Speichern',
        message: err instanceof Error ? err.message : String(err),
        color: 'red'
      })
    } finally {
      setSaving(false)
    }
  }

  const handleNormalizeSmb = async () => {
    setNormBusy(true)
    setNormProgress(null)
    try {
      const summary = await window.jonibox.media.normalizeLibraryOverSmb(smbShareRoot)
      notifications.show({
        title: 'ReplayGain fertig',
        message: `${summary.tagged_files} Titel getaggt, ${summary.skipped_files} bereits normalisiert (${summary.processed_albums} Alben).`,
        color: summary.failed_files > 0 && summary.tagged_files === 0 ? 'orange' : 'green'
      })
    } catch (err) {
      notifications.show({
        title: 'Normalisierung fehlgeschlagen',
        message: err instanceof Error ? err.message : String(err),
        color: 'red'
      })
    } finally {
      setNormBusy(false)
    }
  }

  if (!connected || !cfg) {
    return (
      <Card bg="#1B202B">
        <Text size="sm" c="dimmed">
          Bitte zuerst mit der JoniBox verbinden, um die Einstellungen zu laden.
        </Text>
      </Card>
    )
  }

  const realVolumePreview = Math.round(
    (cfg.volume.current_virtual_volume * cfg.volume.max_hardware_limit) / 100
  )

  return (
    <Stack gap="md">
      <SimpleGrid cols={{ base: 1, lg: 2 }} spacing="md">
        <Card bg="#1B202B">
          <Title order={5} mb="sm">
            Gerät & Lautstärke-Begrenzung
          </Title>
          <Stack gap="sm">
            <TextInput
              size="xs"
              label="Gerätename"
              value={cfg.device_name}
              onChange={(e) => setCfg({ ...cfg, device_name: e.currentTarget.value })}
            />
            <div>
              <Text size="xs" fw={500}>
                Maximales Hardware-Limit: {cfg.volume.max_hardware_limit}%
              </Text>
              <Slider
                min={1}
                max={100}
                value={cfg.volume.max_hardware_limit}
                onChange={(v) => setCfg({ ...cfg, volume: { ...cfg.volume, max_hardware_limit: v } })}
              />
            </div>
            <div>
              <Text size="xs" fw={500}>
                Start-Lautstärke beim Einschalten: {cfg.volume.startup_volume}%
              </Text>
              <Slider
                min={0}
                max={100}
                value={cfg.volume.startup_volume}
                onChange={(v) => setCfg({ ...cfg, volume: { ...cfg.volume, startup_volume: v } })}
              />
            </div>
            <div>
              <Text size="xs" fw={500}>
                Aktuelle Lautstärke (Kind-Ansicht): {cfg.volume.current_virtual_volume}%
              </Text>
              <Slider
                min={0}
                max={100}
                value={cfg.volume.current_virtual_volume}
                onChange={(v) =>
                  setCfg({ ...cfg, volume: { ...cfg.volume, current_virtual_volume: v } })
                }
              />
            </div>
            <Paper p="xs" bg="#232A38">
              <Text size="xs" c="dimmed">
                Effektive Hardware-Lautstärke: <b>{realVolumePreview}%</b>
              </Text>
            </Paper>
          </Stack>
        </Card>

        <Card bg="#1B202B">
          <Title order={5} mb="sm">
            Schlafenszeit & Nutzungszeiten
          </Title>
          <Stack gap="sm">
            <Switch
              label="Nutzungszeit-Beschränkung aktivieren"
              checked={cfg.usage_limits.enabled}
              onChange={(e) =>
                setCfg({
                  ...cfg,
                  usage_limits: { ...cfg.usage_limits, enabled: e.currentTarget.checked }
                })
              }
            />
            <Group grow>
              <TextInput
                size="xs"
                label="Wochentags Start"
                value={cfg.usage_limits.morning_start}
                onChange={(e) =>
                  setCfg({
                    ...cfg,
                    usage_limits: { ...cfg.usage_limits, morning_start: e.currentTarget.value }
                  })
                }
              />
              <TextInput
                size="xs"
                label="Wochentags Ende"
                value={cfg.usage_limits.evening_end}
                onChange={(e) =>
                  setCfg({
                    ...cfg,
                    usage_limits: { ...cfg.usage_limits, evening_end: e.currentTarget.value }
                  })
                }
              />
            </Group>
            <Group grow>
              <TextInput
                size="xs"
                label="Wochenende Start"
                value={cfg.usage_limits.weekend_morning_start}
                onChange={(e) =>
                  setCfg({
                    ...cfg,
                    usage_limits: {
                      ...cfg.usage_limits,
                      weekend_morning_start: e.currentTarget.value
                    }
                  })
                }
              />
              <TextInput
                size="xs"
                label="Wochenende Ende"
                value={cfg.usage_limits.weekend_evening_end}
                onChange={(e) =>
                  setCfg({
                    ...cfg,
                    usage_limits: {
                      ...cfg.usage_limits,
                      weekend_evening_end: e.currentTarget.value
                    }
                  })
                }
              />
            </Group>
          </Stack>
        </Card>

        <Card bg="#1B202B">
          <Title order={5} mb="sm">
            Display, Maskottchen & Wiedergabe
          </Title>
          <Stack gap="sm">
            <Group grow>
              <NumberInput
                size="xs"
                label="Display-Sleep Timeout (Sek.)"
                min={10}
                value={cfg.display.idle_timeout_seconds}
                onChange={(v) =>
                  setCfg({
                    ...cfg,
                    display: { ...cfg.display, idle_timeout_seconds: Number(v) || 300 }
                  })
                }
              />
              <NumberInput
                size="xs"
                label="Kachel-Wartezeit (Sek.)"
                min={1}
                value={cfg.playback.grace_period_seconds}
                onChange={(v) =>
                  setCfg({
                    ...cfg,
                    playback: { ...cfg.playback, grace_period_seconds: Number(v) || 10 }
                  })
                }
              />
            </Group>
            <Group grow>
              <TextInput
                size="xs"
                label="Tag-Maskottchen Start"
                value={cfg.display.day_mascot_start}
                onChange={(e) =>
                  setCfg({
                    ...cfg,
                    display: { ...cfg.display, day_mascot_start: e.currentTarget.value }
                  })
                }
              />
              <TextInput
                size="xs"
                label="Tag-Maskottchen Ende"
                value={cfg.display.day_mascot_end}
                onChange={(e) =>
                  setCfg({
                    ...cfg,
                    display: { ...cfg.display, day_mascot_end: e.currentTarget.value }
                  })
                }
              />
            </Group>
            <Switch
              size="xs"
              label="Display-Schlafmodus aktivieren"
              checked={cfg.display.sleep_mode_enabled}
              onChange={(e) =>
                setCfg({
                  ...cfg,
                  display: { ...cfg.display, sleep_mode_enabled: e.currentTarget.checked }
                })
              }
            />
            <Switch
              size="xs"
              label="Ambient-UI (dynamische Cover-Farben)"
              checked={cfg.display.ambient_ui_enabled}
              onChange={(e) =>
                setCfg({
                  ...cfg,
                  display: { ...cfg.display, ambient_ui_enabled: e.currentTarget.checked }
                })
              }
            />
          </Stack>
        </Card>

        <Card bg="#1B202B">
          <Title order={5} mb="sm">
            Durchsagen & TTS
          </Title>
          <Stack gap="sm">
            <Switch
              size="xs"
              label="Eltern-Durchsagen erlauben"
              checked={cfg.announcement.enabled}
              onChange={(e) =>
                setCfg({
                  ...cfg,
                  announcement: { ...cfg.announcement, enabled: e.currentTarget.checked }
                })
              }
            />
            <Group grow>
              <Select
                size="xs"
                label="TTS-Engine"
                value={cfg.announcement.tts_engine}
                onChange={(v) =>
                  v &&
                  setCfg({
                    ...cfg,
                    announcement: {
                      ...cfg.announcement,
                      tts_engine: v as JoniBoxConfig['announcement']['tts_engine']
                    }
                  })
                }
                data={[
                  { value: 'auto', label: 'Automatisch (Piper)' },
                  { value: 'piper', label: 'Piper TTS' },
                  { value: 'pico2wave', label: 'pico2wave' },
                  { value: 'espeak-ng', label: 'espeak-ng' },
                  { value: 'chime_only', label: 'Nur Gong' }
                ]}
              />
              <NumberInput
                size="xs"
                label="Mindest-Lautstärke (%)"
                min={0}
                max={100}
                value={cfg.announcement.min_volume}
                onChange={(v) =>
                  setCfg({
                    ...cfg,
                    announcement: { ...cfg.announcement, min_volume: Number(v) || 60 }
                  })
                }
              />
            </Group>
            <Switch
              size="xs"
              label="Gong vor Durchsage abspielen"
              checked={cfg.announcement.chime_enabled}
              onChange={(e) =>
                setCfg({
                  ...cfg,
                  announcement: { ...cfg.announcement, chime_enabled: e.currentTarget.checked }
                })
              }
            />
          </Stack>
        </Card>

        <Card bg="#1B202B">
          <Title order={5} mb="sm">
            🔊 Audio-Normalisierung (ReplayGain)
          </Title>
          <Stack gap="sm">
            <Switch
              size="xs"
              label="Automatische Lautstärke-Anpassung aktivieren"
              checked={cfg.audio_normalization.enabled}
              onChange={(e) =>
                setCfg({
                  ...cfg,
                  audio_normalization: {
                    ...cfg.audio_normalization,
                    enabled: e.currentTarget.checked
                  }
                })
              }
            />
            <Group grow>
              <Select
                size="xs"
                label="Modus"
                value={cfg.audio_normalization.mode}
                onChange={(v) =>
                  v &&
                  setCfg({
                    ...cfg,
                    audio_normalization: {
                      ...cfg.audio_normalization,
                      mode: v as 'album' | 'track'
                    }
                  })
                }
                data={[
                  { value: 'album', label: 'Album-Lautstärke erhalten' },
                  { value: 'track', label: 'Jeder Titel gleich laut' }
                ]}
              />
              <NumberInput
                size="xs"
                label="Ziel-Lautheit (LUFS)"
                min={-30}
                max={-8}
                value={cfg.audio_normalization.target_lufs}
                onChange={(v) =>
                  setCfg({
                    ...cfg,
                    audio_normalization: {
                      ...cfg.audio_normalization,
                      target_lufs: Number(v) || -18
                    }
                  })
                }
              />
            </Group>
            <Group gap="xs" align="flex-end">
              <TextInput
                size="xs"
                label="SMB-Bibliothekspfad für Batch-Analyse"
                value={smbShareRoot}
                onChange={(e) => setSmbShareRoot(e.currentTarget.value)}
                style={{ flex: 1 }}
              />
              <Button
                size="xs"
                variant="light"
                loading={normBusy}
                leftSection={<Volume2 size={14} />}
                onClick={() => void handleNormalizeSmb()}
              >
                Jetzt normalisieren
              </Button>
            </Group>
            {normBusy && normProgress && (
              <Paper p="xs" bg="#232A38">
                <Text size="xs" mb={4}>
                  Analysiere {normProgress.current}/{normProgress.total}: {normProgress.folderName}
                </Text>
                <Progress
                  value={normProgress.total > 0 ? (normProgress.current / normProgress.total) * 100 : 0}
                  animated
                />
              </Paper>
            )}
          </Stack>
        </Card>

        <Card bg="#1B202B">
          <Title order={5} mb="sm">
            Backup & Wiederherstellung
          </Title>
          <Stack gap="sm">
            <Group gap="xs" align="flex-end">
              <TextInput
                size="xs"
                label="Backup-Ordner auf diesem PC"
                value={backupDir}
                onChange={(e) => setBackupDir(e.currentTarget.value)}
                style={{ flex: 1 }}
              />
              <Button
                size="xs"
                variant="light"
                leftSection={<FolderOpen size={14} />}
                onClick={async () => {
                  const dir = await window.jonibox.system.pickFolder('Backup-Ordner wählen')
                  if (dir) setBackupDir(dir)
                }}
              >
                Wählen
              </Button>
            </Group>

            <Group gap="xs">
              <Button
                size="xs"
                variant="light"
                leftSection={<Download size={14} />}
                onClick={async () => {
                  try {
                    const res = await window.jonibox.transport.saveBackupSnapshot(backupDir, 10)
                    notifications.show({
                      title: 'Backup gespeichert',
                      message: res.path,
                      color: 'green'
                    })
                  } catch (err) {
                    notifications.show({
                      title: 'Backup fehlgeschlagen',
                      message: err instanceof Error ? err.message : String(err),
                      color: 'red'
                    })
                  }
                }}
              >
                Snapshot speichern
              </Button>
              <Button
                size="xs"
                variant="light"
                color="orange"
                leftSection={<ArchiveRestore size={14} />}
                onClick={async () => {
                  const zipPath = await window.jonibox.system.pickZipFile()
                  if (!zipPath) return
                  try {
                    const res = await window.jonibox.transport.previewBackupRestore(zipPath)
                    setRestorePreview(res)
                  } catch (err) {
                    notifications.show({
                      title: 'Snapshot-Prüfung fehlgeschlagen',
                      message: err instanceof Error ? err.message : String(err),
                      color: 'red'
                    })
                  }
                }}
              >
                Snapshot wiederherstellen …
              </Button>
            </Group>
          </Stack>
        </Card>
      </SimpleGrid>

      <Paper withBorder p="sm" bg="#1B202B">
        <Group justify="flex-end" gap="xs">
          <Button
            variant="light"
            loading={isFetching}
            leftSection={<RefreshCw size={16} />}
            onClick={() => void queryClient.invalidateQueries({ queryKey: ['settings'] })}
          >
            Neu laden
          </Button>
          <Button
            loading={saving}
            leftSection={<Save size={16} />}
            onClick={() => void handleSave()}
          >
            Einstellungen speichern
          </Button>
        </Group>
      </Paper>

      <BackupRestoreModal
        opened={Boolean(restorePreview)}
        zipPath={restorePreview?.zipPath ?? null}
        filename={restorePreview?.filename ?? ''}
        preview={restorePreview?.preview ?? null}
        onClose={() => setRestorePreview(null)}
        onRestored={() => void queryClient.invalidateQueries()}
      />
    </Stack>
  )
}
