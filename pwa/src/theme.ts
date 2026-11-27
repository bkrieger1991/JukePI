import { createTheme } from '@mantine/core'

export const pwaTheme = createTheme({
  primaryColor: 'blue',
  defaultRadius: 'md',
  fontFamily: 'system-ui, -apple-system, BlinkMacSystemFont, Segoe UI, Roboto, sans-serif',
  colors: {
    dark: [
      '#F1F5F9',
      '#CBD5E1',
      '#94A3B8',
      '#64748B',
      '#475569',
      '#2E374A',
      '#232A38',
      '#1B202B',
      '#161A23',
      '#12151C'
    ],
    blue: [
      '#EBF4FF',
      '#D1E5FF',
      '#A3CBFF',
      '#70AEFF',
      '#4694F5',
      '#2B7DE9',
      '#1F66C2',
      '#18519B',
      '#123D75',
      '#0C2A52'
    ]
  },
  components: {
    Card: {
      defaultProps: {
        withBorder: true,
        padding: 'md',
        radius: 'md'
      }
    }
  }
})
