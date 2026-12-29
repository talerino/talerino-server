import type { ForecastDetail } from "./api";
import { Lines } from "./charts";
import { totals } from "./forecast";
import { money, monthName, monthYear, shiftMonth, today } from "./format";
import { t } from "./t";

/** Added up month by month: what is left of the income after the expenses, as planned and as it really was. Below zero, more has gone out than come in. */
export function ForecastFlow({ d }: { d: ForecastDetail }) {
  const f = d.forecast;
  const size = f.months / f.parts;
  const [income, expense] = [totals(d, "income"), totals(d, "expense")];
  const months = Array.from({ length: f.months }, (_, i) => shiftMonth(f.start, i));
  const now = today().slice(0, 7);
  let [plan, real] = [0, 0];
  const planned = months.map((_, i) => Math.round((plan += (income.planned[Math.floor(i / size)] - expense.planned[Math.floor(i / size)]) / size)));
  const actual = months.map((m, i) => (m > now ? null : Math.round((real += income.actual[i] - expense.actual[i]))));
  const show = (v: number) => money(v, f.currency);
  // From zero: a line needs a beginning, also after the first month.
  return (
    <>
      <Lines lines={[{ name: t("Actual"), values: [0, ...actual] }, { name: t("Planned"), values: [0, ...planned], dashed: true }]} marks={months.map((m, i) => ({ at: i + 1, label: monthName(m) }))}
        title={(i) => (i === 0 ? t("Start") : t("End of {0}", monthYear(months[i - 1])))} show={show} />
      <table className="unseen">
        <caption>{t("Surplus since the start, at the end of each month")}</caption>
        <thead><tr><th>{t("Month")}</th><th>{t("Planned")}</th><th>{t("Actual")}</th></tr></thead>
        <tbody>{months.map((m, i) => <tr key={m}><th scope="row">{monthYear(m)}</th><td>{show(planned[i])}</td><td>{actual[i] === null ? "—" : show(actual[i])}</td></tr>)}</tbody>
      </table>
      <p className="muted small">{t("Income minus expenses, added up since the start. Below zero, expenses exceed income. Savings are not deducted.")}</p>
    </>
  );
}
