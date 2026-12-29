import { useQuery } from "@tanstack/react-query";
import { Link } from "react-router";
import { api, type EventRow } from "./api";
import { Choose } from "./Choose";
import { addDays, date, today } from "./format";
import { Icon } from "./icons";
import { repeat } from "./planned";
import { Field } from "./ui";
import { t, tx } from "./t";

export const useEvents = () => useQuery({ queryKey: ["events"], queryFn: () => api.get<EventRow[]>("/api/events") });
export const eventKeys = [["events"], ["calendar"], ["planned"], ["entry-event"]];

const length = (e: EventRow) => Math.round((Date.parse(e.endsOn) - Date.parse(e.startsOn)) / 86_400_000);
/** From when to when, for the date of it that begins on that day. */
export function when(e: EventRow, on: string): string {
  const until = addDays(on, length(e));
  if (until !== on) return `${date(on)}${e.startsAt ? ` ${e.startsAt}` : ""} – ${date(until)}${e.endsAt ? ` ${e.endsAt}` : ""}`;
  return e.startsAt ? `${date(on)}, ${e.startsAt}${e.endsAt ? ` – ${e.endsAt}` : ""}` : date(on);
}
export const repeatsOf = (e: EventRow) => (e.intervalUnit ? repeat(e.intervalCount, e.intervalUnit) : t("Once"));
const minutes: [number, string][] = [[0, t("When it starts")], [15, t("15 minutes before")], [60, t("1 hour before")], [120, t("2 hours before")]];
const days: [number, string][] = [[1440, t("1 day before")], [2880, t("2 days before")], [10_080, t("1 week before")], [20_160, t("2 weeks before")]];
/** What can be chosen: a whole day has no hours before it. */
export const reminders = (timed: boolean) => (timed ? [...minutes, ...days] : days);
/** How long until then, for the near future. */
export function soon(on: string): string | null {
  const days = Math.round((Date.parse(on) - Date.parse(today())) / 86_400_000);
  return days < 0 ? t("In progress") : days === 0 ? t("Today") : days === 1 ? t("Tomorrow") : days <= 14 ? t("In {0} days", days) : null;
}

/** The events about a record, on its own page: what is ahead, and what has been done. */
export function EventsOf({ kind, id, canAdd }: { kind: "project" | "item"; id: string; canAdd: boolean }) {
  const events = useEvents();
  const here = (events.data ?? []).filter((e) => (kind === "project" ? e.projectId : e.itemId) === id);
  if (!here.length && !canAdd) return null;
  return (
    <div className="attached" role="group" aria-label={t("Events")}>
      <div className="row between">
        <b><Icon name="calendar" size={18} />{t("Events")}{here.length > 0 && <span className="chip">{here.length}</span>}</b>
        {canAdd && <Link className="btn small" to={`/events?new=1&${kind}=${id}`}>{t("Add event")}</Link>}
      </div>
      {here.map((e) => (
        <div key={e.id} className="row between">
          <Link to={`/events?open=${e.id}`}>{e.title}</Link>
          <span className="muted small">{e.nextOn ? when(e, e.nextOn) : e.lastOn && date(e.lastOn)}{e.doneOn && ` · ${t("done on {0}", date(e.doneOn))}`}</span>
        </div>
      ))}
    </div>
  );
}

/** Which event a payment is for. Hidden for people without events. */
export function EventSelect({ value, onChange }: { value: string | null; onChange: (v: string | null) => void }) {
  const events = useEvents();
  // Those ahead, and those that were lately: a payment often comes after. Others are chosen on the event's own page.
  const since = addDays(today(), -90);
  const open = (events.data ?? []).filter((e) => e.id === value || (e.canEdit && (e.nextOn || (e.lastOn && e.lastOn >= since))));
  if (!open.length) return null;
  const chosen = open.find((e) => e.id === value);
  return (
    <>
      <Field label={t("Event")}>
        <Choose value={value ?? ""} onChange={(e) => onChange(e.target.value || null)}>
          <option value="">{t("None")}</option>
          {open.map((e) => <option key={e.id} value={e.id}>{`${e.title} (${date(e.nextOn ?? e.lastOn ?? e.startsOn)})`}</option>)}
        </Choose>
      </Field>
      {chosen?.communityId && <p className="muted small wide">{tx("All members of {0} can view the date and amount of this entry.", chosen.title)}</p>}
    </>
  );
}
