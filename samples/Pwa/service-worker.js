const cacheName = configuration.cachePrefix + configuration.release;
const shell = new Set(configuration.shell);
const modules = new Set(configuration.modules);

self.addEventListener("install", event => {
    event.waitUntil((async () => {
        const cache = await caches.open(cacheName);
        await cache.addAll([...shell].map(path => new Request(path, { cache: "reload" })));
        await self.skipWaiting();
    })());
});

self.addEventListener("activate", event => {
    event.waitUntil((async () => {
        const existing = await caches.keys();
        await Promise.all(existing.filter(key => key.startsWith(configuration.cachePrefix) && key !== cacheName)
            .map(key => caches.delete(key)));
        await self.clients.claim();
    })());
});

self.addEventListener("fetch", event => {
    const { request } = event;
    const url = new URL(request.url);
    if (request.method !== "GET" || url.origin !== self.location.origin
        || /^\/(api|auth|_omny|typescript)(\/|$)/.test(url.pathname)) return;

    if (request.mode === "navigate") {
        event.respondWith(fetch(request).catch(async () => {
            const cache = await caches.open(cacheName);
            return await cache.match("/index.html") ?? Response.error();
        }));
    } else if (modules.has(url.pathname)) {
        event.respondWith((async () => {
            const cache = await caches.open(cacheName);
            const cached = await cache.match(request);
            if (cached) return cached;
            const response = await fetch(request);
            if (response.ok) await cache.put(request, response.clone());
            return response;
        })());
    } else if (shell.has(url.pathname)) {
        event.respondWith(fetch(request).catch(async () => {
            const cache = await caches.open(cacheName);
            return await cache.match(url.pathname) ?? Response.error();
        }));
    }
});
