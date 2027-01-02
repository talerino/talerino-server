// Checks the user guide (docs/frontend.md): every chapter in every language with the same parts, and every name in bold is one the app really shows.
import { existsSync, readdirSync, readFileSync } from "node:fs";

const json = (path) => JSON.parse(readFileSync(path, "utf8"));
// Kept in step with every change. In the other languages a difference is only mentioned: a new text need not wait for all its translations.
const complete = ["en", "sl"];
const languages = readdirSync("src/guide", { withFileTypes: true }).filter((d) => d.isDirectory()).map((d) => d.name).sort((a, b) => Number(b === "en") - Number(a === "en"));
const english = new Set(Object.keys(json("src/lang/sl.json")).map((k) => k.split("#")[0]));
// Each in its language, and the English ones where a text has no translation yet.
const names = Object.fromEntries(languages.map((l) => {
  if (l === "en") return [l, english];
  const texts = json(`src/lang/${l}.json`);
  return [l, new Set([...Object.values(texts).filter((v) => typeof v === "string"), ...Object.keys(json("src/lang/sl.json")).filter((k) => !Object.hasOwn(texts, k))])];
}));
// Not names of the app, but the beginning of a paragraph.
const words = {
  en: ["Owned by the community.", "Yours, but shared."], sl: ["V lasti skupnosti.", "Vaše, a v skupni rabi."], de: ["Gehört der Gemeinschaft.", "Ihr Eintrag, aber geteilt."], it: ["Di proprietà della comunità.", "Propri, ma condivisi."],
  hr: ["U vlasništvu zajednice.", "Vaše, ali dijeljeno."], fr: ["Propriété de la communauté.", "À vous, mais partagé."], es: ["Propiedad de la comunidad.", "Suyo, pero compartido."],
};
const wrong = [];
const notes = [];
const chapters = json("src/guide/chapters.json");
for (const { id, slug, pages } of chapters) {
  const parts = {};
  for (const lang of languages) {
    const say = (what) => (complete.includes(lang) ? wrong : notes).push(what);
    const path = `src/guide/${lang}/${id}.md`;
    if (!existsSync(path)) { say(`${path} is missing`); continue; }
    const text = readFileSync(path, "utf8");
    if (!/^# .+\n\n/.test(text)) wrong.push(`${path}: begins with its title`);
    parts[lang] = text.split("\n").filter((l) => /^(#+|\d+\.|-) /.test(l)).map((l) => l.replace(/ .*/, "").replace(/\d+/, "1")).join(" ");
    for (const [, name] of text.matchAll(/\*\*(.+?)\*\*/g)) if (!names[lang].has(name) && !["Android:", "iPhone:", ...(words[lang] ?? [])].includes(name)) say(`${path}: the app has no "${name}"`);
    if (parts[lang] !== parts.en) say(`${path}: not the same parts as in English`);
  }
  // The website shows the guide in these two.
  for (const lang of complete) if (!/^[a-z0-9-]+$/.test(slug[lang] ?? "")) wrong.push(`${id}: no address in ${lang}`);
  if (!pages.length) wrong.push(`${id}: belongs to no page`);
}
for (const lang of languages) if (!existsSync(`src/guide/${lang}/index.ts`)) wrong.push(`src/guide/${lang}/index.ts is missing`);
for (const lang of languages) for (const f of readdirSync(`src/guide/${lang}`).filter((f) => f !== "index.ts")) if (!chapters.some((c) => `${c.id}.md` === f)) wrong.push(`${lang}/${f} is not in chapters.json`);
// Every page of the menu has a chapter.
for (const [, path] of readFileSync("src/places.ts", "utf8").matchAll(/\["(\/[^"]*)", t\(/g)) if (!chapters.some((c) => c.pages.some((p) => p === path || (p !== "/" && path.startsWith(`${p}/`))))) wrong.push(`No chapter for ${path}`);
if (notes.length) console.warn(notes.join("\n"));
if (wrong.length) { console.error(wrong.join("\n")); process.exit(1); }
console.log(`${chapters.length} chapters of the guide in ${languages.length} languages, their names are those of the app`);
