-- What an independent review of 2026-12-30 found in the database's own rules. No new tables, so no new grants; ctrack_admin: nothing.

-- ---------- forecasts ----------
-- A shared plan made from real figures is read by everyone who sees the plan. So "open" is not only that everyone on the account sees the
-- entry's details, but also that those people are the plan's: the account is shared with the same community.
create or replace function app.forecast_actuals(p_forecast uuid, p_from date, p_months int)
returns table (r_kind text, r_category uuid, r_hidden boolean, r_open boolean, r_month int, r_currency text, r_old boolean, r_minor numeric)
language sql stable as $$
  select x.kind, x.category_id, x.hidden, x.open, x.month, x.currency, app.rate_is_old(x.currency, x.target, x.occurred_on), sum(app.convert(x.minor, x.currency, x.target, x.occurred_on))
  from (
    select k.kind, d.category_id, d.entry_id is null as hidden, o.open, e.occurred_on, e.currency::text as currency, f.currency::text as target,
           sum(case when e.refund then -e.amount_minor else e.amount_minor end) as minor,
           ((extract(year from e.occurred_on) - extract(year from p_from)) * 12 + extract(month from e.occurred_on) - extract(month from p_from))::int + 1 as month
    from app.forecasts f join app.forecast_accounts fa on fa.forecast_id = f.id join app.entries e on e.account_id = fa.account_id
    left join app.accounts a on a.id = e.account_id
    cross join lateral (select case when e.refund then 'expense' else e.kind end as kind) k
    cross join lateral (select e.visibility = 'account' and (f.community_id is null or a.community_id is not distinct from f.community_id) as open) o
    left join app.entry_details d on d.entry_id = e.id
    where f.id = p_forecast and e.kind in ('income', 'expense') and e.amount_minor is not null
      and e.occurred_on >= p_from and e.occurred_on < p_from + make_interval(months => p_months) and e.occurred_on <= current_date
    group by k.kind, d.category_id, d.entry_id is null, o.open, e.occurred_on, e.currency, f.currency) x
  group by x.kind, x.category_id, x.hidden, x.open, x.month, x.currency, app.rate_is_old(x.currency, x.target, x.occurred_on), app.convert(1, x.currency, x.target, x.occurred_on) is null
$$;

-- ---------- what an event costs ----------
-- The first day on or after p_from on which a repeating event takes place: not after its last repetition, not one that is left out. Null: none any more.
create function app.event_day(p_event uuid, p_from date) returns date
language sql stable set search_path = app, pg_temp as $$
  select min(d.d) from app.events e
  cross join lateral (select e.interval_count * case e.interval_unit when 'day' then 1 when 'week' then 7 when 'month' then 31 else 366 end as days,
                             (select count(*) from app.event_marks m where m.event_id = e.id and m.state = 'skipped' and m.on_date >= p_from)::int as skipped) p
  cross join lateral app.repeat_days(e.starts_on, e.interval_unit, e.interval_count, e.repeat_until, p_from, greatest(e.starts_on, p_from) + p.days * (p.skipped + 2)) d (d)
  where e.id = p_event and e.interval_unit is not null
    and not exists (select 1 from app.event_marks m where m.event_id = e.id and m.on_date = d.d and m.state = 'skipped')
$$;
revoke all on function app.event_day(uuid, date) from public;
grant execute on function app.event_day(uuid, date) to ctrack_app;

-- As in 0018, and what an event costs follows the event's own days. After the last one nothing is due any more. Null: nothing comes after this.
create or replace function app.advance_recurring(p_id uuid) returns date
language plpgsql set search_path = app, pg_temp as $$
declare plan record; following date;
begin
  select r.interval_unit, r.interval_count, r.next_due, r.due_day, r.active, e.id as event into plan
  from app.recurring_costs r left join app.events e on e.id = r.event_id and e.interval_unit is not null where r.id = p_id;
  if not found then return null; end if;
  if plan.interval_unit is null then
    update app.recurring_costs set active = false where id = p_id;
    return null;
  end if;
  if plan.event is not null then
    following := app.event_day(plan.event, plan.next_due + 1);
    if following is null then
      -- The day after: that one is settled. Should the event go on for longer after all, it continues from there (EventEndpoints.PlanAsync).
      update app.recurring_costs set active = false, next_due = plan.next_due + 1 where id = p_id;
      return null;
    end if;
  elsif plan.interval_unit in ('month', 'year') then
    following := app.day_in_month((date_trunc('month', plan.next_due::timestamp) + make_interval(months => plan.interval_count * case plan.interval_unit when 'year' then 12 else 1 end))::date, plan.due_day);
  else
    following := plan.next_due + plan.interval_count * case plan.interval_unit when 'week' then 7 else 1 end;
  end if;
  update app.recurring_costs set next_due = following where id = p_id;
  return following;
end
$$;

-- What was planned before this for days on which the event doesn't take place. Runs as the owner of the tables; the days are found without
-- event_day's view of one person.
update app.recurring_costs r set next_due = coalesce(n.d, r.next_due), active = n.d is not null
from app.events e
cross join lateral (
  select min(d.d) as d from app.repeat_days(e.starts_on, e.interval_unit, e.interval_count, e.repeat_until, e.starts_on, greatest(e.starts_on, current_date) + e.interval_count * 366 * 12) d (d)
  where d.d >= (select x.next_due from app.recurring_costs x where x.event_id = e.id and x.active limit 1)
    and not exists (select 1 from app.event_marks m where m.event_id = e.id and m.on_date = d.d and m.state = 'skipped')) n
where r.event_id = e.id and r.active and r.interval_unit is not null and e.interval_unit is not null and n.d is distinct from r.next_due;

-- ---------- documents read by an agent ----------
-- As in 0056, but the reading is taken in only while it is still that agent's, checked and changed in one step: of two answers only the first
-- counts. One that comes after the hour is welcome: it is the same agent, and a version of a document never changes, so nothing in it is old.
create or replace function app.agent_submit_document(p_agent uuid, p_version uuid, p_text bytea, p_suggested bytea, p_error text) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  if not exists (select 1 from app.agent_document(p_agent, p_version)) then return false; end if;
  update app.document_readings set lease_until = null, read_at = now(), error = p_error, suggested = p_suggested, settled_at = null,
    status = case when p_error is null then 'read' else 'failed' end
  where version_id = p_version and agent_id = p_agent and status = 'reading';
  if not found then return false; end if;
  if p_error is null and p_text is not null then update app.document_versions set text_sealed = p_text where id = p_version; end if;
  return true;
end
$$;
