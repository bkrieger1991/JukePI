import { AppShell, Box, Group, Stack, Tabs, Text } from '@mantine/core'
import { AlarmClock, BarChart3, Compass, Library, Settings } from 'lucide-react'
import { useEffect } from 'react'
import { ConnectionBar } from './components/ConnectionBar'
import { useConnectionStore, type AppTab } from './store/connectionStore'
import { AlarmsView } from './views/AlarmsView'
import { DashboardView } from './views/DashboardView'
import { LibraryView } from './views/LibraryView'
import { MediaDiscoveryView } from './views/MediaDiscoveryView'
import { SettingsView } from './views/SettingsView'

export function App() {
  const activeTab = useConnectionStore((s) => s.activeTab)
  const setActiveTab = useConnectionStore((s) => s.setActiveTab)
  const footerMessage = useConnectionStore((s) => s.footerMessage)
  const footerTone = useConnectionStore((s) => s.footerTone)
  const lastSync = useConnectionStore((s) => s.lastSync)
  const autoDiscover = useConnectionStore((s) => s.autoDiscover)
  const setImportProgress = useConnectionStore((s) => s.setImportProgress)

  useEffect(() => {
    void autoDiscover()
  }, [autoDiscover])

  useEffect(() => {
    return window.jonibox.events.onImportProgress((update) => {
      const done = update.stage === 'completed' || update.stage === 'error' || update.stage === 'cancelled'
      setImportProgress(update, !done)
    })
  }, [setImportProgress])

  const footerColor =
    footerTone === 'success'
      ? 'green'
      : footerTone === 'warning'
        ? 'yellow'
        : footerTone === 'danger'
          ? 'red'
          : 'dimmed'

  return (
    <AppShell
      padding="md"
      footer={{ height: 32 }}
      styles={{
        main: { backgroundColor: '#12151C' },
        footer: { backgroundColor: '#1B202B', borderTop: '1px solid #2E374A' }
      }}
    >
      <AppShell.Main>
        <Stack gap="sm" maw={1440} mx="auto">
          <ConnectionBar />

          <Tabs value={activeTab} onChange={(val) => val && setActiveTab(val as AppTab)}>
            <Tabs.List mb="md">
              <Tabs.Tab value="dashboard" leftSection={<BarChart3 size={15} />}>
                Dashboard
              </Tabs.Tab>
              <Tabs.Tab value="discover" leftSection={<Compass size={15} />}>
                Entdecken & Import
              </Tabs.Tab>
              <Tabs.Tab value="library" leftSection={<Library size={15} />}>
                Bibliothek
              </Tabs.Tab>
              <Tabs.Tab value="alarms" leftSection={<AlarmClock size={15} />}>
                Wecker
              </Tabs.Tab>
              <Tabs.Tab value="settings" leftSection={<Settings size={15} />}>
                Einstellungen
              </Tabs.Tab>
            </Tabs.List>

            <Box>
              {activeTab === 'dashboard' && <DashboardView />}
              {activeTab === 'discover' && <MediaDiscoveryView />}
              {activeTab === 'library' && <LibraryView />}
              {activeTab === 'alarms' && <AlarmsView />}
              {activeTab === 'settings' && <SettingsView />}
            </Box>
          </Tabs>
        </Stack>
      </AppShell.Main>

      <AppShell.Footer px="md">
        <Group justify="space-between" h="100%">
          <Text size="xs" c={footerColor} truncate>
            {footerMessage}
          </Text>
          <Text size="xs" c="dimmed">
            Letzte Aktualisierung: {lastSync}
          </Text>
        </Group>
      </AppShell.Footer>
    </AppShell>
  )
}
