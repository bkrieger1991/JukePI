import {
  Button,
  Card,
  Group,
  Select,
  SimpleGrid,
  Stack,
  Switch,
  Text,
  Textarea,
  TextInput,
  Title
} from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { useQuery } from '@tanstack/react-query'
import { Mic, Send, Square, Upload } from 'lucide-react'
import { useRef, useState } from 'react'
import { api } from '../api'

export function AnnounceView({ onRefreshStatus }: { onRefreshStatus: () => void }) {
  const { data: presetsData } = useQuery({
    queryKey: ['pwa-presets'],
    queryFn: () => api.getPresets()
  })
  const presets = presetsData?.presets ?? []

  const [ttsText, setTtsText] = useState('')
  const [ttsIcon, setTtsIcon] = useState('📢')
  const [resumePlayback, setResumePlayback] = useState(true)
  const [sendingTts, setSendingTts] = useState(false)

  const [voiceCaption, setVoiceCaption] = useState('')
  const [recording, setRecording] = useState(false)
  const [recordedBlob, setRecordedBlob] = useState<{ blob: Blob; ext: string } | null>(null)
  const [uploadingVoice, setUploadingVoice] = useState(false)
  const recorderRef = useRef<MediaRecorder | null>(null)
  const chunksRef = useRef<Blob[]>([])
  const fileInputRef = useRef<HTMLInputElement | null>(null)

  const supportsRecorder =
    typeof navigator !== 'undefined' &&
    Boolean(navigator.mediaDevices?.getUserMedia) &&
    typeof MediaRecorder !== 'undefined'

  const triggerTts = async (text: string, icon: string, presetId?: string) => {
    setSendingTts(true)
    try {
      await api.sendTts({
        text,
        icon,
        preset_id: presetId || null,
        resume_playback: resumePlayback
      })
      notifications.show({
        title: 'Durchsage gestartet',
        message: `${icon} ${text}`,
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
      setSendingTts(false)
    }
  }

  const uploadAudio = async (blobOrFile: Blob, filename: string) => {
    setUploadingVoice(true)
    try {
      const form = new FormData()
      form.append('file', blobOrFile, filename)
      form.append('text', voiceCaption.trim())
      form.append('icon', '🎙️')
      form.append('resume_playback', resumePlayback ? 'true' : 'false')
      await api.sendAudio(form)
      notifications.show({
        title: 'Sprachnachricht gesendet',
        message: 'Wird jetzt auf der JoniBox abgespielt.',
        color: 'green'
      })
      setRecordedBlob(null)
      onRefreshStatus()
    } catch (err) {
      notifications.show({
        title: 'Upload fehlgeschlagen',
        message: err instanceof Error ? err.message : String(err),
        color: 'red'
      })
    } finally {
      setUploadingVoice(false)
    }
  }

  const toggleRecording = async () => {
    if (recording && recorderRef.current) {
      recorderRef.current.stop()
      setRecording(false)
      return
    }
    try {
      const stream = await navigator.mediaDevices.getUserMedia({ audio: true })
      chunksRef.current = []
      setRecordedBlob(null)
      const mime = MediaRecorder.isTypeSupported('audio/webm') ? 'audio/webm' : ''
      const rec = mime ? new MediaRecorder(stream, { mimeType: mime }) : new MediaRecorder(stream)
      const ext = (rec.mimeType || '').includes('ogg')
        ? '.ogg'
        : (rec.mimeType || '').includes('mp4')
          ? '.m4a'
          : '.webm'
      rec.ondataavailable = (ev) => {
        if (ev.data && ev.data.size > 0) chunksRef.current.push(ev.data)
      }
      rec.onstop = () => {
        stream.getTracks().forEach((t) => t.stop())
        setRecordedBlob({
          blob: new Blob(chunksRef.current, { type: rec.mimeType || 'audio/webm' }),
          ext
        })
      }
      recorderRef.current = rec
      rec.start()
      setRecording(true)
    } catch {
      notifications.show({
        title: 'Mikrofon nicht verfügbar',
        message: 'Nutze bitte den Datei-Button darunter.',
        color: 'orange'
      })
    }
  }

  return (
    <Stack gap="sm">
      <Card bg="#1B202B">
        <Title order={5} mb="sm">
          ⚡ Schnell-Durchsagen
        </Title>
        {presets.length === 0 ? (
          <Text size="xs" c="dimmed">
            Lade Schnell-Durchsagen …
          </Text>
        ) : (
          <SimpleGrid cols={2} spacing="xs">
            {presets.map((p) => (
              <Button
                key={p.id}
                variant="light"
                h="auto"
                py="xs"
                disabled={sendingTts}
                onClick={() => void triggerTts(p.text, p.icon, p.id)}
              >
                <Stack gap={2} align="center">
                  <Text size="lg">{p.icon || '📢'}</Text>
                  <Text size="xs" fw={600}>
                    {p.label || p.text}
                  </Text>
                </Stack>
              </Button>
            ))}
          </SimpleGrid>
        )}
      </Card>

      <Card bg="#1B202B">
        <Title order={5} mb="xs">
          💬 Freitext vorlesen
        </Title>
        <Textarea
          rows={3}
          maxLength={200}
          placeholder="z. B. Oma und Opa sind da!"
          value={ttsText}
          onChange={(e) => setTtsText(e.currentTarget.value)}
          mb="xs"
        />
        <Group gap="xs" mb="sm">
          <Select
            w={82}
            value={ttsIcon}
            onChange={(v) => v && setTtsIcon(v)}
            data={['📢', '🍽️', '🦷', '🛏️', '👋', '❤️']}
          />
          <Button
            style={{ flex: 1 }}
            loading={sendingTts}
            disabled={!ttsText.trim()}
            leftSection={<Send size={15} />}
            onClick={() => void triggerTts(ttsText.trim(), ttsIcon)}
          >
            Durchsage senden
          </Button>
        </Group>
        <Switch
          label="Vorherige Wiedergabe danach fortsetzen"
          checked={resumePlayback}
          onChange={(e) => setResumePlayback(e.currentTarget.checked)}
        />
      </Card>

      <Card bg="#1B202B">
        <Title order={5} mb={4}>
          🎙️ Sprachnachricht aufnehmen
        </Title>
        <Text size="xs" c="dimmed" mb="xs">
          Direktaufnahme im Browser (über HTTPS) oder Audio-Datei / Handy-Aufnahme senden.
        </Text>
        <TextInput
          placeholder="Optionale Anzeige-Nachricht"
          maxLength={200}
          value={voiceCaption}
          onChange={(e) => setVoiceCaption(e.currentTarget.value)}
          mb="xs"
        />
        <Group gap="xs" mb="xs">
          <Button
            color={recording ? 'red' : 'orange'}
            variant="light"
            style={{ flex: 1 }}
            disabled={!supportsRecorder || uploadingVoice}
            leftSection={recording ? <Square size={15} /> : <Mic size={15} />}
            onClick={() => void toggleRecording()}
          >
            {!supportsRecorder
              ? 'Direktaufnahme benötigt HTTPS'
              : recording
                ? 'Aufnahme stoppen'
                : recordedBlob
                  ? 'Neu aufnehmen'
                  : 'Aufnahme starten'}
          </Button>
          {recordedBlob && (
            <Button
              color="green"
              loading={uploadingVoice}
              leftSection={<Send size={15} />}
              onClick={() => void uploadAudio(recordedBlob.blob, `aufnahme${recordedBlob.ext}`)}
            >
              Senden
            </Button>
          )}
        </Group>

        <input
          ref={fileInputRef}
          type="file"
          accept="audio/*"
          capture
          style={{ display: 'none' }}
          onChange={(e) => {
            const file = e.currentTarget.files?.[0]
            if (file) void uploadAudio(file, file.name || 'sprachnachricht.m4a')
            e.currentTarget.value = ''
          }}
        />
        <Button
          fullWidth
          variant="subtle"
          loading={uploadingVoice}
          leftSection={<Upload size={15} />}
          onClick={() => fileInputRef.current?.click()}
        >
          Audio aufnehmen / Datei wählen
        </Button>
      </Card>
    </Stack>
  )
}
