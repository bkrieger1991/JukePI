import { Button, Divider, Group, Modal, Paper, Stack, Text } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { Copy, ExternalLink, QrCode, ShieldCheck } from 'lucide-react'
import { QRCodeSVG } from 'qrcode.react'
import { useEffect, useState } from 'react'

interface SmartphoneQrModalProps {
  opened: boolean
  onClose: () => void
}

export function SmartphoneQrModal({ opened, onClose }: SmartphoneQrModalProps) {
  const [urls, setUrls] = useState<{ webappUrl: string; setupUrl: string }>({
    webappUrl: '',
    setupUrl: ''
  })

  useEffect(() => {
    if (!opened) return
    void window.jonibox.transport.getWebappUrls().then(setUrls)
  }, [opened])

  const copyUrl = async (url: string, label: string) => {
    await navigator.clipboard.writeText(url)
    notifications.show({
      title: 'Kopiert',
      message: `${label} wurde in die Zwischenablage kopiert.`,
      color: 'green'
    })
  }

  return (
    <Modal
      opened={opened}
      onClose={onClose}
      title={
        <Group gap="xs">
          <QrCode size={18} />
          <Text fw={600}>Smartphone-App (Eltern-PWA)</Text>
        </Group>
      }
      size="md"
    >
      <Stack gap="md">
        <Text size="sm" c="dimmed">
          Scanne den QR-Code mit der Smartphone-Kamera, um die JoniBox Eltern-App direkt im Browser
          zu öffnen oder auf dem Homescreen zu installieren.
        </Text>

        {urls.webappUrl && (
          <Paper withBorder p="md" bg="#232A38">
            <Stack align="center" gap="sm">
              <Paper p="sm" bg="#ffffff" radius="md">
                <QRCodeSVG value={urls.webappUrl} size={180} level="M" />
              </Paper>
              <Text size="xs" c="dimmed" ta="center" style={{ wordBreak: 'break-all' }}>
                {urls.webappUrl}
              </Text>
              <Group gap="xs">
                <Button
                  size="xs"
                  variant="light"
                  leftSection={<Copy size={14} />}
                  onClick={() => void copyUrl(urls.webappUrl, 'App-URL')}
                >
                  URL kopieren
                </Button>
                <Button
                  size="xs"
                  leftSection={<ExternalLink size={14} />}
                  onClick={() => void window.jonibox.system.openExternal(urls.webappUrl)}
                >
                  Im Browser öffnen
                </Button>
              </Group>
            </Stack>
          </Paper>
        )}

        <Divider label="HTTPS Zertifikat-Einrichtung (optional)" labelPosition="center" />

        {urls.setupUrl && (
          <Paper withBorder p="sm" bg="#232A38">
            <Group justify="space-between" wrap="nowrap">
              <Group gap="xs" style={{ minWidth: 0 }}>
                <ShieldCheck size={16} color="#38BDF8" />
                <Text size="xs" truncate>
                  {urls.setupUrl}
                </Text>
              </Group>
              <Group gap="xs">
                <Button
                  size="xs"
                  variant="subtle"
                  onClick={() => void copyUrl(urls.setupUrl, 'Setup-URL')}
                >
                  Kopieren
                </Button>
                <Button
                  size="xs"
                  variant="light"
                  onClick={() => void window.jonibox.system.openExternal(urls.setupUrl)}
                >
                  Öffnen
                </Button>
              </Group>
            </Group>
          </Paper>
        )}
      </Stack>
    </Modal>
  )
}
