import { useCallback, useState } from "react";
import { plain } from "./Choose";
import { FreeInput } from "./FreeInput";
import { Icon } from "./icons";
import { t, tx } from "./t";

export const maxTags = 20;

/** Adds what was typed, separated by commas. A tag that is known already keeps its spelling, so "car" and "Car" don't become two. */
export function withTags(tags: string[], typed: string, known: string[]): string[] {
  const all = [...tags];
  for (const word of typed.split(",").map((x) => x.trim()).filter(Boolean)) {
    if (!all.some((x) => plain(x) === plain(word))) all.push(known.find((x) => plain(x) === plain(word)) ?? word);
  }
  return all;
}

/** Tags of a record: each a label that can be removed, and a field that suggests the ones in use. */
export function TagInput({ id, tags, onChange, typed, onType, known }: {
  id?: string; tags: string[]; onChange: (tags: string[]) => void; /** What stands in the field and is no tag yet; saving takes it too. */ typed: string; onType: (text: string) => void; known: string[];
}) {
  const [asked, setAsked] = useState(0); // a new field after each tag, so that its list starts closed and complete
  const focus = useCallback((el: HTMLInputElement | null) => el?.focus(), []); // ready for the next tag
  const add = (text: string) => { onChange(withTags(tags, text, known)); onType(""); setAsked((n) => n + 1); };
  const free = known.filter((x) => !tags.some((y) => plain(x) === plain(y)));
  return (
    <div className="tags">
      {tags.length > 0 && (
        <div className="row">
          {tags.map((x) => <button key={x} type="button" className="chip pickable" aria-label={t("Remove tag {0}", x)} onClick={() => onChange(tags.filter((y) => y !== x))}>{x}<Icon name="close" size={14} /></button>)}
        </div>
      )}
      {tags.length < maxTags && (
        // Enter adds the tag instead of saving the form, unless a suggestion was chosen with it.
        <div onKeyDown={(e) => { if (e.key === "Enter" && !e.defaultPrevented && typed.trim()) { e.preventDefault(); add(typed); } }}>
          <FreeInput key={asked} inputRef={asked ? focus : undefined} id={id} label={t("Tags in use")} options={free.map((name) => ({ name }))} value={typed} maxLength={40} placeholder={t("Add a tag")}
            onChange={(text) => (text.includes(",") ? add(text) : onType(text))} onPick={(x) => add(x.name)} none={typed.trim() ? tx("Press Enter to add “{0}”.", typed.trim()) : undefined} />
        </div>
      )}
    </div>
  );
}
