import {
  Button,
  Card,
  Checkbox,
  Divider,
  Group,
  Paper,
  Select,
  Slider,
  Stack,
  Switch,
  Text,
  TextInput,
  Title
} from '@mantine/core'
import { modals } from '@mantine/modals'
import { notifications } from '@mantine/notifications'
import { useQuery } from '@tanstack/react-query'
import { ArchiveRestore, Download, Power, RefreshCw, Save, ShieldCheck } from 'lucide-react'
import { useEffect, useRef, useState } from 'react'
import { api } from '../api'
import type { BackupPreviewResponse } from '../types'

export function SettingsView({ onRefreshStatus }: { onRefreshStatus: () => void }) {
  const { data: cfg } = useQuery({
    queryKey: ['pwa-settings'],
    queryFn: () => api.getSettings()
  })
  const { data: setupStatus } = useQuery({
    queryKey: ['pwa-setup-status'],
    queryFn: () => api.getSetupStatus()
  })

  const [maxVol, setMaxVol] = useState(60)
  const [bedtimeEnabled, setBedtimeEnabled] = useState(false)
  const [morningStart, setMorningStart] = useState('07:00')
  const [eveningEnd, setEveningEnd] = useState('20:00')
  const [radioEnabled, setRadioEnabled] = useState(true)
  const [normEnabled, setNormEnabled] = useState(true)
  const [normMode, setNormMode] = useState<'album' | 'track'>('album')
  const [normRadioLeveling, setNormRadioLeveling] = useState(true)
  const [ambientUi, setAmbientUi] = useState(true)
  const [annEnabled, setAnnEnabled] = useState(true)
  const [annChime, setAnnChime] = useState(true)
  const [annVol, setAnnVol] = useState(60)
  const [annEngine, setAnnEngine] = useState('auto')
  const [annScale, setAnnScale] = useState(1.0)
  const [saving, setSaving] = useState(false)

  // Backup restore state
  const restoreInputRef = useRef<HTMLInputElement | null>(null)
  const [selectedSnapshot, setSelectedSnapshot] = useState<File | null>(null)
  const [preview, setPreview] = useState<BackupPreviewResponse | null>(null)
  const [chkConfig, setChkConfig] = useState(true)
  const [chkAlarms, setChkAlarms] = useState(true)
  const [chkLibrary, setChkLibrary] = useState(true)
  const [chkStats, setChkStats] = useState(true)
  const [restoring, setRestoring] = useState(false)

  useEffect(() => {
    if (!cfg) return
    setMaxVol(cfg.volume?.max_hardware_limit ?? 60)
    setBedtimeEnabled(Boolean(cfg.usage_limits?.enabled))
    setMorningStart(cfg.usage_limits?.morning_start || '07:00')
    setEveningEnd(cfg.usage_limits?.evening_end || '20:00')
    setRadioEnabled(cfg.radio?.enabled !== false)
    setNormEnabled(cfg.audio_normalization?.enabled !== false)
    setNormMode(cfg.audio_normalization?.mode === 'track' ? 'track' : 'album')
    setNormRadioLeveling(cfg.audio_normalization?.radio_leveling_enabled !== false)
    setAmbientUi(cfg.display?.ambient_ui_enabled !== false)
    setAnnEnabled(cfg.announcement?.enabled !== false)
    setAnnChime(cfg.announcement?.chime_enabled !== false)
    setAnnVol(cfg.announcement?.min_volume ?? 60)
    setAnnEngine(cfg.announcement?.tts_engine || 'auto')
    setAnnScale(Number(cfg.announcement?.piper_length_scale ?? 1.0))
  }, [cfg])

  const saveAll = async () => {
    setSaving(true)
    try {
      await api.updateSettings({
        volume: { max_hardware_limit: maxVol },
        usage_limits: {
          enabled: bedtimeEnabled,
          morning_start: morningStart || '07:00',
          evening_end: eveningEnd || '20:00'
        },
        radio: { enabled: radioEnabled },
        audio_normalization: {
          enabled: normEnabled,
          mode: normMode,
          radio_leveling_enabled: normRadioLeveling
        },
        display: { ambient_ui_enabled: ambientUi },
        announcement: {
          enabled: annEnabled,
          chime_enabled: annChime,
          min_volume: annVol,
          tts_engine: annEngine,
          piper_length_scale: annScale
        }
      })
      notifications.show({
        title: 'Gespeichert',
        message: 'Einstellungen gespeichert!',
        color: 'green'
      })
      onRefreshStatus()
    } catch (err) {
      notifications.show({
        title: 'Fehler',
        message: err instanceof Error ? err.message : String(err),
        color: 'red'
      })
    } finally {
      setSaving(false)
    }
  }

  return (
    <Stack gap="sm">
      <Card bg="#1B202B">
        <Title order={5} mb="sm">
          🔊 Lautstärke & Schlafenszeit
        </Title>
        <Stack gap="sm">
          <div>
            <Text size="xs" fw={500}>
              Maximale Hardware-Lautstärke: {maxVol}%
            </Text>
            <Slider min={10} max={100} step={5} value={maxVol} onChange={setMaxVol} />
          </div>
          <Switch
            label="Schlafenszeit-Sperre aktiv"
            checked={bedtimeEnabled}
            onChange={(e) => setBedtimeEnabled(e.currentTarget.checked)}
          />
          <Group grow>
            <TextInput
              type="time"
              label="Werktags Start"
              value={morningStart}
              onChange={(e) => setMorningStart(e.currentTarget.value)}
            />
            <TextInput
              type="time"
              label="Werktags Ende"
              value={eveningEnd}
              onChange={(e) => setEveningEnd(e.currentTarget.value)}
            />
          </Group>
          <Switch
            label="Webradio erlauben"
            checked={radioEnabled}
            onChange={(e) => setRadioEnabled(e.currentTarget.checked)}
          />
          <Divider />
          <Switch
            label="Automatische Lautstärke-Anpassung (ReplayGain)"
            checked={normEnabled}
            onChange={(e) => setNormEnabled(e.currentTarget.checked)}
          />
          <Select
            label="ReplayGain-Modus"
            value={normMode}
            onChange={(v) => v && setNormMode(v as 'album' | 'track')}
            data={[
              { value: 'album', label: 'Album-Lautstärke erhalten' },
              { value: 'track', label: 'Jeder Titel gleich laut' }
            ]}
          />
          <Switch
            label="Webradio-Lautstärke angleichen"
            checked={normRadioLeveling}
            onChange={(e) => setNormRadioLeveling(e.currentTarget.checked)}
          />
        </Stack>
      </Card>

      <Card bg="#1B202B">
        <Title order={5} mb="sm">
          🎨 Anzeige & Durchsagen
        </Title>
        <Stack gap="sm">
          <Switch
            label="Dynamische Cover-Farben (Ambient UI)"
            checked={ambientUi}
            onChange={(e) => setAmbientUi(e.currentTarget.checked)}
          />
          <Switch
            label="Durchsagen erlauben"
            checked={annEnabled}
            onChange={(e) => setAnnEnabled(e.currentTarget.checked)}
          />
          <Switch
            label="Gong vor Durchsage"
            checked={annChime}
            onChange={(e) => setAnnChime(e.currentTarget.checked)}
          />
          <div>
            <Text size="xs" fw={500}>
              Mindest-Lautstärke Durchsagen: {annVol}%
            </Text>
            <Slider min={20} max={100} step={5} value={annVol} onChange={setAnnVol} />
          </div>
          <Select
            label="Vorlesestimme (Text-to-Speech)"
            value={annEngine}
            onChange={(v) => v && setAnnEngine(v)}
            data={[
              { value: 'auto', label: 'Automatisch (Piper bevorzugt)' },
              { value: 'piper', label: 'Piper TTS (Natürliche Stimme)' },
              { value: 'pico2wave', label: 'Klassisch (pico2wave)' },
              { value: 'espeak-ng', label: 'Klassisch (espeak-ng)' },
              { value: 'chime_only', label: 'Nur Gong & Text (ohne Sprache)' }
            ]}
          />
          <div>
            <Text size="xs" fw={500}>
              Sprechtempo (Piper): {annScale.toFixed(2)}×
            </Text>
            <Slider min={0.7} max={1.4} step={0.05} value={annScale} onChange={setAnnScale} />
          </div>
          <Button
            fullWidth
            loading={saving}
            leftSection={<Save size={15} />}
            onClick={() => void saveAll()}
          >
            Einstellungen speichern
          </Button>
        </Stack>
      </Card>

      <Card bg="#1B202B">
        <Group gap="xs" mb="xs">
          <ShieldCheck size={18} color="#38BDF8" />
          <Title order={5}>HTTPS & Zertifikat-Einrichtung</Title>
        </Group>
        <Text size="xs" c="dimmed" mb="sm">
          {setupStatus?.ca_available
            ? '✓ Lokales Root-CA-Zertifikat verfügbar. Über /setup auf neuen Geräten installieren.'
            : 'ℹ️ Auf dem Pi setup_https.sh ausführen, um vertrauenswürdiges HTTPS & PWA-Installation zu aktivieren.'}
        </Text>
        <Button component="a" href="/setup" variant="light" fullWidth>
          📜 Zertifikat-Assistent (/setup)
        </Button>
      </Card>

      <Card bg="#1B202B">
        <Title order={5} mb="xs">
          💾 Backup & Wiederherstellung
        </Title>
        <Text size="xs" c="dimmed" mb="sm">
          Sichert Einstellungen, Wecker, Kachel-Zuordnungen, Cover und Hör-Statistiken kompakt ohne große MP3-Dateien.
        </Text>
        <Button
          fullWidth
          variant="light"
          leftSection={<Download size={15} />}
          mb="sm"
          onClick={async () => {
            const { blob, filename } = await api.downloadBackupSnapshot()
            const url = URL.createObjectURL(blob)
            const a = document.createElement('a')
            a.href = url
            a.download = filename
            document.body.appendChild(a)
            a.click()
            a.remove()
            setTimeout(() => URL.revokeObjectURL(url), 1000)
          }}
        >
          Snapshot herunterladen
        </Button>

        <input
          ref={restoreInputRef}
          type="file"
          accept=".zip,application/zip"
          style={{ display: 'none' }}
          onChange={async (e) => {
            const file = e.currentTarget.files?.[0] || null
            setSelectedSnapshot(file)
            setPreview(null)
            if (!file) return
            try {
              const p = await api.restoreBackupSnapshot(file, { dry_run: true })
              setPreview(p)
            } catch (err) {
              notifications.show({
                title: 'Snapshot ungültig',
                message: err instanceof Error ? err.message : String(err),
                color: 'red'
              })
            }
          }}
        />
        <Button
          fullWidth
          variant="subtle"
          color="orange"
          leftSection={<ArchiveRestore size={15} />}
          onClick={() => restoreInputRef.current?.click()}
        >
          Snapshot wiederherstellen (.zip wählen) …
        </Button>

        {preview && selectedSnapshot && (
          <Paper withBorder p="sm" mt="sm" bg="#232A38">
            <Text size="xs" mb="xs">
              📦 Vom {preview.snapshot_meta?.created_at || 'unbekannt'} •{' '}
              {(preview.matched_albums || []).length} Alben • {(preview.radio_tiles || []).length} Radio •{' '}
              {preview.alarms?.snapshot_count ?? 0} Wecker
            </Text>
            <Stack gap={6} mb="sm">
              <Checkbox
                size="xs"
                label="Einstellungen (config.json)"
                checked={chkConfig}
                onChange={(e) => setChkConfig(e.currentTarget.checked)}
              />
              <Checkbox
                size="xs"
                label="Wecker (alarms.json)"
                checked={chkAlarms}
                onChange={(e) => setChkAlarms(e.currentTarget.checked)}
              />
              <Checkbox
                size="xs"
                label="Alben-Metadaten, Kacheln & Cover"
                checked={chkLibrary}
                onChange={(e) => setChkLibrary(e.currentTarget.checked)}
              />
              <Checkbox
                size="xs"
                label="Hör-Statistiken"
                checked={chkStats}
                onChange={(e) => setChkStats(e.currentTarget.checked)}
              />
            </Stack>
            <Button
              fullWidth
              loading={restoring}
              onClick={async () => {
                setRestoring(true)
                try {
                  const res = await api.restoreBackupSnapshot(selectedSnapshot, {
                    restore_config: chkConfig,
                    restore_alarms: chkAlarms,
                    restore_library_metadata: chkLibrary,
                    restore_statistics: chkStats,
                    dry_run: false
                  })
                  const r = res.restored ?? {}
                  notifications.show({
                    title: 'Wiederhergestellt',
                    message: `${r.albums ?? 0} Alben, ${r.radio_tiles ?? 0} Radio, ${r.statistics ?? 0} Statistiken.`,
                    color: 'green'
                  })
                  setPreview(null)
                  onRefreshStatus()
                } finally {
                  setRestoring(false)
                }
              }}
            >
              Jetzt wiederherstellen
            </Button>
          </Paper>
        )}
      </Card>

      <Card bg="#1B202B">
        <Title order={5} mb="sm">
          🛠️ Wartung
        </Title>
        <Group grow>
          <Button
            variant="light"
            leftSection={<RefreshCw size={15} />}
            onClick={async () => {
              await api.restartPlayer()
              notifications.show({ title: 'Neustart', message: 'Player wird neu gestartet.', color: 'blue' })
            }}
          >
            Player neu starten
          </Button>
          <Button
            variant="light"
            color="red"
            leftSection={<Power size={15} />}
            onClick={() => {
              modals.openConfirmModal({
                title: 'JoniBox neu starten?',
                children: <Text size="sm">Möchtest du den Raspberry Pi wirklich neu starten?</Text>,
                labels: { confirm: 'Neu starten', cancel: 'Abbrechen' },
                confirmProps: { color: 'red' },
                onConfirm: async () => {
                  await api.rebootDevice()
                  notifications.show({ title: 'Reboot', message: 'JoniBox startet neu …', color: 'orange' })
                }
              })
            }}
          >
            Pi Reboot
          </Button>
        </Group>
      </Card>
    </Stack>
  )
}
