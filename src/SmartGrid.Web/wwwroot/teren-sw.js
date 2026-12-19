// Keeps the crew's pages on the phone, so that they open without a signal. The network always comes first: a page from
// the phone is only what was true when it was last loaded, and the page itself says since when there is no connection.
const pages = 'teren-strane-v1', files = 'teren-datoteke-v1';
// The texts in the language of the installation; without them the page says it in Serbian.
try { importScripts('/teren/jezik.js'); } catch { }
const t = text => self.dmsText?.[text] || text;

self.addEventListener('install', () => self.skipWaiting());
self.addEventListener('activate', event => event.waitUntil((async () => {
    for (const name of await caches.keys()) if (![pages, files].includes(name)) await caches.delete(name);
    await self.clients.claim();
})()));

self.addEventListener('message', event => {
    // Signing out leaves nothing of the orders on the phone.
    if (event.data === 'odjava') event.waitUntil(Promise.all([caches.delete(pages), caches.delete(files)]));
});

self.addEventListener('fetch', event => {
    const request = event.request, url = new URL(request.url);
    if (request.method !== 'GET' || url.origin !== location.origin) return;
    if (request.mode === 'navigate' && url.pathname.startsWith('/teren')) return event.respondWith(page(request));
    if (/\.(css|js|svg|png|woff2?)$/.test(url.pathname)) return event.respondWith(file(request));
});

async function page(request) {
    const cache = await caches.open(pages);
    try {
        const response = await fetch(request, { signal: AbortSignal.timeout(8000) });
        // Signed out: what the phone keeps belongs to somebody who is no longer here.
        if (response.redirected && new URL(response.url).pathname.startsWith('/nalog')) await caches.delete(pages);
        else if (response.ok) await cache.put(request, response.clone());
        return response;
    } catch {
        const kept = await cache.match(request, { ignoreSearch: true });
        if (kept) return kept;
        return new Response(`<!DOCTYPE html><html lang="${self.dmsLang || 'en'}" dir="${self.dmsDir || 'ltr'}"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">`
            + `<title>${t('Nema veze')}</title><body style="font-family:system-ui;padding:1rem"><h1>${t('Nema veze')}</h1><p>${t('Ova strana nije sačuvana na telefonu.')} `
            + `<a href="/teren">${t('Moji nalozi')}</a> ${t('se otvaraju i bez signala ako su jednom učitani.')}</p><p>${t('Za hitno pozovi dispečera.')}</p></body></html>`,
            { status: 503, headers: { 'Content-Type': 'text/html; charset=utf-8' } });
    }
}

async function file(request) {
    const cache = await caches.open(files);
    const kept = await cache.match(request);
    const fresh = fetch(request).then(response => { if (response.ok) cache.put(request, response.clone()); return response; }).catch(() => null);
    return kept ?? (await fresh) ?? Response.error();
}
