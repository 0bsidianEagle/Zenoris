self.addEventListener("install", (event) => {
  self.skipWaiting();
});

self.addEventListener("activate", (event) => {
  event.waitUntil(self.clients.claim());
});

self.addEventListener("push", (event) => {
  let payload = {
    title: "Zenoris - Yeni Bildiri",
    body: "Bir kanalda yeni paylaşım yapıldı.",
    channel: "genel",
    url: "/?channel=genel"
  };

  if (event.data) {
    try {
      const parsed = event.data.json();
      payload = { ...payload, ...parsed };
    } catch {
      payload.body = event.data.text() || payload.body;
    }
  }

  const targetUrl = payload.url || `/?channel=${encodeURIComponent(payload.channel || "genel")}`;

  const options = {
    body: payload.body,
    icon: "/zenoris-icon.png",
    badge: "/zenoris-icon.png",
    tag: `zenoris-${payload.channel || "genel"}`,
    renotify: true,
    vibrate: [180, 80, 180],
    data: {
      url: targetUrl,
      channel: payload.channel || "genel"
    }
  };

  event.waitUntil(
    self.registration.showNotification(payload.title, options)
  );
});

self.addEventListener("notificationclick", (event) => {
  event.notification.close();
  const data = event.notification.data || {};
  const targetUrl = data.url || "/";

  event.waitUntil(
    self.clients.matchAll({ type: "window", includeUncontrolled: true }).then((clientList) => {
      for (const client of clientList) {
        if ("focus" in client) {
          client.postMessage({
            type: "OPEN_CHANNEL",
            channel: data.channel || "genel"
          });
          return client.focus();
        }
      }
      if (self.clients.openWindow) {
        return self.clients.openWindow(targetUrl);
      }
      return null;
    })
  );
});
