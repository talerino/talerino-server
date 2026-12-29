import { useEffect, useRef, useState } from "react";

/** An amount beside a line: whole, and thousands once they are many. */
export const shortMoney = (minor: number) => { const v = minor / 100; return Math.abs(v) >= 10_000 ? `${Math.round(v / 1000)}k` : String(Math.round(v)); };

export interface Column { key: string; label: string; title: string; values: number[] }

/** How wide the place for a chart is, so that text in it keeps its size on a phone. */
function useWidth() {
  const ref = useRef<HTMLDivElement>(null);
  const [width, setWidth] = useState(0);
  useEffect(() => {
    const watch = new ResizeObserver(([e]) => setWidth(Math.floor(e.contentRect.width)));
    watch.observe(ref.current!);
    return () => watch.disconnect();
  }, []);
  return [ref, width] as const;
}

/** 0, and two or three round numbers up to the largest. */
function ticks(low: number, high: number): number[] {
  const span = Math.max(high - low, 100);
  const raw = span / 3;
  const ten = 10 ** Math.floor(Math.log10(raw));
  const by = [1, 2, 5, 10].map((x) => x * ten).find((x) => x >= raw)!;
  const all: number[] = [];
  for (let v = Math.ceil(low / by) * by; v <= high + by * 0.001; v += by) all.push(v);
  return all;
}

/** Columns side by side for each step. Each step is a button: with the mouse, a finger or the keyboard. */
export function Columns({ rows, names, short, onPick, pickLabel, height = 220 }: { height?: number; rows: Column[]; /** One for each value, in their order. */ names: string[]; short: (v: number) => string; onPick: (key: string) => void; pickLabel: (title: string) => string }) {
  const [ref, width] = useWidth();
  const [on, setOn] = useState<string | null>(null);
  const all = rows.flatMap((r) => r.values);
  const [low, high] = [Math.min(0, ...all), Math.max(1, ...all)];
  const [left, bottom, top] = [58, 24, 8];
  const room = Math.max(width - left, 10);
  const each = room / Math.max(rows.length, 1);
  const bar = Math.max(1, Math.min(22, (each * 0.72 - 2 * (names.length - 1)) / names.length));
  const y = (v: number) => top + (height - top - bottom) * (1 - (v - low) / (high - low));
  const every = Math.max(1, Math.ceil(56 / each));
  const seen = rows.find((r) => r.key === on);
  return (
    <div className="columns" ref={ref}>
      <p className="legend small" aria-hidden="true">
        {names.map((n, i) => <span key={n}><i className={`c${i}`} />{n}{seen && <b className="num"> {seen.title.split("\n")[i + 1]}</b>}</span>)}
        {seen && <span className="muted">{seen.title.split("\n")[0]}</span>}
      </p>
      {width > 0 && (
        <svg width={width} height={height} role="group" onMouseLeave={() => setOn(null)}>
          {ticks(low, high).map((v) => <g key={v}><line x1={left} x2={width} y1={y(v)} y2={y(v)} className={v === 0 ? "zero" : "grid"} /><text x={left - 8} y={y(v) + 4} textAnchor="end">{short(v)}</text></g>)}
          {rows.map((r, n) => {
            const x = left + n * each + (each - bar * names.length - 2 * (names.length - 1)) / 2;
            return (
              <g key={r.key} role="button" tabIndex={0} aria-label={pickLabel(r.title.replaceAll("\n", ", "))} className={on === r.key ? "on" : undefined} onMouseEnter={() => setOn(r.key)} onFocus={() => setOn(r.key)} onBlur={() => setOn(null)}
                onClick={() => onPick(r.key)} onKeyDown={(e) => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); onPick(r.key); } }}>
                <rect x={left + n * each} y={0} width={each} height={height} className="hit" />
                {r.values.map((v, i) => v !== 0 && <rect key={names[i]} x={x + i * (bar + 2)} y={Math.min(y(v), y(0))} width={bar} height={Math.max(1, Math.abs(y(v) - y(0)))} rx={Math.min(3, bar / 3)} className={`c${i}`} />)}
                {n % every === 0 && <text x={left + n * each + each / 2} y={height - 6} textAnchor="middle">{r.label}</text>}
              </g>
            );
          })}
        </svg>
      )}
    </div>
  );
}

export interface Line { name: string; /** One for each step; null: nothing there (yet). */ values: (number | null)[]; /** For what is planned. */ dashed?: boolean }

/** Lines over time. With the mouse or a finger one reads the amounts of a step; for a screen reader the page needs a table beside it. */
export function Lines({ lines, marks, title, show }: { lines: Line[]; /** Below the chart: at which step, and what it says. */ marks: { at: number; label: string }[]; /** What a step is called. */ title: (step: number) => string; show: (v: number) => string }) {
  const [ref, width] = useWidth();
  const [on, setOn] = useState<number | null>(null);
  const steps = Math.max(1, ...lines.map((l) => l.values.length));
  const all = lines.flatMap((l) => l.values).filter((v) => v !== null);
  const [low, high] = [Math.min(0, ...all), Math.max(1, ...all)];
  const [height, left, right, bottom, top] = [200, 58, 8, 24, 8];
  const x = (i: number) => left + (steps === 1 ? 0.5 : i / (steps - 1)) * Math.max(width - left - right, 10);
  const y = (v: number) => top + (height - top - bottom) * (1 - (v - low) / (high - low));
  // A line for each stretch without a gap.
  const path = (values: Line["values"]) => values.map((v, i) => (v === null ? "" : `${i === 0 || values[i - 1] === null ? "M" : "L"}${x(i).toFixed(1)} ${y(v).toFixed(1)}`)).join("");
  const every = Math.max(1, Math.ceil((44 * marks.length) / Math.max(width - left - right, 10)));
  return (
    <div className="columns" ref={ref} aria-hidden="true">
      <p className="legend small">
        {lines.map((l, i) => <span key={l.name}><i className={`c${i}`} />{l.name}{on !== null && l.values[on] !== null && l.values[on] !== undefined && <b className="num"> {show(l.values[on])}</b>}</span>)}
        {on !== null && <span className="muted">{title(on)}</span>}
      </p>
      {width > 0 && (
        <svg width={width} height={height} onPointerLeave={() => setOn(null)} onPointerMove={(e) => {
          const at = (e.clientX - e.currentTarget.getBoundingClientRect().left - x(0)) / Math.max(x(steps - 1) - x(0), 1);
          setOn(Math.min(steps - 1, Math.max(0, Math.round(at * (steps - 1)))));
        }}>
          <rect width={width} height={height} className="hit" />
          {ticks(low, high).map((v) => <g key={v}><line x1={left} x2={width - right} y1={y(v)} y2={y(v)} className={v === 0 ? "zero" : "grid"} /><text x={left - 8} y={y(v) + 4} textAnchor="end">{shortMoney(v)}</text></g>)}
          {marks.filter((_, i) => i % every === 0).map((m) => <text key={m.at} x={x(m.at)} y={height - 6} textAnchor={x(m.at) > width - 30 ? "end" : x(m.at) < left + 15 ? "start" : "middle"}>{m.label}</text>)}
          {on !== null && <line x1={x(on)} x2={x(on)} y1={top} y2={height - bottom} className="zero" />}
          {lines.map((l, i) => <path key={l.name} d={path(l.values)} className={`line l${i}`} strokeDasharray={l.dashed ? "5 4" : undefined} />)}
          {lines.map((l, i) => { const at = on ?? l.values.findLastIndex((v) => v !== null); const v = l.values[at]; return v === null || v === undefined ? null : <circle key={l.name} cx={x(at)} cy={y(v)} r={4} className={`c${i}`} />; })}
        </svg>
      )}
    </div>
  );
}
