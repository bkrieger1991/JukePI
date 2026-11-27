import {
  ActionIcon,
  Badge,
  Button,
  Card,
  Chip,
  Grid,
  Group,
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
import { useQueryClient } from '@tanstack/react-query'
import { AlarmClock, BellRing, Plus, RefreshCw, Save, Trash2 } from 'lucide-react'
import { useState } from 'react'
import type { AlarmItem } from '../../shared/types'
import { useAlarmsQuery, useAlarmSoundsQuery } from '../hooks/useJoniBox'
import { useConnectionStore } from '../store/connectionStore'

const WEEKDAYS = ['Mo', 'Di', 'Mi', 'Do', 'Fr', 'Sa', 'So']

export function AlarmsView() {
  const queryClient = useQueryClient()
  const connected = useConnectionStore((s) => s.connected)
  const { data: alarmsData, isFetching } = useAlarmsQuery()
  const { data: sounds = [] } = useAlarmSoundsQuery()

  const [editingId, setEditingId] = useState<string | null>(null)
  const [time, setTime] = useState('07:00')
  const [label, setLabel] = useState('Schultag')
  const [weekdays, setWeekdays] = useState<string[]>(['0', '1', '2', '3', '4'])
  const [sound, setSound] = useState('')
  const [volume, setVolume] = useState(55)
  const [fadeIn, setFadeIn] = useState(30)
  const [snoozeMinutes, setSnoozeMinutes] = useState(9)
  const [maxSnooze, setMaxSnooze] = useState(3)
  const [saving, setSaving] = useState(false)

  const alarms = alarmsData?.alarms ?? []

  const resetEditor = () => {
    setEditingId(null)
    setTime('07:00')
    setLabel('Schultag')
    setWeekdays(['0', '1', '2', '3', '4'])
    setSound(sounds[0]?.filename || '')
    setVolume(55)
    setFadeIn(30)
    setSnoozeMinutes(9)
    setMaxSnooze(3)
  }

  const loadAlarm = (alarm: AlarmItem) => {
    setEditingId(alarm.id)
    setTime(alarm.time || '07:00')
    setLabel(alarm.label || '')
    setWeekdays((alarm.weekdays || []).map(String))
    setSound(alarm.sound || '')
    setVolume(alarm.volume ?? 55)
    setFadeIn(alarm.fade_in_seconds ?? 30)
    setSnoozeMinutes(alarm.snooze_minutes ?? 9)
    setMaxSnooze(alarm.max_snooze_count ?? 3)
  }

  const handleSave = async () => {
    if (!/^\d{2}:\d{2}$/.test(time.trim())) {
      notifications.show({
        title: 'Ungültige Uhrzeit',
        message: 'Bitte Uhrzeit im Format HH:MM angeben.',
        color: 'orange'
      })
      return
    }
    setSaving(true)
    try {
      const payload = {
        time: time.trim(),
        label: label.trim() || 'Wecker',
        enabled: true,
        weekdays: weekdays.map(Number).sort((a, b) => a - b),
        sound,
        volume,
        fade_in_seconds: fadeIn,
        snooze_minutes: snoozeMinutes,
        max_snooze_count: maxSnooze
      }
      if (editingId) {
        await window.jonibox.transport.updateAlarm(editingId, payload)
      } else {
        await window.jonibox.transport.createAlarm(payload)
      }
      notifications.show({
        title: 'Wecker gespeichert',
        message: `${payload.time} – ${payload.label}`,
        color: 'green'
      })
      void queryClient.invalidateQueries({ queryKey: ['alarms'] })
      resetEditor()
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

  return (
    <Grid gap="md">
      <Grid.Col span={{ base: 12, md: 6 }}>
        <Card bg="#1B202B">
          <Group justify="space-between" mb="md">
            <Group gap="xs">
              <AlarmClock size={18} color="#2B7DE9" />
              <Title order={5}>Geplante Wecker</Title>
            </Group>
            <Group gap="xs">
              <Button size="xs" leftSection={<Plus size={14} />} onClick={resetEditor}>
                Neu
              </Button>
              <ActionIcon
                variant="light"
                disabled={!connected}
                loading={isFetching}
                onClick={() => void queryClient.invalidateQueries({ queryKey: ['alarms'] })}
              >
                <RefreshCw size={14} />
              </ActionIcon>
            </Group>
          </Group>

          {!connected ? (
            <Text size="sm" c="dimmed">
              Bitte zuerst mit der JoniBox verbinden.
            </Text>
          ) : alarms.length === 0 ? (
            <Text size="sm" c="dimmed">
              Noch keine Wecker vorhanden.
            </Text>
          ) : (
            <Stack gap="xs">
              {alarms.map((alarm) => (
                <Paper
                  key={alarm.id}
                  withBorder
                  p="sm"
                  bg={editingId === alarm.id ? '#2A3346' : '#232A38'}
                  style={{ cursor: 'pointer' }}
                  onClick={() => loadAlarm(alarm)}
                >
                  <Group justify="space-between" wrap="nowrap">
                    <Group gap="sm">
                      <Switch
                        checked={alarm.enabled}
                        onClick={(e) => e.stopPropagation()}
                        onChange={async (e) => {
                          await window.jonibox.transport.toggleAlarm(
                            alarm.id,
                            e.currentTarget.checked
                          )
                          void queryClient.invalidateQueries({ queryKey: ['alarms'] })
                        }}
                      />
                      <div>
                        <Group gap="xs">
                          <Text fw={700} size="lg">
                            {alarm.time}
                          </Text>
                          <Text fw={500} size="sm">
                            {alarm.label}
                          </Text>
                        </Group>
                        <Group gap={4} mt={2}>
                          {alarm.weekdays.length === 0 ? (
                            <Badge size="xs" variant="outline">
                              Einmalig
                            </Badge>
                          ) : (
                            alarm.weekdays.map((d) => (
                              <Badge key={d} size="xs" variant="light">
                                {WEEKDAYS[d] ?? d}
                              </Badge>
                            ))
                          )}
                        </Group>
                      </div>
                    </Group>

                    <Group gap="xs" onClick={(e) => e.stopPropagation()}>
                      <ActionIcon
                        variant="light"
                        color="cyan"
                        title="Wecker testen"
                        onClick={async () => {
                          await window.jonibox.transport.testAlarm(alarm.id)
                          notifications.show({
                            title: 'Weck-Test gestartet',
                            message: `Teste „${alarm.label}“ auf der JoniBox.`,
                            color: 'blue'
                          })
                        }}
                      >
                        <BellRing size={14} />
                      </ActionIcon>
                      <ActionIcon
                        variant="light"
                        color="red"
                        onClick={() => {
                          modals.openConfirmModal({
                            title: 'Wecker löschen?',
                            children: <Text size="sm">„{alarm.label}“ ({alarm.time}) löschen?</Text>,
                            labels: { confirm: 'Löschen', cancel: 'Abbrechen' },
                            confirmProps: { color: 'red' },
                            onConfirm: async () => {
                              await window.jonibox.transport.deleteAlarm(alarm.id)
                              void queryClient.invalidateQueries({ queryKey: ['alarms'] })
                            }
                          })
                        }}
                      >
                        <Trash2 size={14} />
                      </ActionIcon>
                    </Group>
                  </Group>
                </Paper>
              ))}
            </Stack>
          )}
        </Card>
      </Grid.Col>

      <Grid.Col span={{ base: 12, md: 6 }}>
        <Card bg="#1B202B">
          <Title order={5} mb="md">
            {editingId ? 'Wecker bearbeiten' : 'Neuen Wecker erstellen'}
          </Title>

          <Stack gap="sm">
            <Group grow>
              <TextInput
                label="Uhrzeit (HH:MM)"
                placeholder="07:00"
                value={time}
                onChange={(e) => setTime(e.currentTarget.value)}
              />
              <TextInput
                label="Bezeichnung"
                placeholder="z. B. Schultag"
                value={label}
                onChange={(e) => setLabel(e.currentTarget.value)}
              />
            </Group>

            <div>
              <Text size="xs" fw={500} mb={6}>
                Wiederholung
              </Text>
              <Group gap="xs" mb="xs">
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
                <Group gap="xs">
                  {WEEKDAYS.map((day, idx) => (
                    <Chip key={day} value={String(idx)} size="xs">
                      {day}
                    </Chip>
                  ))}
                </Group>
              </Chip.Group>
            </div>

            <Select
              label="Weckton (Alarms/)"
              value={sound}
              onChange={(v) => setSound(v || '')}
              data={[
                { value: '', label: 'Standard-Gong' },
                ...sounds.map((s) => ({ value: s.filename, label: s.name }))
              ]}
            />

            <div>
              <Text size="xs" fw={500}>
                Lautstärke: {volume}%
              </Text>
              <Slider min={5} max={100} step={5} value={volume} onChange={setVolume} />
            </div>

            <div>
              <Text size="xs" fw={500}>
                Sanftes Einblenden: {fadeIn} Sek.
              </Text>
              <Slider min={0} max={120} step={5} value={fadeIn} onChange={setFadeIn} />
            </div>

            <Group grow>
              <NumberInput
                label="Schlummer-Dauer (Min.)"
                min={1}
                max={30}
                value={snoozeMinutes}
                onChange={(v) => setSnoozeMinutes(Number(v) || 9)}
              />
              <NumberInput
                label="Max. Schlummer-Anzahl"
                min={0}
                max={10}
                value={maxSnooze}
                onChange={(v) => setMaxSnooze(Number(v) || 0)}
              />
            </Group>

            <Group justify="flex-end" mt="sm">
              <Button variant="subtle" onClick={resetEditor}>
                Zurücksetzen
              </Button>
              <Button
                disabled={!connected}
                loading={saving}
                leftSection={<Save size={16} />}
                onClick={() => void handleSave()}
              >
                Speichern
              </Button>
            </Group>
          </Stack>
        </Card>
      </Grid.Col>
    </Grid>
  )
}
