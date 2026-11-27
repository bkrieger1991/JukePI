import { Button, Checkbox, Group, Modal, Paper, Stack, Text } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { ArchiveRestore } from 'lucide-react'
import { useState } from 'react'
import type { BackupRestorePreview } from '../../shared/types'

interface BackupRestoreModalProps {
  opened: boolean
  zipPath: string | null
  filename: string
  preview: BackupRestorePreview | null
  onClose: () => void
  onRestored: () => void
}

export function BackupRestoreModal({
  opened,
  zipPath,
  filename,
  preview,
  onClose,
  onRestored
}: BackupRestoreModalProps) {
  const [restoreConfig, setRestoreConfig] = useState(true)
  const [restoreAlarms, setRestoreAlarms] = useState(true)
  const [restoreLibraryMeta, setRestoreLibraryMeta] = useState(true)
  const [restoreStatistics, setRestoreStatistics] = useState(true)
  const [busy, setBusy] = useState(false)

  const counts = preview?.counts ?? {}

  const handleApply = async () => {
    if (!zipPath) return
    setBusy(true)
    try {
      const res = await window.jonibox.transport.applyBackupRestore(zipPath, {
        restore_config: restoreConfig,
        restore_alarms: restoreAlarms,
        restore_library_metadata: restoreLibraryMeta,
        restore_statistics: restoreStatistics
      })
      const r = res.restored ?? {}
      notifications.show({
        title: 'Wiederhergestellt',
        message: `${r.albums ?? 0} Alben, ${r.radio_tiles ?? 0} Radio-Kacheln, ${r.statistics ?? 0} Statistiken.`,
        color: 'green'
      })
      onRestored()
      onClose()
    } catch (err) {
      notifications.show({
        title: 'Wiederherstellung fehlgeschlagen',
        message: err instanceof Error ? err.message : String(err),
        color: 'red'
      })
    } finally {
      setBusy(false)
    }
  }

  return (
    <Modal
      opened={opened}
      onClose={onClose}
      title={
        <Group gap="xs">
          <ArchiveRestore size={18} />
          <Text fw={600}>Backup wiederherstellen – {filename}</Text>
        </Group>
      }
      size="md"
    >
      <Stack gap="md">
        <Paper withBorder p="sm" bg="#232A38">
          <Text size="xs" c="dimmed">
            Gerät: {preview?.device_name || 'JoniBox'} • Erstellt:{' '}
            {preview?.created_at || 'Unbekannt'}
          </Text>
          <Text size="xs" mt={4}>
            Inhalt: {counts.config_keys ?? 0} Einstellungen • {counts.alarms ?? 0} Wecker •{' '}
            {counts.albums ?? 0} Alben • {counts.radio_tiles ?? 0} Radio-Kacheln •{' '}
            {counts.statistics ?? 0} Statistiken
          </Text>
        </Paper>

        <Stack gap="xs">
          <Checkbox
            label="Geräte-Einstellungen wiederherstellen"
            checked={restoreConfig}
            onChange={(e) => setRestoreConfig(e.currentTarget.checked)}
          />
          <Checkbox
            label="Wecker & Klingeltöne wiederherstellen"
            checked={restoreAlarms}
            onChange={(e) => setRestoreAlarms(e.currentTarget.checked)}
          />
          <Checkbox
            label="Bibliotheks-Metadaten (album.json & NFC-Tags) wiederherstellen"
            checked={restoreLibraryMeta}
            onChange={(e) => setRestoreLibraryMeta(e.currentTarget.checked)}
          />
          <Checkbox
            label="Hör-Statistiken wiederherstellen"
            checked={restoreStatistics}
            onChange={(e) => setRestoreStatistics(e.currentTarget.checked)}
          />
        </Stack>

        <Group justify="flex-end" gap="xs">
          <Button variant="subtle" onClick={onClose}>
            Abbrechen
          </Button>
          <Button loading={busy} onClick={() => void handleApply()}>
            Jetzt wiederherstellen
          </Button>
        </Group>
      </Stack>
    </Modal>
  )
}
