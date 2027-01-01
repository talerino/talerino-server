# Notifications
Summary: Messages to a phone or computer, also when the app is closed (web push): before an event, and one summary in the morning of what is due. Made by the API as the person they are for, sealed so that the browser's maker can't read them.
Code: db/migrations/0058_notifications.sql, src/Ctrack.Api/WebPush.cs, src/Ctrack.Api/Notifications.cs, web/public/sw.js, web/src/notify.ts, web/src/pages/Notifications.tsx
Related: events.md, calendar.md, security-privacy.md
Last updated: 2027-01-02

## What is sent

- **Timed events** with `events.remind_minutes`: so long before the start; one that is over by more than ten minutes is not told any more. The key holds the start, so an event that is moved is told again.
- **One summary a day**, from the chosen time on and for four hours, only if there is something: events today, and whole-day events whose reminder day it is; payments on the due date, one and seven days after; documents and notice periods 30, 7 and 0 days before; warranties 30 days before; food 2 and 0 days before. Each thing speaks up on a few days instead of every morning.
- Dates come from `app.agenda` and `app.event_dates` (calendar.md), read with the person's own rights. What is shared is told to every member who has switched it on; everyone has their own settings.
- Only counts, unless the person allows names and amounts: a message is shown on a locked screen.
- In the language (frontend.md, Languages) and time zone the app was last opened with (`push_settings`).

## How

- `Notifications` looks once a minute at everybody with a device (`app.push_people`, active accounts only). `push_sent` is written before sending, so nothing comes twice after a restart. If no device took the message, the row is deleted and it is tried again within its time.
- Each browser is a row in `push_devices`. The API seals each message for that browser (RFC 8291) and signs it with the server's key pair (RFC 8292). There is no library for it: it is a page of code, tested with the example of the standard.
- The key pair is made on first use (`push_server`), the private half sealed with the API's key ring. If the key ring is lost, a new pair is made and each device signs up again when the app is opened there.
- A service answers 404 or 410 when a browser is gone; the row is deleted. When the app is opened, `refresh()` renews time zone, language and keys, or signs the browser off if the device was removed elsewhere. Signing out turns notifications off on that device.

## Rules

- The address of a device comes from whoever is signed in, and the server writes to it. Only the services of the browsers' makers are allowed (`WebPush.IsKnown`), over https on the usual port, without redirects. A new browser's service needs a line there.
- The server must be able to reach these services. Nothing has to reach the server.
- It needs https in the browser, and on an iPhone or iPad the app on the home screen.
- Logs hold the service's host and its answer, never whom a message is for or what it says.
- Not in backups (users switch it on again) and closed on a demo server.
