/* JoniBox Parent PWA Service Worker (root scope '/') */

const CACHE_NAME = "jonibox-pwa-v3";
const APP_SHELL_URLS = [
  "/",
  "/manifest.webmanifest",
  "/web/styles.css",
  "/web/api.js",
  "/web/app.js",
  "/web/views/home.js",
  "/web/views/announce.js",
  "/web/views/alarms.js",
  "/web/views/library.js",
  "/web/views/settings.js",
  "/web/icons/icon-192.png",
  "/web/icons/icon-512.png"
];

self.addEventListener("install", (event) => {
  event.waitUntil(
    caches.open(CACHE_NAME).then((cache) => cache.addAll(APP_SHELL_URLS)).catch(() => undefined)
  );
  self.skipWaiting();
});

self.addEventListener("activate", (event) => {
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

self.addEventListener("fetch", (event) => {
  const req = event.request;
  if (req.method !== "GET") {
    return;
  }

  const url = new URL(req.url);
  if (url.origin !== self.location.origin) {
    return;
  }

  // Never cache live API telemetry, mutations, or certificate onboarding endpoints.
  if (url.pathname.startsWith("/api/") || url.pathname.startsWith("/setup")) {
    return;
  }

  // App shell: cache-first with background revalidation; fall back to cached '/' on offline navigations.
  event.respondWith(
    caches.match(req).then((cached) => {
      const networkFetch = fetch(req)
        .then((response) => {
          if (response && response.ok && response.type === "basic") {
            const copy = response.clone();
            caches.open(CACHE_NAME).then((cache) => cache.put(req, copy)).catch(() => undefined);
          }
          return response;
        })
        .catch(() => {
          if (cached) {
            return cached;
          }
          if (req.mode === "navigate") {
            return caches.match("/");
          }
          return new Response("Offline", { status: 503, statusText: "Offline" });
        });

      return cached || networkFetch;
    })
  );
});
