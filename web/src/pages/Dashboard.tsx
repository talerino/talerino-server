import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { Link } from "react-router";
import { api, type Backup, type Preferences } from "../api";
import { standing, useDocuments } from "../documents";
import { addDays, date, today } from "../format";
import { Icon } from "../icons";
import { cards, cardsOf, usualCards } from "../overview";
import { PageHead, PanelCard, Split } from "../panel";
import { useSortable } from "../sortable";
import { ErrorText, useAction, useDefaults } from "../ui";
import { t } from "../t";

/** The first page: notices that something needs attention, then the cards the person wants there (overview.tsx). */
export function Dashboard() {
  const { overviewCards } = useDefaults();
  const [open, setOpen] = useState(false);
  const close = () => setOpen(false);
  return (
    <main className="page">
      <PageHead title={t("Overview")}><button type="button" onClick={() => setOpen(true)}>{t("Customize")}</button></PageHead>
      <Split id={open ? "cards" : ""} onClose={close} panel={open && <Arrange own={overviewCards} onClose={close} />}>
        <BackupNotice />
        <DocumentNotice />
        <div className="overview">
          {cardsOf(overviewCards).map((c) => <div key={c.id} className={c.whole ? "whole" : undefined}>{c.show({ own: !!overviewCards })}</div>)}
        </div>
      </Split>
    </main>
  );
}

/** Which cards, and in which order. Saved with every change, so one sees it beside the panel at once. */
function Arrange({ own, onClose }: { own: string[] | null; onClose: () => void }) {
  const qc = useQueryClient();
  const save = useAction((b: { cards: string[] | null }) => api.put("/api/preferences/overview", b), [["preferences"]]);
  const set = (next: string[] | null) => {
    qc.setQueryData<Preferences>(["preferences"], (p) => p && { ...p, overviewCards: next });
    save.mutate({ cards: next });
  };
  const chosen = cardsOf(own);
  const ids = chosen.map((c) => c.id);
  const sort = useSortable(chosen, set);
  const others = cards.filter((c) => !ids.includes(c.id));
  return (
    <PanelCard title={t("Customize overview")} label={t("Customize overview")} onClose={onClose}>
      <h3>{t("Displayed cards")}</h3>
      {ids.length === 0 && <p className="muted">{t("No cards selected. Add a card from the list below.")}</p>}
      <ul className="lines">
        {sort.rows.map((c) => (
          <li key={c.id} data-sort={c.id} className={sort.dragged === c.id ? "dragged" : undefined}>
            <button type="button" className="icon grip" aria-label={t("Move {0}", c.name)} title={t("Drag, or use the arrow keys")} {...sort.handle(c.id)}><Icon name="grip" size={18} /></button>
            <span className="what"><b>{c.name}</b></span>
            <button type="button" className="icon" aria-label={t("Remove {0}", c.name)} title={t("Remove")} onClick={() => set(ids.filter((x) => x !== c.id))}><Icon name="close" size={18} /></button>
          </li>
        ))}
      </ul>
      {others.length > 0 && <>
        <h3>{t("More cards")}</h3>
        <div className="list">
          {others.map((c) => (
            <div key={c.id}><span><b>{c.name}</b><br /><span className="muted small">{c.about}</span></span>
              <button type="button" className="small" aria-label={t("Add {0}", c.name)} onClick={() => set([...ids, c.id])}>{t("Add")}</button></div>
          ))}
        </div>
      </>}
      {own && own.join() !== usualCards.join() && <div className="row"><button type="button" onClick={() => set(null)}>{t("Restore to defaults")}</button></div>}
      <ErrorText error={save.error} />
    </PanelCard>
  );
}

/** Backups fail in silence on a computer nobody looks at, so the first page says it. */
function BackupNotice() {
  const backups = useQuery({ queryKey: ["backups"], queryFn: () => api.get<Backup[]>("/api/backups") });
  const bad = backups.data?.filter((b) => !b.revokedAt && !b.paused && (b.late || b.runs[0]?.error || b.missingFiles > 0)) ?? [];
  return bad.length === 0 ? null : (
    <p className="card neg" role="status">
      {bad.map((b) => b.name).join(", ")}: {bad.some((b) => b.late) ? t("the latest backup is outdated") : bad.some((b) => b.runs[0]?.error) ? t("the last backup failed") : t("the latest backup is missing some documents")}. <Link to="/settings/backups">{t("Show")}</Link>
    </p>
  );
}

/** Contracts, insurance and warranties that end soon, or whose notice is due. */
function DocumentNotice() {
  const { data } = useDocuments();
  const soon = addDays(today(), 30);
  const due = (data ?? []).filter((d) => d.validUntil && d.validUntil >= today() && (d.actBy ?? d.validUntil) <= soon);
  if (due.length === 0) return null;
  return (
    <p className="card" role="status"><span>
      {due.length === 1 ? <>{t(standing(due[0]) ? "Notice for {0} is due now. Valid until {1}." : due[0].noticeDays ? "Notice for {0} is due soon. Valid until {1}." : "{0} expires soon. Valid until {1}.", due[0].title, date(due[0].validUntil))}{" "}</> : t("{0} documents end or need notice within 30 days. ", due.length)}
      <Link to="/documents/expiring">{due.length === 1 ? t("Show") : t("Show")}</Link>
    </span></p>
  );
}
