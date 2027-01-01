import chapters from "./guide/chapters.json";
import { app, language } from "./t";

// The user guide: one text per chapter and language (guide/), the same that the website shows. Loaded when somebody opens it.
export interface Chapter { id: string; title: string; text: string }

const texts = import.meta.glob<{ default: Record<string, string> }>("./guide/*/index.ts");
const inLanguage = async (lang: string) => (await texts[`./guide/${lang}/index.ts`]?.())?.default ?? {};

export async function loadGuide(): Promise<Chapter[]> {
  let all = await inLanguage(language());
  // A chapter that isn't there in this language is shown in English.
  if (chapters.some(({ id }) => !all[`./${id}.md`])) all = { ...await inLanguage("en"), ...all };
  return chapters.map(({ id }) => {
    const [, title, text] = /^# (.+)\n([^]*)$/.exec(all[`./${id}.md`].replaceAll("{app}", app()))!;
    return { id, title, text };
  });
}

/** The chapter for a page: the one that names the longest part of its address. */
export function chapterOf(pathname: string): string {
  const fits = chapters.flatMap((c) => c.pages.filter((p) => pathname === p || (p !== "/" && pathname.startsWith(`${p}/`))).map((p) => ({ id: c.id, p })));
  return fits.sort((a, b) => b.p.length - a.p.length)[0]?.id ?? "start";
}
