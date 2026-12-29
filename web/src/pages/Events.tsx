import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { Link, useSearchParams } from "react-router";
import { api, type EventDetail, type EventPayment, type EventRow, type Item, type Project } from "../api";
import { Choose } from "../Choose";
import { CurrencySelect } from "../CurrencySelect";
import { Attached } from "../documents";
import { eventKeys, reminders, repeatsOf, soon, useEvents, when } from "../events";
import { amountProblem, date, minorToInput, money, parseMoney, today } from "../format";
import { createIn, saveIn, startHome } from "../home";
import { Icon } from "../icons";
import type { Notify } from "../notify";
import { Pager, usePages } from "../paging";
import { NewButton, PageHead, PanelCard, PanelForm, Split } from "../panel";
import { Empty, ErrorText, Field, Loading, ShareSelect, useAction, useCommunities, useDefaults, useHomeName } from "../ui";
import { t, tx } from "../t";

type View = "ahead" | "past";
const paid = [...eventKeys, ["entries"]];

/** Appointments, birthdays, services: what is ahead and what has been, each once with its next date. */
export function Events() {
  const [params, setParams] = useSearchParams();
  const events = useEvents();
  const communities = useCommunities();
  const home = useHomeName();
  const [view, setView] = useState<View>("ahead");
  const [search, setSearch] = useState("");
  const [whose, setWhose] = useState("");
  const [editing, setEditing] = useState<"edit" | "payments" | null>(null);
  const open = params.get("open");
  const adding = params.has("new");
  const go = (next: Record<string, string>) => { setEditing(null); setParams(next, { replace: true }); };
  const close = () => go({});

  const words = search.trim().toLowerCase().split(/\s+/).filter(Boolean);
  const list = (events.data ?? []).filter((e) => (view === "ahead") === !!e.nextOn && (!whose || (whose === "me" ? !e.communityId : e.communityId === whose))
    && words.every((w) => [e.title, e.who, e.place, e.note, e.projectName, e.itemName].join(" ").toLowerCase().includes(w)));
  if (view === "past") list.sort((a, b) => (b.lastOn ?? "").localeCompare(a.lastOn ?? ""));
  const { shown, pages } = usePages(list, [view, search, whose].join());
  const chosen = events.data?.find((e) => e.id === open);
  const about = (e: EventRow) => [e.who, e.place, e.projectName, e.itemName].filter(Boolean).join(" · ");

  return (
    <main className="page">
      <PageHead title={t("Events")}><NewButton onClick={() => go({ new: "1" })}>{t("New event")}</NewButton></PageHead>
      <Split id={adding ? `new ${params.get("on") ?? ""}` : open ? `${open} ${editing ?? ""}` : ""} onClose={editing ? () => setEditing(null) : close} panel={
        adding ? <EventForm on={params.get("on")} project={params.get("project")} item={params.get("item")} onClose={close} onSaved={(id) => go({ open: id })} />
          : chosen && editing === "edit" ? <EventForm event={chosen} onClose={() => setEditing(null)} onSaved={() => setEditing(null)} />
          : chosen && editing === "payments" ? <AddPayments event={chosen} onClose={() => setEditing(null)} />
          : chosen ? <Details key={chosen.id} event={chosen} onClose={close} onEdit={() => setEditing("edit")} onAdd={() => setEditing("payments")} /> : null
      }>
        <div className="fields">
          <Field label={t("Search")}><input type="search" value={search} onChange={(e) => setSearch(e.target.value)} placeholder={t("Title, person or place")} /></Field>
          <Field label={t("Show")}><select value={view} onChange={(e) => setView(e.target.value as View)}><option value="ahead">{t("Upcoming")}</option><option value="past">{t("Past")}</option></select></Field>
          {!!communities.data?.length && <Field label={t("Belongs to")}><Choose value={whose} onChange={(e) => setWhose(e.target.value)}>
            <option value="">{t("Everyone")}</option><option value="me">{t("Only me")}</option>
            {communities.data.map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
          </Choose></Field>}
        </div>
        <ErrorText error={events.error} />
        {events.isLoading ? <Loading /> : shown.length ? (
          <div className="section">
            <div className="scroll">
              <table>
                <thead><tr><th>{view === "ahead" ? t("Next date") : t("Last date")}</th><th>{t("What")}</th><th className="hide-sm">{t("Repeats")}</th><th className="hide-sm">{t("Belongs to")}</th><th className="num hide-sm">{t("Expected cost")}</th></tr></thead>
                <tbody>
                  {shown.map((e) => {
                    const on = (view === "ahead" ? e.nextOn : e.lastOn) ?? e.startsOn;
                    return (
                      <tr key={e.id} className={e.id === open ? "selected" : undefined}>
                        <td>{when(e, on)}{view === "ahead" && soon(on) && <div className="muted small">{soon(on)}</div>}</td>
                        <td><button type="button" className="linklike" onClick={() => go({ open: e.id })}><b>{e.title}</b></button>{about(e) && <div className="muted small">{about(e)}</div>}</td>
                        <td className="hide-sm muted">{repeatsOf(e)}</td>
                        <td className="hide-sm muted">{home(e)}</td>
                        <td className="num hide-sm">{e.expectedMinor === null ? "—" : money(e.expectedMinor, e.currency ?? undefined)}</td>
                      </tr>
                    );
                  })}
                </tbody>
              </table>
            </div>
            <Pager pages={pages} of={t("events")} />
          </div>
        ) : !events.error && <Empty>{search || whose ? t("No results.") : view === "past" ? t("No past events.") : t("No upcoming events. Add an appointment, a birthday or a service.")}</Empty>}
      </Split>
    </main>
  );
}

function Details({ event: e, onClose, onEdit, onAdd }: { event: EventRow; onClose: () => void; onEdit: () => void; onAdd: () => void }) {
  const home = useHomeName();
  const detail = useQuery({ queryKey: ["events", e.id], queryFn: () => api.get<EventDetail>(`/api/events/${e.id}`) });
  const mark = useAction((b: { on: string; state: "done" | "skipped" | null }) => api.post(`/api/events/${e.id}/marks`, b), eventKeys);
  const out = useAction((entry: string) => api.del(`/api/events/${e.id}/entries/${entry}`), paid);
  const on = e.nextOn;
  const row = (label: string, value: React.ReactNode) => value ? <div><dt className="muted small">{label}</dt><dd>{value}</dd></div> : null;
  return (
    <PanelCard title={e.title} label={e.title} onClose={onClose}>
      {e.canEdit && <div className="row">
        {on && <button type="button" className="small primary" disabled={mark.isPending} onClick={() => mark.mutate({ on, state: "done" })}>{t("Mark as done")}</button>}
        {on && e.intervalUnit && <button type="button" className="small" disabled={mark.isPending} onClick={() => window.confirm(t("Skip {0}? The next date stays as it is.", date(on))) && mark.mutate({ on, state: "skipped" })}>{t("Skip this date")}</button>}
        <button type="button" className="small" onClick={onEdit}>{t("Edit")}</button>
      </div>}
      <dl className="facts-list">
        {row(on ? t("Next date") : t("Date"), <>{when(e, on ?? e.lastOn ?? e.startsOn)}{on && soon(on) && <span className="muted"> · {soon(on)}</span>}</>)}
        {row(t("Repeats"), e.intervalUnit && `${repeatsOf(e)}${e.repeatUntil ? `, ${t("until {0}", date(e.repeatUntil))}` : ""}`)}
        {row(t("Reminder"), reminders(!!e.startsAt).find(([m]) => m === e.remindMinutes)?.[1])}
        {row(t("For whom"), e.who)}
        {row(t("Place"), e.place)}
        {row(t("Project"), e.projectName && <Link to={`/projects/${e.projectId}`}>{e.projectName}</Link>)}
        {row(t("Asset"), e.itemName && <Link to="/inventory">{e.itemName}</Link>)}
        {row(t("Expected cost"), e.expectedMinor !== null && <>{money(e.expectedMinor, e.currency ?? undefined)} · <Link to="/planned">{t("Planned")}</Link></>)}
        {row(t("Belongs to"), home(e))}
        {row(t("Note"), e.note && <span className="prewrap">{e.note}</span>)}
      </dl>
      <h3>{t("Payments")}</h3>
      {detail.isLoading ? <Loading /> : detail.data && (detail.data.spending.length ? (
        <div className="list">
          {detail.data.spending.map((s) => <Payment key={s.entryId} paid={s} canRemove={e.canEdit || s.mine} busy={out.isPending} onRemove={() => out.mutate(s.entryId)} />)}
          <div><b>{t("Total")}</b><b className="num">{detail.data.totals.map((x) => money(x.minor, x.currency)).join(" + ")}</b></div>
        </div>
      ) : <p className="muted">{t("No payments yet. You can also select the event when adding an entry.")}</p>)}
      {e.canEdit && <div className="row"><button type="button" className="small" onClick={onAdd}>{t("Add payments")}</button></div>}
      <Attached kind="event" id={e.id} community={e.communityId} />
      {!!detail.data?.marks.length && <>
        <h3>{t("History")}</h3>
        <div className="list">
          {detail.data.marks.map((m) => (
            <div key={m.on}><span>{date(m.on)} <span className="muted">{m.state === "done" ? t("Done") : t("Skipped")}</span></span>
              {e.canEdit && <button type="button" className="small" disabled={mark.isPending} aria-label={t("Undo {0}", date(m.on))} onClick={() => mark.mutate({ on: m.on, state: null })}>{t("Undo")}</button>}</div>
          ))}
        </div>
      </>}
      <ErrorText error={detail.error ?? mark.error ?? out.error} />
    </PanelCard>
  );
}

function Payment({ paid: s, canRemove, busy, onRemove }: { paid: EventPayment; canRemove: boolean; busy: boolean; onRemove: () => void }) {
  return (
    <div>
      <span>{s.detailsHidden ? <i className="muted">{t("Private entry")}</i> : s.contact ?? s.category ?? "—"} <span className="muted">{date(s.occurredOn)}{s.mine ? "" : ` · ${s.paidBy}`}</span></span>
      <span className="row"><span className="num">{money(s.minor, s.currency)}</span>
        {canRemove && <button type="button" className="icon" disabled={busy} aria-label={t("Remove {0} of {1}", s.contact ?? t("the entry"), date(s.occurredOn))} title={t("Remove from this event. The entry is kept.")} onClick={onRemove}><Icon name="close" size={16} /></button>}</span>
    </div>
  );
}

function EventForm({ event: e, on, project, item, onClose, onSaved }: { event?: EventRow; on?: string | null; project?: string | null; item?: string | null; onClose: () => void; onSaved: (id: string) => void }) {
  const defaults = useDefaults();
  const projects = useQuery({ queryKey: ["projects"], queryFn: () => api.get<Project[]>("/api/projects") });
  const notify = useQuery({ queryKey: ["notifications"], queryFn: () => api.get<Notify>("/api/notifications") });
  const items = useQuery({ queryKey: ["items"], queryFn: () => api.get<Item[]>("/api/items") });
  const [title, setTitle] = useState(e?.title ?? "");
  const [startsOn, setStartsOn] = useState(e?.startsOn ?? (on && /^\d{4}-\d\d-\d\d$/.test(on) ? on : today()));
  const [startsAt, setStartsAt] = useState(e?.startsAt ?? "");
  const [endsOn, setEndsOn] = useState(e && e.endsOn !== e.startsOn ? e.endsOn : "");
  const [endsAt, setEndsAt] = useState(e?.endsAt ?? "");
  const [unit, setUnit] = useState(e?.intervalUnit ?? "");
  const [count, setCount] = useState(String(e?.intervalCount ?? 1));
  const [until, setUntil] = useState(e?.repeatUntil ?? "");
  // An hour before, for a new one with a time; null once somebody has chosen "None".
  const [remind, setRemind] = useState<number | null | undefined>(e ? e.remindMinutes : undefined);
  const choices = reminders(!!startsAt);
  const reminder = remind === undefined ? (startsAt ? 60 : null) : remind !== null && choices.some(([m]) => m === remind) ? remind : null;
  const [who, setWho] = useState(e?.who ?? "");
  const [place, setPlace] = useState(e?.place ?? "");
  const [note, setNote] = useState(e?.note ?? "");
  const [projectId, setProjectId] = useState(e?.projectId ?? project ?? "");
  const [itemId, setItemId] = useState(e?.itemId ?? item ?? "");
  const [cost, setCost] = useState(minorToInput(e?.expectedMinor));
  const [currency, setCurrency] = useState(e?.currency ?? defaults.defaultCurrency);
  const [community, setCommunity] = useState(startHome(e, defaults.defaultCommunityId));
  const [wrong, setWrong] = useState("");
  const save = useAction((b: object) => (e ? saveIn("event", `/api/events/${e.id}`, e.id, b, community, e) : createIn("event", "/api/events", b, community)), eventKeys);
  const remove = useAction(() => api.del(`/api/events/${e!.id}`), paid);
  const openProjects = (projects.data ?? []).filter((p) => p.id === projectId || p.status !== "done");
  const openItems = (items.data ?? []).filter((i) => i.id === itemId || i.status === "active");
  return (
    <PanelForm title={e ? t("Edit event") : t("New event")} onClose={onClose} pending={save.isPending} wrong={wrong} error={save.error ?? remove.error} deleting={remove.isPending}
      onDelete={e?.canDelete ? () => { if (window.confirm(t("Delete {0} and its history? Payments are kept in the ledger; the planned cost is deleted.", e.title))) remove.mutate(undefined, { onSuccess: () => onSaved("") }); } : undefined}
      onSubmit={() => {
        const minor = cost.trim() ? parseMoney(cost) : null;
        if (cost.trim() && (!minor || minor <= 0)) return setWrong(amountProblem(cost, t("Enter an amount greater than zero, e.g. 12,50")));
        setWrong("");
        save.mutate({
          title, startsOn, startsAt: startsAt || null, endsOn: endsOn || null, endsAt: (startsAt && endsAt) || null, intervalUnit: unit || null, intervalCount: Number(count) || 1, repeatUntil: (unit && until) || null, remindMinutes: reminder,
          who: who || null, place: place || null, note: note || null, projectId: projectId || null, itemId: itemId || null, expectedMinor: minor, currency: minor ? currency : null,
        }, { onSuccess: onSaved });
      }}>
      <div className="fields">
        <Field label={t("Title")} wide><input value={title} onChange={(x) => setTitle(x.target.value)} maxLength={150} required autoFocus={!e} placeholder={t("Dentist, birthday, car service…")} /></Field>
        <Field label={t("Date")}><input type="date" value={startsOn} onChange={(x) => setStartsOn(x.target.value)} required /></Field>
        <Field label={t("Time (optional)")}><input type="time" value={startsAt} onChange={(x) => setStartsAt(x.target.value)} /></Field>
        <Field label={t("Until (optional)")}><input type="date" value={endsOn} min={startsOn} onChange={(x) => setEndsOn(x.target.value)} /></Field>
        <Field label={t("End time (optional)")}><input type="time" value={endsAt} disabled={!startsAt} onChange={(x) => setEndsAt(x.target.value)} /></Field>
        <Field label={t("Reminder")}>
          <Choose value={reminder ?? ""} onChange={(x) => setRemind(x.target.value === "" ? null : Number(x.target.value))}>
            <option value="">{startsAt ? t("None") : t("Only on the day")}</option>{choices.map(([m, name]) => <option key={m} value={m}>{name}</option>)}
          </Choose>
        </Field>
        <Field label={t("Repeats")}>
          <select value={unit} onChange={(x) => setUnit(x.target.value as typeof unit)}>
            <option value="">{t("Once")}</option><option value="day">{t("Daily")}</option><option value="week">{t("Weekly")}</option><option value="month">{t("Monthly")}</option><option value="year">{t("Yearly")}</option>
          </select>
        </Field>
        {unit && <Field label={unit === "day" ? t("Every … days") : unit === "week" ? t("Every … weeks") : unit === "month" ? t("Every … months") : t("Every … years")}><input type="number" min={1} max={1000} value={count} onChange={(x) => setCount(x.target.value)} required /></Field>}
        {unit && <Field label={t("Repeat until (optional)")}><input type="date" value={until} min={startsOn} onChange={(x) => setUntil(x.target.value)} /></Field>}
        <ShareSelect value={community} onChange={setCommunity} record={e} />
      </div>
      {reminder !== null && notify.data?.devices.length === 0 && <p className="muted small">{tx("Reminders are only sent once you {0}.", <Link to="/settings/notifications">{t("turn on notifications")}</Link>)}</p>}
      <details open={!!(e && (e.who || e.place || e.note || e.projectId || e.itemId || e.expectedMinor)) || !!project || !!item}>
        <summary className="muted">{t("More details")}</summary>
        <div className="fields">
          <Field label={t("For whom")}><input value={who} onChange={(x) => setWho(x.target.value)} maxLength={100} /></Field>
          <Field label={t("Place")}><input value={place} onChange={(x) => setPlace(x.target.value)} maxLength={200} /></Field>
          {openProjects.length > 0 && <Field label={t("Project")}><Choose value={projectId} onChange={(x) => setProjectId(x.target.value)}><option value="">{t("None")}</option>{openProjects.map((p) => <option key={p.id} value={p.id}>{p.name}</option>)}</Choose></Field>}
          {openItems.length > 0 && <Field label={t("Asset")}><Choose value={itemId} onChange={(x) => setItemId(x.target.value)}><option value="">{t("None")}</option>{openItems.map((i) => <option key={i.id} value={i.id}>{i.name}</option>)}</Choose></Field>}
          <Field label={t("Expected cost")}><input inputMode="decimal" value={cost} onChange={(x) => setCost(x.target.value)} placeholder="0,00" /></Field>
          {cost.trim() && <Field label={t("Currency")}><CurrencySelect value={currency} onChange={setCurrency} /></Field>}
          <Field label={t("Note")} wide><textarea rows={2} value={note} maxLength={2000} onChange={(x) => setNote(x.target.value)} /></Field>
        </div>
        {cost.trim() && <p className="muted small">{t("The expected cost appears under Planned and is paid there. The payment is then assigned to this event.")}</p>}
      </details>
    </PanelForm>
  );
}

interface Candidate { id: string; occurredOn: string; kind: string; amountMinor: number; currency: string; contact: string | null; category: string | null; account: string }

/** Several of one's own payments at once. */
function AddPayments({ event: e, onClose }: { event: EventRow; onClose: () => void }) {
  const found = useQuery({ queryKey: ["events", e.id, "candidates"], queryFn: () => api.get<Candidate[]>(`/api/events/${e.id}/candidates`), staleTime: 0 });
  const [chosen, setChosen] = useState<string[]>([]);
  const [search, setSearch] = useState("");
  const [most, setMost] = useState(30);
  const add = useAction(() => api.post(`/api/events/${e.id}/entries`, { entryIds: chosen }), paid);
  const words = search.trim().toLowerCase().split(/\s+/).filter(Boolean);
  const text = (x: Candidate) => [x.contact, x.category, x.account, date(x.occurredOn), minorToInput(x.amountMinor)].join(" ").toLowerCase();
  const fits = (found.data ?? []).filter((x) => words.every((w) => text(x).includes(w)));
  return (
    <PanelForm title={t("Add payments")} submit={t("Assign")} disabled={!chosen.length} onClose={onClose} pending={add.isPending} error={found.error ?? add.error} onSubmit={() => add.mutate(undefined, { onSuccess: onClose })}>
      {e.communityId && <p className="muted small">{tx("All members of {0} can view the date and amount of these payments.", e.title)}</p>}
      <div className="fields"><Field label={t("Search your entries")} wide><input type="search" value={search} onChange={(x) => setSearch(x.target.value)} placeholder={t("Shop, category, amount or account")} /></Field></div>
      {found.isLoading ? <Loading /> : (
        <fieldset className="plain choices">
          <legend className="muted small">{t("Newest first")}</legend>
          {fits.slice(0, most).map((x) => (
            <label key={x.id} className="check">
              <input type="checkbox" checked={chosen.includes(x.id)} onChange={(c) => setChosen(c.target.checked ? [...chosen, x.id] : chosen.filter((i) => i !== x.id))} />
              <span className="what"><b>{x.contact ?? x.category ?? x.account}</b><span className="muted small">{date(x.occurredOn)} · {x.category && `${x.category} · `}{x.account}</span></span>
              <b className="num">{money(x.kind === "income" ? -x.amountMinor : x.amountMinor, x.currency)}</b>
            </label>
          ))}
          {!fits.length && <p className="muted">{t("No results.")}</p>}
        </fieldset>
      )}
      {fits.length > most && <div className="row"><button type="button" className="small" onClick={() => setMost(most + 100)}>{t("Show more")}</button></div>}
    </PanelForm>
  );
}
