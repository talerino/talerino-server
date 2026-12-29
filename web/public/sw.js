// The service worker does two things. It shows notifications (at the end), and it takes the files that another app shares with Talerino ("Share > Talerino")
// and keeps them on the device until the app picks them up (src/shared.ts, same names there).
// It never stores pages or answers from the server: financial data must not stay behind in a browser cache.
const SHELF = "ctrack-shared";

self.addEventListener("install", () => self.skipWaiting());
self.addEventListener("activate", (e) => e.waitUntil(self.clients.claim()));

// The server's own limits: what is larger or of another kind would be refused there anyway.
const KINDS = /^(image\/(jpeg|png|heif|heic|tiff)|application\/pdf)$/;
const MAX_FILE = 10 * 1024 * 1024;
const MAX_ALL = 60 * 1024 * 1024;

self.addEventListener("fetch", (e) => {
  if (e.request.method !== "POST" || new URL(e.request.url).pathname !== "/share") return; // everything else goes straight to the network
  e.respondWith((async () => {
    const failed = () => Response.redirect("/receipts?shared=failed", 303);
    // Another website could send a form here. Where the browser says where it came from, it is refused; it doesn't
    // always say, so the app also asks before it uploads anything that arrives this way.
    if (e.request.referrer && new URL(e.request.referrer).origin !== self.location.origin) return failed();
    try {
      let left = MAX_ALL;
      const files = (await e.request.formData()).getAll("files")
        .filter((f) => f instanceof File && KINDS.test(f.type) && f.size > 0 && f.size <= MAX_FILE).slice(0, 20).filter((f) => (left -= f.size) >= 0);
      if (!files.length) return failed();
      const shelf = await caches.open(SHELF);
      const now = Date.now();
      await Promise.all(files.map((f, i) => shelf.put(`/shared/${now}-${i}`, new Response(f, { headers: { "Content-Type": f.type, "X-Name": encodeURIComponent(f.name) } }))));
    } catch {
      return failed();
    }
    return Response.redirect("/receipts?shared=1", 303);
  })());
});

// A notification (docs/notifications.md): shown as it comes. The server has already left out what shouldn't be on a locked screen.
self.addEventListener("push", (e) => {
  let m = {};
  try { m = e.data.json(); } catch { /* shown without words: a browser insists that something is shown */ }
  e.waitUntil(self.registration.showNotification(m.title || "Talerino", { body: m.body || "", tag: m.tag || "talerino", icon: "/icon-192.png", data: m.url }));
});
self.addEventListener("notificationclick", (e) => {
  e.notification.close();
  // Only ever a page of this app.
  const url = new URL(typeof e.notification.data === "string" ? e.notification.data : "/", self.location.origin);
  const to = url.origin === self.location.origin ? url.href : self.location.origin;
  e.waitUntil((async () => {
    const open = (await self.clients.matchAll({ type: "window" }))[0];
    if (open) try { return await (await open.focus()).navigate(to); } catch { /* it can't be led there: a new window */ }
    return self.clients.openWindow(to);
  })());
});
