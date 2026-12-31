// Files another app shared with Talerino: put on a shelf by public/sw.js, taken from there once.
const SHELF = "ctrack-shared";

export function registerWorker(): void {
  void dropOld().catch(() => undefined);
  if ("serviceWorker" in navigator && import.meta.env.PROD) void navigator.serviceWorker.register("/sw.js").catch(() => undefined);
}

let taking: Promise<unknown> = Promise.resolve();

/**
 * Takes the shared files off the shelf, oldest first. What was left there for more than an hour is thrown away.
 * One call after the other: two at the same moment would both get the files, and a receipt would arrive twice.
 */
export function takeShared(): Promise<File[]> {
  const mine = taking.then(take, take);
  taking = mine;
  return mine;
}

const HOUR = 3_600_000;
const sharedAt = (key: Request) => parseInt(new URL(key.url).pathname.split("/").pop() ?? "", 10);

/** Every time the app opens, also before signing in: what somebody shared and never came back for doesn't stay on the device. */
async function dropOld(): Promise<void> {
  if (!("caches" in window) || !(await caches.has(SHELF))) return;
  const shelf = await caches.open(SHELF);
  for (const key of await shelf.keys()) if (!(Date.now() - sharedAt(key) < HOUR)) await shelf.delete(key);
}

async function take(): Promise<File[]> {
  if (!("caches" in window) || !(await caches.has(SHELF))) return [];
  const shelf = await caches.open(SHELF);
  const files: File[] = [];
  for (const key of await shelf.keys()) {
    const answer = await shelf.match(key);
    if (answer && Date.now() - sharedAt(key) < HOUR) files.push(new File([await answer.blob()], decodeURIComponent(answer.headers.get("X-Name") ?? "shared"), { type: answer.headers.get("Content-Type") ?? "" }));
  }
  await dropShared();
  return files;
}

/** Whether something waits there: shared before signing in, for example. */
export async function hasShared(): Promise<boolean> {
  return "caches" in window && (await caches.has(SHELF)) && (await (await caches.open(SHELF)).keys()).length > 0;
}

/** On signing out: nothing of this person stays for the next one. */
export async function dropShared(): Promise<void> {
  if ("caches" in window) await caches.delete(SHELF);
}
