import { useQuery } from "@tanstack/react-query";
import { useState, type ReactNode } from "react";
import { Link, useNavigate } from "react-router";
import { api, type Account, type Balance, type Batch, type CashflowMonth, type ForecastDetail, type Networth, type Planned, type Project, type RecentEntry, type ShoppingItem } from "./api";
import { BudgetBar } from "./budget";
import { Columns, Lines, shortMoney } from "./charts";
import { Choose } from "./Choose";
import { CommunityCards } from "./CommunityCards";
import { standing, useDocuments } from "./documents";
import { soon, useEvents, when } from "./events";
import { addDays, date, money, monthName, monthYear, shiftMonth, thisMonth, today } from "./format";
import { ForecastFlow } from "./forecastFlow";
import { useForecasts } from "./pages/Forecasts";
import { dueUntil, in30Days, sumDue, sumOwn } from "./planned";
import { Empty, Loading, Money, Section, useCommunities, useDefaults, VisibilityChip } from "./ui";
import { t, tx } from "./t";
import { word } from "./words";

/** own: the person has chosen this card. Then it says that there is nothing; otherwise it stays away. */
interface CardProps { own: boolean }
export interface Card { id: string; name: string; /** What it shows, where it is chosen. */ about: string; /** As wide as the page. */ whole?: boolean; show: (p: CardProps) => ReactNode }

/** What the overview can be made of. A new card gets a line here, and its texts; the server stores only the ids. */
export const cards: Card[] = [
  { id: "figures", name: t("Key figures"), about: t("Assets, income and expenses this month"), whole: true, show: () => <Figures /> },
  { id: "events", name: t("Events"), about: t("The next 7 days"), show: (p) => <NextEvents {...p} /> },
  { id: "payments", name: t("Coming up"), about: t("Payments due within 30 days"), show: (p) => <ComingUp {...p} /> },
  { id: "communities", name: t("My communities"), about: t("Members and shared records"), whole: true, show: (p) => <MyCommunities {...p} /> },
  { id: "cashflow", name: t("Cash flow"), about: t("Available money over time, income and expenses per month"), show: () => <Cashflow /> },
  { id: "accounts", name: t("Accounts"), about: t("Balances"), show: () => <Accounts /> },
  { id: "recent", name: t("Recent"), about: t("The latest entries"), show: () => <Recent /> },
  { id: "inventory", name: t("Inventory"), about: t("Food that expires, purchase lists, scanning"), show: () => <Inventory /> },
  { id: "forecast", name: t("Forecast"), about: t("The surplus so far, compared with the plan"), show: () => <CurrentForecast /> },
  { id: "projects", name: t("Projects"), about: t("Projects in progress and their budget"), show: () => <Projects /> },
  { id: "documents", name: t("Documents"), about: t("Documents that end within 90 days"), show: () => <Documents /> },
  { id: "shopping", name: t("Purchase lists"), about: t("What still has to be bought"), show: () => <ToBuy /> },
];
export const usualCards = ["figures", "events", "payments", "communities", "cashflow", "accounts", "recent", "inventory"];
/** The person's cards in their order. One that is gone from the app is left out. */
export const cardsOf = (own: string[] | null | undefined): Card[] => (own ?? usualCards).map((id) => cards.find((c) => c.id === id)).filter((c) => !!c);

function Figures() {
  const worth = useQuery({ queryKey: ["networth"], queryFn: () => api.get<Networth>("/api/networth") });
  const flow = useFlow(6);
  const plans = useQuery({ queryKey: ["planned"], queryFn: () => api.get<Planned[]>("/api/planned") });
  const currency = useDefaults().defaultCurrency;

  const month = flow.data?.at(-1);
  const due = plans.data && dueUntil(plans.data, addDays(`${shiftMonth(thisMonth(), 1)}-01`, -1));
  const rest = due && sumOwn(due.filter((d) => !d.plan.toAccountId), currency);
  // Paying off a loan is no expense: it moves money, and the debt gets smaller.
  const loans = due?.some((d) => d.plan.toAccountId) ? sumOwn(due.filter((d) => d.plan.toAccountId), currency) : null;
  const both = [rest, loans].filter((x) => !!x);
  const names = (of: "converted" | "old" | "leftOut") => [...new Set(both.flatMap((x) => x[of]))].join(", ");
  const unpriced = both.reduce((t, x) => t + x.unpriced, 0);
  const rate = month && month.incomeMinor > 0 ? Math.round(((month.incomeMinor - month.expenseMinor) / month.incomeMinor) * 100) : null;

  return (
    <div className="stack">
      <div className="stats">
        <Stat label={t("Total assets, net of debts")} value={worth.data ? money(worth.data.netWorthMinor, worth.data.currency) : "…"} />
        <Stat label={t("Of which property and possessions")} value={worth.data ? money(worth.data.assetsMinor, worth.data.currency) : "…"} />
        <Stat label={t("Available liquid assets")} value={worth.data ? money(worth.data.liquidMinor, worth.data.currency) : "…"} />
        <Stat label={t("Income (this month)")} value={money(month?.incomeMinor ?? 0)} good />
        <Stat label={t("Actual expenses (this month)")} value={money(month?.expenseMinor ?? 0)} />
        <Stat label={t("Planned expenses (rest of month)")} value={rest ? money(rest.minor) : "…"} />
        {loans && <Stat label={t("Loan payments (rest of month)")} value={money(loans.minor)} />}
        <Stat label={t("Savings rate")} value={rate === null ? "—" : `${rate} %`} />
      </div>
      {worth.data && worth.data.others.length > 0 && (
        <p className="muted small">{tx("Not included because no exchange rate is available: {0}.", worth.data.others.map((o) => (o.netWorthMinor ? money(o.netWorthMinor, o.currency) : t("{0} and an equal debt", money(o.assetsMinor || o.liquidMinor, o.currency)))).join(", "))}</p>
      )}
      {names("converted") && <p className="muted small">{tx("Planned payments in {0} are converted at the latest rate.", names("converted"))}</p>}
      {names("old") && <p className="muted small">{tx("{0} is converted at an older rate because no newer rate has been published.", names("old"))}</p>}
      {(unpriced > 0 || names("leftOut")) && (
        <p className="muted small">{tx("Not in the planned payments: {0}.", [unpriced > 0 && t("{0} without an amount", unpriced), names("leftOut") && t("amounts in {0}, for which no exchange rate is available", names("leftOut"))].filter(Boolean).join(", "))}</p>
      )}
      {worth.data && worth.data.converted.length > 0 && (
        <p className="muted small">
          {tx("Converted at reference rates: {0}.", worth.data.converted.map((o) => t("{0} (rate of {1}{2})", money(o.netWorthMinor, o.currency), date(o.rateOn), o.old ? t(", no newer rate available") : "")).join(", "))}
        </p>
      )}
    </div>
  );
}

function Stat({ label, value, good }: { label: string; value: string; good?: boolean }) {
  return <div><span>{label}</span><b className={good ? "pos" : undefined}>{value}</b></div>;
}

const useFlow = (months: number) => useQuery({ queryKey: ["cashflow", months], queryFn: () => api.get<CashflowMonth[]>(`/api/reports/cashflow?months=${months}`) });

const remembered = "ctrack.cashflowMonths";
const stored = () => { try { const n = Number(localStorage.getItem(remembered)); return [6, 12, 24].includes(n) ? n : 6; } catch { return 6; } };

/** How the money at hand develops, and below it, for the same months, what came in and went out. */
function Cashflow() {
  const go = useNavigate();
  const [months, setMonths] = useState(stored);
  const flow = useFlow(months);
  const balance = useQuery({ queryKey: ["cashflow", "balance", months], queryFn: () => api.get<Balance>(`/api/reports/balance?months=${months}`) });
  const days = balance.data?.days ?? [];
  const leftOut = [...new Set([...(balance.data?.leftOut ?? []), ...(flow.data ?? []).flatMap((m) => m.leftOut)])].join(", ");
  const old = [...new Set([...(balance.data?.oldRates ?? []), ...(flow.data ?? []).flatMap((m) => m.oldRates)])].join(", ");
  return (
    <Section title={t("Cash flow")} actions={
      <Choose className="fit" aria-label={t("Period")} value={String(months)} onChange={(e) => { const n = Number(e.target.value); setMonths(n); try { localStorage.setItem(remembered, String(n)); } catch { /* only for this visit then */ } }}>
        {[6, 12, 24].map((n) => <option key={n} value={n}>{t("{0} months", n)}</option>)}
      </Choose>
    }>
      {flow.isLoading || balance.isLoading ? <Loading /> : <>
        {days.length > 0 && <Lines lines={[{ name: t("Available money"), values: days.map((d) => d.minor) }]} marks={days.flatMap((d, i) => (d.on.endsWith("-01") ? [{ at: i, label: monthName(d.on.slice(0, 7)) }] : []))} title={(i) => date(days[i].on)} show={(v) => money(v, balance.data!.currency)} />}
        <Columns height={170} rows={(flow.data ?? []).map((m) => ({ key: m.month, label: monthName(m.month), title: `${monthYear(m.month)}\n${money(m.incomeMinor)}\n${money(m.expenseMinor)}`, values: [m.incomeMinor, m.expenseMinor] }))}
          names={[t("Income"), t("Expenses")]} short={shortMoney} onPick={() => go("/analytics")} pickLabel={(title) => t("{0}. Open the analytics", title)} />
        <table className="unseen">
          <caption>{t("Available money at the end of each month")}</caption>
          <tbody>{days.filter((_, i) => i === days.length - 1 || days[i + 1].on.endsWith("-01")).map((d) => <tr key={d.on}><th scope="row">{date(d.on)}</th><td>{money(d.minor, balance.data!.currency)}</td></tr>)}</tbody>
        </table>
        <p className="muted small">{t("Available money: current accounts, savings accounts and cash.")}</p>
        {leftOut && <p className="muted small">{tx("Excluding {0}: no exchange rate is available.", leftOut)}</p>}
        {old && <p className="muted small">{tx("{0} is converted at an older rate because no newer rate has been published.", old)}</p>}
      </>}
    </Section>
  );
}

function Accounts() {
  const accounts = useQuery({ queryKey: ["accounts"], queryFn: () => api.get<Account[]>("/api/accounts") });
  return (
    <Section title={t("Accounts")} actions={<Link to="/accounts">{t("Manage")}</Link>}>
      {accounts.isLoading ? <Loading /> : accounts.data?.length ? (
        <div className="list">
          {accounts.data.map((a) => (
            <Link className="plainlink" key={a.id} to={`/ledger?account=${a.id}`}>
              <span><b>{a.name}</b><br /><span className="muted">{word(a.type)}{a.role !== "owner" ? ` · ${word(a.role)}` : ""}{a.communityId ? t(" · shared") : ""}</span></span>
              <span className="num"><Money minor={a.balanceMinor} currency={a.currency} /></span>
            </Link>
          ))}
        </div>
      ) : <Empty>{tx("No accounts yet. {0}.", <Link to="/accounts">{t("Create your first account")}</Link>)}</Empty>}
    </Section>
  );
}

function Recent() {
  const recent = useQuery({ queryKey: ["recent"], queryFn: () => api.get<RecentEntry[]>("/api/entries/recent?limit=8") });
  return (
    <Section title={t("Recent")} actions={<Link to="/ledger">{t("Ledger")}</Link>}>
      {recent.data?.length ? (
        <div className="list">
          {recent.data.map((e) => (
            <div key={e.id}>
              <span>
                <b>{e.hasDetails ? e.payee || e.category || (e.kind === "transfer" ? t("Transfer") : t("Entry")) : <i className="muted">{t("Private entry")}</i>}</b><br />
                <span className="muted">{date(e.occurredOn)}{e.occurredOn > today() && t(" (dated ahead)")} · {e.accountName}{e.hasDetails ? "" : ` · ${e.createdByName}`} </span>
                {e.visibility !== "account" && <VisibilityChip v={e.visibility} />}
              </span>
              <span className="num"><Money minor={e.amountMinor} currency={e.currency} signed kind={e.kind} /></span>
            </div>
          ))}
        </div>
      ) : <Empty>{t("No entries yet.")}</Empty>}
    </Section>
  );
}

function Inventory() {
  const expiring = useQuery({ queryKey: ["expiring"], queryFn: () => api.get<Batch[]>("/api/stock/expiring?days=3") });
  const shopping = useQuery({ queryKey: ["shopping"], queryFn: () => api.get<ShoppingItem[]>("/api/shopping") });
  return (
    <Section title={t("Inventory")}>
      <div className="list">
        <Link className="plainlink" to="/consumables">
          <span><b>{t("Expiring soon")}</b><br /><span className="muted">{t("expires within 3 days")}</span></span>
          <span className={expiring.data?.length ? "chip red" : "chip"}>{expiring.data?.length ?? 0}</span>
        </Link>
        <Link className="plainlink" to="/shopping">
          <span><b>{t("Purchase lists")}</b><br /><span className="muted">{tx("{0} running low", shopping.data?.filter((s) => !s.done && s.source === "low_stock").length ?? 0)}</span></span>
          <span className="chip green">{shopping.data?.filter((s) => !s.done).length ?? 0}</span>
        </Link>
        <Link className="plainlink" to="/receipts">
          <span><b>{t("Scan a receipt")}</b><br /><span className="muted">{t("adds the expense, items and stock")}</span></span>
          <span aria-hidden>›</span>
        </Link>
      </div>
    </Section>
  );
}

/** What is on in the next seven days, each event with its next date. */
function NextEvents({ own }: CardProps) {
  const events = useEvents();
  const until = addDays(today(), 7);
  const near = (events.data ?? []).filter((e) => e.nextOn && e.nextOn <= until);
  if (!near.length && !own) return null;
  return (
    <Section title={t("Events in the next 7 days")} actions={<Link to="/calendar">{t("Calendar")}</Link>}>
      {near.length === 0 ? <Empty>{t("No upcoming events.")}</Empty> : <div className="list">
        {near.map((e) => (
          <Link className="plainlink" key={e.id} to={`/events?open=${e.id}`}>
            <span><b>{e.title}</b>{(e.who || e.place) && <><br /><span className="muted">{[e.who, e.place].filter(Boolean).join(" · ")}</span></>}</span>
            <span className="right">{when(e, e.nextOn!)}<br /><span className="muted small">{soon(e.nextOn!)}</span></span>
          </Link>
        ))}
      </div>}
    </Section>
  );
}

/** The next payments, overdue ones first. */
function ComingUp({ own }: CardProps) {
  const plans = useQuery({ queryKey: ["planned"], queryFn: () => api.get<Planned[]>("/api/planned") });
  const due = dueUntil(plans.data ?? [], in30Days());
  if (!due.length) return own ? <Section title={t("Coming up")} actions={<Link to="/planned">{t("All planned")}</Link>}><Empty>{t("No payments due in the next 30 days.")}</Empty></Section> : null;
  return (
    <Section title={t("Coming up")} actions={<Link to="/planned">{t("All planned")}</Link>}>
      <div className="scroll">
        <table>
          <tbody>
            {due.slice(0, 5).map(({ plan, on, minor }) => (
              <tr key={plan.id + on}><td className="nowrap">{date(on)}{on < today() && <span className="neg small">{" "}{t("late")}</span>}</td><td><b>{plan.name}</b></td><td className="num">{money(minor, plan.currency)}</td></tr>
            ))}
          </tbody>
          <tfoot><tr><th scope="row" colSpan={2}>{tx("Due in 30 days{0}", due.length > 5 ? t(", {0} payments", due.length) : "")}</th><td className="num">{sumDue(due)}</td></tr></tfoot>
        </table>
      </div>
    </Section>
  );
}

function MyCommunities({ own }: CardProps) {
  const { data } = useCommunities();
  if (!data?.length && !own) return null;
  return <Section title={t("My communities")} actions={<Link to="/communities">{t("Manage")}</Link>}>{data?.length ? <CommunityCards communities={data} /> : <Empty>{t("No communities yet.")}</Empty>}</Section>;
}

/** The forecast that today belongs to; of several, the one that began last. */
function CurrentForecast() {
  const forecasts = useForecasts();
  const now = thisMonth();
  const f = (forecasts.data ?? []).filter((x) => x.start <= now && shiftMonth(x.start, x.months) > now).sort((a, b) => b.start.localeCompare(a.start))[0];
  const detail = useQuery({ queryKey: ["forecasts", f?.id], queryFn: () => api.get<ForecastDetail>(`/api/forecasts/${f.id}`), enabled: !!f });
  return (
    <Section title={f ? `${t("Forecast")}: ${f.name}` : t("Forecast")} actions={<Link to={f ? `/forecasts/${f.id}` : "/forecasts"}>{t("Show")}</Link>}>
      {forecasts.isLoading || detail.isLoading ? <Loading /> : detail.data ? <ForecastFlow d={detail.data} /> : <Empty>{t("No forecast for the current month.")}</Empty>}
    </Section>
  );
}

function Projects() {
  const projects = useQuery({ queryKey: ["projects"], queryFn: () => api.get<Project[]>("/api/projects") });
  const open = (projects.data ?? []).filter((p) => p.status !== "done").sort((a, b) => Number(b.status === "active") - Number(a.status === "active"));
  return (
    <Section title={t("Projects")} actions={<Link to="/projects">{t("All projects")}</Link>}>
      {projects.isLoading ? <Loading /> : open.length ? (
        <div className="list">
          {open.slice(0, 5).map((p) => (
            <Link className="plainlink" key={p.id} to={`/projects/${p.id}`}>
              <span className="stack"><b>{p.name}</b><BudgetBar project={p} /></span>
              <span className="num">{money(p.committedMinor, p.currency)}</span>
            </Link>
          ))}
        </div>
      ) : <Empty>{t("No projects in progress.")}</Empty>}
    </Section>
  );
}

function Documents() {
  const { data, isLoading } = useDocuments();
  const until = addDays(today(), 90);
  const due = (data ?? []).filter((d) => d.validUntil && d.validUntil >= today() && (d.actBy ?? d.validUntil) <= until).sort((a, b) => (a.actBy ?? a.validUntil!).localeCompare(b.actBy ?? b.validUntil!));
  return (
    <Section title={t("Documents")} actions={<Link to="/documents/expiring">{t("Expiring")}</Link>}>
      {isLoading ? <Loading /> : due.length ? (
        <div className="list">
          {due.slice(0, 6).map((d) => (
            <Link className="plainlink" key={d.id} to="/documents/expiring">
              <span><b>{d.title}</b>{standing(d) && <><br /><span className="muted small">{standing(d)!.text}</span></>}</span>
              <span className="nowrap">{date(d.validUntil)}</span>
            </Link>
          ))}
        </div>
      ) : <Empty>{t("No documents end within 90 days.")}</Empty>}
    </Section>
  );
}

function ToBuy() {
  const shopping = useQuery({ queryKey: ["shopping"], queryFn: () => api.get<ShoppingItem[]>("/api/shopping") });
  const open = (shopping.data ?? []).filter((s) => !s.done);
  return (
    <Section title={t("Purchase lists")} actions={<Link to="/shopping">{t("Show")}</Link>}>
      {shopping.isLoading ? <Loading /> : open.length ? (
        <div className="list">
          {open.slice(0, 8).map((s) => <div key={s.id}><span>{s.text}</span>{s.qty !== null && <span className="muted">{s.qty} {s.unit}</span>}</div>)}
          {open.length > 8 && <div><Link to="/shopping">{t("{0} more", open.length - 8)}</Link></div>}
        </div>
      ) : <Empty>{t("Nothing to buy.")}</Empty>}
    </Section>
  );
}
