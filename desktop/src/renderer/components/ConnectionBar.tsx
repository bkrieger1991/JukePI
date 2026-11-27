import { Badge, Button, Group, NumberInput, Paper, PasswordInput, TextInput } from '@mantine/core'
import { useQueryClient } from '@tanstack/react-query'
import { Plug, Radar, Wifi, WifiOff } from 'lucide-react'
import { useConnectionStore } from '../store/connectionStore'

export function ConnectionBar() {
  const queryClient = useQueryClient()
  const {
    host,
    port,
    apiToken,
    connected,
    searching,
    health,
    setParams,
    connectManual,
    autoDiscover
  } = useConnectionStore()

  const handleConnect = async () => {
    const res = await connectManual()
    if (res.connected) {
      void queryClient.invalidateQueries()
    }
  }

  const handleDiscover = async () => {
    const res = await autoDiscover()
    if (res.connected) {
      void queryClient.invalidateQueries()
    }
  }

  return (
    <Paper withBorder p="xs" px="md" radius="md" bg="#1B202B">
      <Group gap="xs" wrap="wrap" justify="space-between">
        <Group gap="xs" wrap="wrap" style={{ flex: 1 }}>
          <TextInput
            size="xs"
            label="Host / IP"
            placeholder="jonibox.local"
            value={host}
            onChange={(e) => setParams(e.currentTarget.value, port, apiToken)}
            onKeyDown={(e) => {
              if (e.key === 'Enter') void handleConnect()
            }}
            w={180}
          />
          <NumberInput
            size="xs"
            label="Port"
            min={1}
            max={65535}
            value={port}
            onChange={(val) => setParams(host, Number(val) || 8080, apiToken)}
            w={90}
            hideControls
          />
          <PasswordInput
            size="xs"
            label="API-Token (optional)"
            placeholder="Token …"
            value={apiToken}
            onChange={(e) => setParams(host, port, e.currentTarget.value)}
            onKeyDown={(e) => {
              if (e.key === 'Enter') void handleConnect()
            }}
            w={160}
          />
          <Group gap="xs" mt={18}>
            <Button
              size="xs"
              variant="light"
              leftSection={<Radar size={14} />}
              loading={searching}
              onClick={() => void handleDiscover()}
            >
              Auto-Suche (mDNS)
            </Button>
            <Button
              size="xs"
              leftSection={<Plug size={14} />}
              onClick={() => void handleConnect()}
            >
              Verbinden
            </Button>
          </Group>
        </Group>

        <Group gap="xs" mt={18}>
          {connected && health ? (
            <Badge
              size="lg"
              color="green"
              variant="light"
              leftSection={<Wifi size={14} />}
            >
              {health.device_name} ({health.ip_address || health.host}
              {health.latency_ms !== null ? ` • ${health.latency_ms} ms` : ''})
            </Badge>
          ) : health?.auth_required ? (
            <Badge size="lg" color="yellow" variant="light" leftSection={<WifiOff size={14} />}>
              API-Token erforderlich
            </Badge>
          ) : (
            <Badge size="lg" color="gray" variant="light" leftSection={<WifiOff size={14} />}>
              Nicht verbunden
            </Badge>
          )}
        </Group>
      </Group>
    </Paper>
  )
}
