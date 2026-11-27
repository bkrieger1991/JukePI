/* JoniBox Parent PWA Service Worker (root scope '/') */

const CACHE_NAME = 'jonibox-pwa-v5'
const APP_SHELL_URLS = [
  '/',
  '/manifest.webmanifest',
  '/web/icons/icon-192.png',
  '/web/icons/icon-512.png'
]

self.addEventListener('install', (event) => {
  event.waitUntil(
    caches.open(CACHE_NAME).then((cache) => cache.addAll(APP_SHELL_URLS)).catch(() => undefined)
  )
  self.skipWaiting()
})

self.addEventListener('activate', (event) => {
  event.waitUntil(
    caches.keys().then((keys) =>
      Promise.all(keys.filter((key) => key !== CACHE_NAME).map((key) => caches.delete(key)))
    )
  )
  self.clients.claim()
})

self.addEventListener('fetch', (event) => {
  const req = event.request
  if (req.method !== 'GET') {
    return
  }

  const url = new URL(req.url)
  if (url.origin !== self.location.origin) {
    return
  }

  // Never cache live API telemetry, mutations, or certificate onboarding endpoints.
  if (url.pathname.startsWith('/api/') || url.pathname.startsWith('/setup')) {
    return
  }

  // Network-first for HTML navigation & root shell so new deployments take effect immediately.
  if (req.mode === 'navigate' || url.pathname === '/' || url.pathname === '/manifest.webmanifest') {
    event.respondWith(
      fetch(req)
        .then((response) => {
          if (response && response.ok && response.type === 'basic') {
            const copy = response.clone()
            caches.open(CACHE_NAME).then((cache) => cache.put(req, copy)).catch(() => undefined)
          }
          return response
        })
        .catch(() =>
          caches.match(req).then((cached) => cached || caches.match('/'))
        )
    )
    return
  }

  // Hashed Vite assets & icons: cache-first with background revalidation.
  event.respondWith(
    caches.match(req).then((cached) => {
      const networkFetch = fetch(req)
        .then((response) => {
          if (response && response.ok && response.type === 'basic') {
            const copy = response.clone()
            caches.open(CACHE_NAME).then((cache) => cache.put(req, copy)).catch(() => undefined)
          }
          return response
        })
        .catch(() => cached || new Response('Offline', { status: 503, statusText: 'Offline' }))

      return cached || networkFetch
    })
  )
})
