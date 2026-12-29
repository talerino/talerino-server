-- Events (docs/events.md): appointments, birthdays, services, and what they are about and cost. Dates and times are those on the wall where the
-- household lives; no time zone is stored. ctrack_admin and ctrack_worker: nothing.
create table app.events (
  id                uuid primary key default gen_random_uuid(),
  owner_id          uuid references app.users (id),
  shared_account_id uuid references app.accounts (id) on delete set null constraint events_not_on_accounts check (shared_account_id is null), -- only so that the shared rules fit
  community_id      uuid references app.communities (id) on delete cascade,
  title             text not null constraint events_title_length check (length(trim(title)) between 1 and 150),
  starts_on         date not null constraint events_starts_on check (starts_on between '1900-01-01' and '2200-12-31'),
  starts_at         time, -- null: the whole day
  ends_on           date not null constraint events_span check (ends_on - starts_on between 0 and 365),
  ends_at           time constraint events_ends_at check (ends_at is null or (starts_at is not null and (ends_on > starts_on or ends_at >= starts_at))),
  interval_unit     text constraint events_unit check (interval_unit in ('day', 'week', 'month', 'year')), -- null: once
  interval_count    int not null default 1 constraint events_count check (interval_count between 1 and 1000),
  repeat_until      date,
  place             text constraint events_place_length check (length(place) <= 200),
  who               text constraint events_who_length check (length(who) <= 100), -- for whom, in words: children and pets have no account here
  note              text constraint events_note_length check (length(note) <= 2000),
  project_id        uuid references app.projects (id) on delete set null,
  item_id           uuid references app.items (id) on delete set null,
  created_at        timestamptz not null default now(),
  constraint events_has_home check (owner_id is not null or community_id is not null)
);
create index events_owner_idx on app.events (owner_id);
create index events_community_idx on app.events (community_id) where community_id is not null;
create index events_project_idx on app.events (project_id) where project_id is not null;
create index events_item_idx on app.events (item_id) where item_id is not null;
create trigger events_keep_home before update on app.events for each row execute function app.keep_home();
create trigger events_check_home before insert on app.events for each row execute function app.check_new_home();
create trigger events_created before update of created_at on app.events for each row execute function app.keep_created();

-- What became of one date of an event: done, so that a service has its history, or left out this once.
create table app.event_marks (
  event_id  uuid not null references app.events (id) on delete cascade,
  on_date   date not null,
  state     text not null constraint event_marks_state check (state in ('done', 'skipped')),
  marked_by uuid references app.users (id) on delete set null default app.current_user_id(),
  marked_at timestamptz not null default now(),
  primary key (event_id, on_date)
);
create index event_marks_by_idx on app.event_marks (marked_by);

-- A payment that was for an event, the whole of it. One event at most, so that nothing counts twice.
create table app.event_entries (
  entry_id uuid primary key references app.entries (id) on delete cascade,
  event_id uuid not null references app.events (id) on delete cascade
);
create index event_entries_event_idx on app.event_entries (event_id);

-- The expected cost of an event is a planned cost like any other, and is paid there.
alter table app.recurring_costs add column event_id uuid references app.events (id) on delete set null;
create unique index recurring_costs_event_idx on app.recurring_costs (event_id) where event_id is not null;

create function app.can_view_event(p_event uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.events e where e.id = p_event and app.can_view_shared(e.owner_id, null, e.community_id))
$$;
create function app.can_edit_event(p_event uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.events e where e.id = p_event and app.can_edit_shared(e.owner_id, null, e.community_id))
$$;
create function app.made_entry(p_entry uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.entries where id = p_entry and created_by = app.current_user_id())
$$;

alter table app.events enable row level security;
alter table app.event_marks enable row level security;
alter table app.event_entries enable row level security;
create policy events_select on app.events for select to ctrack_app using (app.can_view_shared(owner_id, null, community_id));
create policy events_insert on app.events for insert to ctrack_app
  with check (owner_id = app.current_user_id() and (community_id is null or app.community_role(community_id) in ('owner', 'admin', 'member')));
create policy events_update on app.events for update to ctrack_app
  using (app.can_edit_shared(owner_id, null, community_id)) with check (app.can_edit_shared(owner_id, null, community_id));
create policy events_delete on app.events for delete to ctrack_app
  using (owner_id = app.current_user_id() or (owner_id is null and app.community_role(community_id) in ('owner', 'admin')));
create policy event_marks_select on app.event_marks for select to ctrack_app using (app.can_view_event(event_id));
create policy event_marks_insert on app.event_marks for insert to ctrack_app with check (app.can_edit_event(event_id) and marked_by = app.current_user_id());
create policy event_marks_delete on app.event_marks for delete to ctrack_app using (app.can_edit_event(event_id));
create policy event_entries_select on app.event_entries for select to ctrack_app using (app.can_view_event(event_id) or app.made_entry(entry_id));
-- Only one's own payments: everyone who sees the event then sees their date and amount.
create policy event_entries_insert on app.event_entries for insert to ctrack_app
  with check (app.can_edit_event(event_id) and exists (select 1 from app.entries e where e.id = entry_id and e.created_by = app.current_user_id() and e.kind <> 'transfer'));
create policy event_entries_delete on app.event_entries for delete to ctrack_app using (app.can_edit_event(event_id) or app.made_entry(entry_id));
grant select, insert, delete on app.events, app.event_marks, app.event_entries to ctrack_app;
grant update (title, starts_on, starts_at, ends_on, ends_at, interval_unit, interval_count, repeat_until, place, who, note, project_id, item_id, community_id) on app.events to ctrack_app;

-- As for cost centres: date, amount and who paid for everyone who sees the event; the rest only for who may see that payment's details anyway.
create function app.event_spending(p_event uuid)
returns table (entry_id uuid, occurred_on date, minor bigint, currency text, paid_by text, mine boolean, contact text, category text, details_hidden boolean)
language sql stable security definer set search_path = app, pg_temp as $$
  select e.id, e.occurred_on, case when e.kind = 'income' then -1 else 1 end * e.amount_minor, e.currency::text, coalesce(nullif(u.display_name, ''), u.email::text),
         e.created_by = app.current_user_id(), case when s.seen then d.payee_text end, case when s.seen then c.name end, not s.seen
  from app.event_entries x join app.entries e on e.id = x.entry_id join app.users u on u.id = e.created_by
  cross join lateral (select app.can_see_details(e.id) as seen) s
  left join app.entry_details d on d.entry_id = e.id left join app.categories c on c.id = d.category_id
  where x.event_id = p_event and app.can_view_event(p_event)
$$;

-- ---------- dates ----------
-- The days a repetition falls on, counted from the first one and on its own day: the 31st doesn't creep to the 28th.
create function app.repeat_days(p_start date, p_unit text, p_count int, p_until date, p_from date, p_to date) returns setof date
language sql immutable set search_path = app, pg_temp as $$
  select x.d from generate_series(
    case when p_unit is null then 0 else greatest(0, (p_from - p_start) / (p_count * case p_unit when 'day' then 1 when 'week' then 7 when 'month' then 31 else 366 end) - 1) end,
    case when p_unit is null then 0 else greatest(0, (p_to - p_start) / (p_count * case p_unit when 'day' then 1 when 'week' then 7 when 'month' then 28 else 365 end)) end) n
  cross join lateral (select case when n = 0 then p_start when p_unit = 'day' then p_start + n * p_count when p_unit = 'week' then p_start + 7 * n * p_count
    else app.day_in_month((date_trunc('month', p_start::timestamp) + make_interval(months => n * p_count * case p_unit when 'year' then 12 else 1 end))::date, extract(day from p_start)::int) end as d) x
  where x.d between p_from and p_to and (p_until is null or x.d <= p_until)
$$;

-- Every date of the events one sees that touches the period, without those left out. As whoever asks.
create function app.event_dates(p_from date, p_to date) returns table (r_event uuid, r_on date, r_until date, r_done boolean)
language sql stable set search_path = app, pg_temp as $$
  select e.id, d.d, d.d + (e.ends_on - e.starts_on), m.state is not null
  from app.events e cross join lateral app.repeat_days(e.starts_on, e.interval_unit, e.interval_count, e.repeat_until, p_from - (e.ends_on - e.starts_on), p_to) d (d)
  left join app.event_marks m on m.event_id = e.id and m.on_date = d.d
  where m.state is distinct from 'skipped'
$$;

-- The calendar and events as one list. A planned cost that is the expected cost of an event on that day says so (r_event): who shows both kinds shows
-- it once, with the event.
create function app.agenda(p_from date, p_to date)
returns table (r_kind text, r_id uuid, r_on date, r_title text, r_minor bigint, r_currency text, r_community uuid, r_mine boolean,
               r_event uuid, r_at time, r_until date, r_ends_at time, r_place text, r_done boolean)
language sql stable set search_path = app, pg_temp as $$
  with days as materialized (select * from app.event_dates(p_from, p_to))
  select c.r_kind, c.r_id, c.r_on, c.r_title, c.r_minor, c.r_currency, c.r_community, c.r_mine,
         (select d.r_event from app.recurring_costs r join days d on d.r_event = r.event_id and d.r_on = c.r_on where r.id = c.r_id and c.r_kind = 'planned'),
         null::time, null::date, null::time, null::text, false
  from app.calendar(p_from, p_to) c
  union all
  select 'event', e.id, d.r_on, e.title, p.expected_minor, p.currency::text, e.community_id, e.owner_id is not distinct from app.current_user_id(),
         e.id, e.starts_at, d.r_until, e.ends_at, e.place, d.r_done
  from days d join app.events e on e.id = d.r_event left join app.recurring_costs p on p.event_id = e.id and p.active
$$;

revoke all on function app.can_view_event(uuid), app.can_edit_event(uuid), app.made_entry(uuid), app.event_spending(uuid), app.repeat_days(date, text, int, date, date, date),
  app.event_dates(date, date), app.agenda(date, date) from public;
grant execute on function app.can_view_event(uuid), app.can_edit_event(uuid), app.made_entry(uuid), app.event_spending(uuid), app.repeat_days(date, text, int, date, date, date),
  app.event_dates(date, date), app.agenda(date, date) to ctrack_app;

-- ---------- documents about an event ----------
alter table app.document_links add column event_id uuid references app.events (id) on delete cascade,
  drop constraint document_links_one, drop constraint document_links_once,
  add constraint document_links_one check (num_nonnulls(account_id, entry_id, planned_id, item_id, project_id, project_line_id, offer_id, event_id) = 1),
  add constraint document_links_once unique nulls not distinct (document_id, account_id, entry_id, planned_id, item_id, project_id, project_line_id, offer_id, event_id);
create index document_links_event_idx on app.document_links (event_id) where event_id is not null;
do $do$
declare p record;
begin
  -- As they are, with one more kind.
  for p in select policyname, qual, with_check from pg_policies where schemaname = 'app' and tablename = 'document_links' and policyname in ('document_links_select', 'document_links_insert') loop
    if p.qual is not null then execute format('alter policy %I on app.document_links using ((%s) or (event_id is not null and app.can_view_document(document_id) and app.can_view_event(event_id)))', p.policyname, p.qual);
    else execute format('alter policy %I on app.document_links with check ((%s) or (event_id is not null and app.can_edit_document(document_id) and app.can_view_event(event_id)))', p.policyname, p.with_check); end if;
  end loop;
end $do$;

-- ---------- as before, with events: handing over, leaving, starting again, matching ----------
do $do$
declare
  change text[];
  f text;
begin
  foreach change slice 1 in array array[
    ['app.hand_over(text, uuid, uuid)', $t$when 'cost-centre' then 'cost_centres' end;$t$, $t$when 'cost-centre' then 'cost_centres' when 'event' then 'events' end;$t$],
    -- Its expected cost goes along.
    ['app.hand_over(text, uuid, uuid)', $t$p_community, moved;
  end if;
  return true;$t$, $t$p_community, moved;
  end if;
  if tbl = 'events' then
    update app.recurring_costs set owner_id = null, shared_account_id = null, community_id = p_community where event_id = any (moved) and owner_id = me;
  end if;
  return true;$t$],
    ['app.release_shared(uuid, uuid)', $t$'cost_centres', $t$, $t$'cost_centres', 'events', $t$],
    ['app.reset_my_data()', $t$'cost_centres', 'analytics_views', $t$, $t$'cost_centres', 'events', 'analytics_views', $t$],
    ['app.my_data_counts()', $t$union all select owner_id, community_id, shared_account_id from app.cost_centres$t$,
      $t$union all select owner_id, community_id, shared_account_id from app.cost_centres union all select owner_id, community_id, shared_account_id from app.events$t$],
    ['app.import_candidates(uuid[], date, date)', $t$and not exists (select 1 from app.cost_centre_entries k where k.entry_id = s.id)$t$,
      $t$and not exists (select 1 from app.cost_centre_entries k where k.entry_id = s.id) and not exists (select 1 from app.event_entries v where v.entry_id = s.id)$t$]
  ] loop
    f := pg_get_functiondef(change[1]::regprocedure);
    if strpos(f, change[2]) = 0 then raise exception '% is not as expected', change[1]; end if;
    execute replace(f, change[2], change[3]);
  end loop;
end $do$;

alter table app.calendar_feeds drop constraint calendar_feeds_kinds_check;
alter table app.calendar_feeds add constraint calendar_feeds_kinds_check
  check (cardinality(kinds) between 1 and 7 and kinds <@ array['payments', 'events', 'documents', 'warranties', 'food', 'projects', 'plugins']);
