import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'

export default defineConfig({
  base: '/web/',
  publicDir: 'public',
  plugins: [react()],
  build: {
    outDir: '../jonibox/web',
    emptyOutDir: true
  },
  server: {
    proxy: {
      '/api': 'http://jonibox.local:8080',
      '/setup': 'http://jonibox.local:8080',
      '/manifest.webmanifest': 'http://jonibox.local:8080',
      '/sw.js': 'http://jonibox.local:8080'
    }
  }
})
