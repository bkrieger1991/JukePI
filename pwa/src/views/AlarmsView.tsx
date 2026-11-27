import {
  ActionIcon,
  Button,
  Card,
  Chip,
  Group,
  Modal,
  NumberInput,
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
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { BellRing, Edit, Plus, Save, Trash2 } from 'lucide-react'
import { useState } from 'react'
import { api } from '../api'
import type { AlarmItem } from '../types'

const DAY_LABELS = ['Mo', 'Di', 'Mi', 'Do', 'Fr', 'Sa', 'So']

export function AlarmsView({ onRefreshStatus }: { onRefreshStatus: () => void }) {
  const queryClient = useQueryClient()
  const { data: alarmsRes } = useQuery({
    queryKey: ['pwa-alarms'],
    queryFn: () => api.getAlarms()
  })
  const { data: soundsRes } = useQuery({
    queryKey: ['pwa-alarm-sounds'],
    queryFn: () => api.getAlarmSounds()
  })

  const alarms = alarmsRes?.alarms ?? []
  const sounds = soundsRes?.sounds ?? []

  const [editorOpen, setEditorOpen] = useState(false)
  const [editingId, setEditingId] = useState<string | null>(null)
  const [time, setTime] = useState('07:00')
  const [label, setLabel] = useState('Schultag')
  const [weekdays, setWeekdays] = useState<string[]>(['0', '1', '2', '3', '4'])
  const [sound, setSound] = useState('')
  const [targetVolume, setTargetVolume] = useState(55)
  const [fadeIn, setFadeIn] = useState(30)
  const [snoozeMin, setSnoozeMin] = useState(5)
  const [maxSnooze, setMaxSnooze] = useState(3)
  const [autoStop, setAutoStop] = useState(15)
  const [bypassBedtime, setBypassBedtime] = useState(true)
  const [saving, setSaving] = useState(false)

  const openEditor = (alarm: AlarmItem | null) => {
    setEditingId(alarm?.id ?? null)
    setTime(alarm?.time || '07:00')
    setLabel(alarm ? alarm.label : 'Schultag')
    setWeekdays((alarm ? alarm.weekdays || [] : [0, 1, 2, 3, 4]).map(String))
    setSound(alarm?.sound || sounds[0]?.filename || '')
    setTargetVolume(alarm?.target_volume ?? 55)
    setFadeIn(alarm?.fade_in_seconds ?? 30)
    setSnoozeMin(alarm?.snooze_minutes ?? 5)
    setMaxSnooze(alarm?.max_snooze_count ?? 3)
    setAutoStop(alarm?.auto_stop_minutes ?? 15)
    setBypassBedtime(alarm ? alarm.bypass_bedtime !== false : true)
    setEditorOpen(true)
  }

  const handleSave = async () => {
    setSaving(true)
    try {
      const payload = {
        time: time || '07:00',
        label: label.trim() || 'Wecker',
        weekdays: weekdays.map(Number).sort((a, b) => a - b),
        sound: sound || '',
        target_volume: targetVolume,
        fade_in_seconds: fadeIn,
        snooze_minutes: snoozeMin,
        max_snooze_count: maxSnooze,
        auto_stop_minutes: autoStop,
        bypass_bedtime: bypassBedtime,
        enabled: true
      }
      if (editingId) await api.updateAlarm(editingId, payload)
      else await api.createAlarm(payload)
      setEditorOpen(false)
      notifications.show({ title: 'Wecker gespeichert', message: `${payload.time} • ${payload.label}`, color: 'green' })
      void queryClient.invalidateQueries({ queryKey: ['pwa-alarms'] })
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
        <Group justify="space-between" mb="xs">
          <Title order={5}>⏰ Wecker</Title>
          <Button size="xs" leftSection={<Plus size={14} />} onClick={() => openEditor(null)}>
            Neuer Wecker
          </Button>
        </Group>
        <Text size="xs" c="dimmed" mb="sm">
          Lokale Wecktöne werden aus dem Ordner <code>Alarms/</code> geladen (mit Gong-Fallback).
        </Text>

        {alarms.length === 0 ? (
          <Text size="sm" c="dimmed">
            Noch keine Wecker angelegt. Tippe oben auf „Neuer Wecker“.
          </Text>
        ) : (
          <Stack gap="xs">
            {alarms.map((alarm) => (
              <Paper key={alarm.id} withBorder p="sm" bg="#232A38">
                <Group justify="space-between" mb="xs">
                  <div>
                    <Text fw={700} size="xl" lh={1.1}>
                      {alarm.time}
                    </Text>
                    <Text fw={600} size="sm">
                      {alarm.label}
                    </Text>
                    <Text size="xs" c="dimmed">
                      {alarm.repeat_summary || 'Einmalig'} • 🎵 {alarm.sound_label || 'Standard-Gong'} • 🔊{' '}
                      {alarm.target_volume}%
                    </Text>
                  </div>
                  <Switch
                    checked={alarm.enabled}
                    onChange={async (e) => {
                      await api.toggleAlarm(alarm.id, e.currentTarget.checked)
                      void queryClient.invalidateQueries({ queryKey: ['pwa-alarms'] })
                      onRefreshStatus()
                    }}
                  />
                </Group>
                <Group gap="xs">
                  <Button
                    size="xs"
                    variant="light"
                    leftSection={<BellRing size={13} />}
                    onClick={async () => {
                      await api.testAlarm(alarm.id)
                      notifications.show({
                        title: 'Testwecker gestartet',
                        message: alarm.label,
                        color: 'blue'
                      })
                      onRefreshStatus()
                    }}
                  >
                    Anhören
                  </Button>
                  <Button
                    size="xs"
                    variant="light"
                    color="gray"
                    leftSection={<Edit size={13} />}
                    onClick={() => openEditor(alarm)}
                  >
                    Bearbeiten
                  </Button>
                  <ActionIcon
                    color="red"
                    variant="light"
                    ml="auto"
                    onClick={() => {
                      modals.openConfirmModal({
                        title: 'Wecker löschen?',
                        children: <Text size="sm">„{alarm.label}“ ({alarm.time}) löschen?</Text>,
                        labels: { confirm: 'Löschen', cancel: 'Abbrechen' },
                        confirmProps: { color: 'red' },
                        onConfirm: async () => {
                          await api.deleteAlarm(alarm.id)
                          void queryClient.invalidateQueries({ queryKey: ['pwa-alarms'] })
                          onRefreshStatus()
                        }
                      })
                    }}
                  >
                    <Trash2 size={14} />
                  </ActionIcon>
                </Group>
              </Paper>
            ))}
          </Stack>
        )}
      </Card>

      <Modal
        opened={editorOpen}
        onClose={() => setEditorOpen(false)}
        title={editingId ? 'Wecker bearbeiten' : 'Neuer Wecker'}
        fullScreen={false}
      >
        <Stack gap="sm">
          <TextInput
            type="time"
            label="Uhrzeit"
            value={time}
            onChange={(e) => setTime(e.currentTarget.value)}
            styles={{ input: { fontSize: '1.25rem', fontWeight: 700 } }}
          />
          <TextInput
            label="Bezeichnung"
            maxLength={60}
            placeholder="z. B. Schultag"
            value={label}
            onChange={(e) => setLabel(e.currentTarget.value)}
          />

          <div>
            <Text size="xs" fw={500} mb={6}>
              Wiederholung
            </Text>
            <Group gap={6} mb="xs">
              <Button size="compact-xs" variant="light" onClick={() => setWeekdays([])}>
                Einmalig
              </Button>
              <Button
                size="compact-xs"
                variant="light"
                onClick={() => setWeekdays(['0', '1', '2', '3', '4', '5', '6'])}
              >
                Täglich
              </Button>
              <Button
                size="compact-xs"
                variant="light"
                onClick={() => setWeekdays(['0', '1', '2', '3', '4'])}
              >
                Mo–Fr
              </Button>
              <Button size="compact-xs" variant="light" onClick={() => setWeekdays(['5', '6'])}>
                Wochenende
              </Button>
            </Group>
            <Chip.Group multiple value={weekdays} onChange={setWeekdays}>
              <Group gap={4}>
                {DAY_LABELS.map((lbl, idx) => (
                  <Chip key={lbl} value={String(idx)} size="xs">
                    {lbl}
                  </Chip>
                ))}
              </Group>
            </Chip.Group>
          </div>

          <Select
            label="Weckton (Alarms/)"
            value={sound}
            onChange={(v) => setSound(v || '')}
            data={
              sounds.length === 0
                ? [{ value: '', label: 'Standard-Gong (Alarms/ noch leer)' }]
                : sounds.map((s) => ({
                    value: s.filename,
                    label: `🎵 ${s.label || s.name} (${s.filename})`
                  }))
            }
          />

          <div>
            <Text size="xs" fw={500}>
              Ziel-Lautstärke: {targetVolume}%
            </Text>
            <Slider min={5} max={100} step={5} value={targetVolume} onChange={setTargetVolume} />
          </div>

          <div>
            <Text size="xs" fw={500}>
              Sanftes Einblenden: {fadeIn} s
            </Text>
            <Slider min={0} max={120} step={5} value={fadeIn} onChange={setFadeIn} />
          </div>

          <Group grow>
            <NumberInput
              label="Schlummern (Min)"
              min={1}
              max={30}
              value={snoozeMin}
              onChange={(v) => setSnoozeMin(Number(v) || 5)}
            />
            <NumberInput
              label="Max. Schlummern"
              min={0}
              max={10}
              value={maxSnooze}
              onChange={(v) => setMaxSnooze(Number(v) || 0)}
            />
          </Group>

          <NumberInput
            label="Auto-Stopp nach (Minuten)"
            min={1}
            max={60}
            value={autoStop}
            onChange={(v) => setAutoStop(Number(v) || 15)}
          />

          <Switch
            label="Auch während Schlafenszeit klingeln"
            checked={bypassBedtime}
            onChange={(e) => setBypassBedtime(e.currentTarget.checked)}
          />

          <Button
            fullWidth
            color="green"
            loading={saving}
            leftSection={<Save size={16} />}
            onClick={() => void handleSave()}
          >
            Speichern
          </Button>
        </Stack>
      </Modal>
    </Stack>
  )
}
