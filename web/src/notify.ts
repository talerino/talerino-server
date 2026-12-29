import { api } from "./api";
import { language } from "./t";

/** Notifications of this browser (docs/notifications.md). The browser keeps its half; the server keeps an address and two keys to write to it. */
export type Kind = "events" | "payments" | "documents" | "warranties" | "food";
export interface Device { id: string; name: string; createdAt: string; sentAt: string | null; /** Which one it is, without telling the address. */ mark: string }
export interface Notify { /** The server's public key. */ key: string; settings: { kinds: Kind[]; morning: string; details: boolean }; devices: Device[] }

export const canNotify = () => "serviceWorker" in navigator && "PushManager" in window && "Notification" in window;
/** There it only works from the home screen. */
export const isApple = () => /iPhone|iPad/.test(navigator.userAgent) || (navigator.userAgent.includes("Macintosh") && navigator.maxTouchPoints > 1);
export const isBlocked = () => canNotify() && Notification.permission === "denied";

const bytes = (key: string) => Uint8Array.from(atob(key.replace(/-/g, "+").replace(/_/g, "/")), (c) => c.charCodeAt(0));
const same = (a: ArrayBuffer | null, b: Uint8Array) => !!a && a.byteLength === b.length && new Uint8Array(a).every((x, i) => x === b[i]);
const registration = async () => (canNotify() ? await navigator.serviceWorker.getRegistration() : undefined);
const subscription = async () => (await (await registration())?.pushManager.getSubscription()) ?? null;

async function markOf(s: PushSubscription): Promise<string> {
  const hash = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(s.endpoint));
  return [...new Uint8Array(hash)].map((b) => b.toString(16).padStart(2, "0")).join("");
}
/** The mark of this browser, if it is signed up. */
export async function here(): Promise<string | null> {
  const s = await subscription();
  return s && markOf(s);
}

/** Like "Chrome, Android": enough to tell one's devices apart. */
function nameOf(agent: string): string {
  const browser = /Edg/.test(agent) ? "Edge" : /OPR/.test(agent) ? "Opera" : /SamsungBrowser/.test(agent) ? "Samsung Internet" : /Firefox|FxiOS/.test(agent) ? "Firefox" : /Chrome|CriOS/.test(agent) ? "Chrome" : /Safari/.test(agent) ? "Safari" : "";
  const system = /Android/.test(agent) ? "Android" : /iPhone/.test(agent) ? "iPhone" : isApple() ? "iPad" : /Windows/.test(agent) ? "Windows" : /Mac/.test(agent) ? "Mac" : /Linux/.test(agent) ? "Linux" : "";
  return [browser, system].filter(Boolean).join(", ");
}

async function signUp(key: string): Promise<void> {
  const worker = (await registration()) ?? (await navigator.serviceWorker.ready);
  let s = await worker.pushManager.getSubscription();
  // Made for another key pair of the server: useless.
  if (s && !same(s.options.applicationServerKey, bytes(key))) { await s.unsubscribe(); s = null; }
  s ??= await worker.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: bytes(key) });
  const { endpoint, keys } = s.toJSON();
  try { await api.post("/api/notifications/devices", { endpoint, p256dh: keys?.p256dh, auth: keys?.auth, name: nameOf(navigator.userAgent), language: language() }); }
  catch (e) { await s.unsubscribe(); throw e; }
}

/** Asks the person first; the browser does that. False: they said no. */
export async function turnOn(key: string): Promise<boolean> {
  if ((await Notification.requestPermission()) !== "granted") return false;
  await signUp(key);
  return true;
}

export async function turnOff(): Promise<void> {
  const s = await subscription();
  if (!s) return;
  const mark = await markOf(s);
  await s.unsubscribe(); // first: from here on nothing arrives, whatever the server says
  const device = (await api.get<Notify>("/api/notifications")).devices.find((d) => d.mark === mark);
  if (device) await api.del(`/api/notifications/devices/${device.id}`);
}

/** When the app is opened: the time zone and the language may be others by now, the server's key too, or the device was removed elsewhere. */
export async function refresh(): Promise<void> {
  const s = await subscription();
  if (!s || Notification.permission !== "granted") return;
  const state = await api.get<Notify>("/api/notifications");
  const mark = await markOf(s);
  if (state.devices.some((d) => d.mark === mark)) await signUp(state.key);
  else await s.unsubscribe();
}
