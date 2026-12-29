// How many visitors a demo server can take (docs/demo.md): starts that many demos, then has each visitor open pages like a person does.
// Only for a test server of your own, straight at the API (not through Caddy), because it gives every visitor an address of their own:
//   node scripts/demo-load.mjs http://localhost:5080 100 60
const [base, visitors = "50", seconds = "60"] = process.argv.slice(2);
if (!base) { console.error("usage: demo-load.mjs <address of the API> [visitors] [seconds]"); process.exit(1); }

const overview = ["me", "preferences", "networth", "reports/cashflow?months=6", "reports/balance?months=6", "planned", "accounts", "entries/recent?limit=8", "stock/expiring?days=3", "shopping", "communities", "documents"];
const pages = [overview, ["accounts", "categories", "projects"], ["items", "documents"], ["forecasts"], ["projects"], ["documents"], ["shopping", "shopping-lists"]];
const took = { start: [], read: [] }, refused = {};

async function ask(kind, path, visitor, init = {}) {
  const from = performance.now();
  const r = await fetch(base + path, { ...init, headers: { "X-Ctrack-Csrf": "1", "X-Forwarded-For": `10.${visitor >> 16 & 255}.${visitor >> 8 & 255}.${visitor & 255}`, "X-Forwarded-Proto": "https", ...init.headers } });
  await r.arrayBuffer();
  took[kind].push(performance.now() - from);
  if (!r.ok) refused[`${r.status} ${path}`] = (refused[`${r.status} ${path}`] ?? 0) + 1;
  return r;
}
const wait = (ms) => new Promise((done) => setTimeout(done, ms));

async function visit(visitor, until) {
  const r = await ask("start", "/auth/demo", visitor, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ language: visitor % 2 ? "en" : "sl" }) });
  const Cookie = r.headers.getSetCookie().map((c) => c.split(";")[0]).join("; ");
  if (!Cookie) return;
  for (let page = 0; Date.now() < until; page = Math.floor(Math.random() * pages.length)) {
    await Promise.all(pages[page].map((p) => ask("read", `/api/${p}`, visitor, { headers: { Cookie } })));
    await wait(3000 + Math.random() * 7000); // somebody looks at it
  }
}

const count = Number(visitors), until = Date.now() + Number(seconds) * 1000;
// They come within the first third of the time.
await Promise.all(Array.from({ length: count }, async (_, i) => { await wait((i / count) * Number(seconds) * 333); await visit(i + 1, until); }));
for (const [kind, all] of Object.entries(took)) {
  all.sort((a, b) => a - b);
  const at = (p) => Math.round(all[Math.min(all.length - 1, Math.floor(all.length * p))] ?? 0);
  console.log(`${kind}: ${all.length} requests, half within ${at(0.5)} ms, 95 % within ${at(0.95)} ms, slowest ${at(1)} ms`);
}
console.log("refused:", Object.keys(refused).length ? refused : "none");
