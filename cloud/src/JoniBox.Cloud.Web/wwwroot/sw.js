/* JoniBox Cloud PWA Service Worker
 * Caches only static shell assets and the German offline fallback page.
 * Never intercepts /_blazor, /account/*, /callback, /api/*, or /ws/*.
 */

const CACHE_NAME = 'jonibox-cloud-static-v1';
const STATIC_ASSETS = [
  '/offline.html',
  '/manifest.webmanifest',
  '/app.css',
  '/icons/icon-192.png',
  '/icons/icon-512.png',
  '/icons/icon-512-maskable.png'
];

self.addEventListener('install', (event) => {
  event.waitUntil(
    caches.open(CACHE_NAME)
      .then((cache) => cache.addAll(STATIC_ASSETS))
      .catch(() => undefined)
  );
  self.skipWaiting();
});

self.addEventListener('activate', (event) => {
  event.waitUntil(
    caches.keys().then((keys) =>
      Promise.all(
        keys
          .filter((key) => key !== CACHE_NAME)
          .map((key) => caches.delete(key))
      )
    )
  );
  self.clients.claim();
});

self.addEventListener('fetch', (event) => {
  const req = event.request;
  if (req.method !== 'GET') {
    return;
  }

  const url = new URL(req.url);
  if (url.origin !== self.location.origin) {
    return;
  }

  // Strictly bypass dynamic Blazor circuits, authentication, APIs, and WebSockets.
  if (
    url.pathname.startsWith('/_blazor') ||
    url.pathname.startsWith('/account/') ||
    url.pathname.startsWith('/signin-oidc') ||
    url.pathname.startsWith('/signout-callback-oidc') ||
    url.pathname.startsWith('/api/') ||
    url.pathname.startsWith('/ws/') ||
    url.pathname === '/health'
  ) {
    return;
  }

  // Network-first for HTML page navigations with German offline fallback.
  if (req.mode === 'navigate') {
    event.respondWith(
      fetch(req).catch(() => caches.match('/offline.html'))
    );
    return;
  }

  // Cache-first with background refresh for static assets (icons, CSS, manifest, MudBlazor assets).
  const isStaticAsset =
    url.pathname.startsWith('/icons/') ||
    url.pathname.startsWith('/_content/') ||
    url.pathname === '/app.css' ||
    url.pathname === '/manifest.webmanifest' ||
    url.pathname === '/offline.html';

  if (!isStaticAsset) {
    return;
  }

  event.respondWith(
    caches.match(req).then((cached) => {
      const networkFetch = fetch(req)
        .then((response) => {
          if (response && response.ok && response.type === 'basic') {
            const copy = response.clone();
            caches.open(CACHE_NAME).then((cache) => cache.put(req, copy)).catch(() => undefined);
          }
          return response;
        })
        .catch(() => cached || new Response('Offline', { status: 503, statusText: 'Offline' }));

      return cached || networkFetch;
    })
  );
});
