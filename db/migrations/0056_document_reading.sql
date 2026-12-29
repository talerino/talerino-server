-- One's own receipt agent also reads one's own documents: the words of scans, for the search, and proposals for title, type, other party,
-- dates and tags. Off until switched on. Never through an agent that somebody else owns: see app.agent_next_document.

alter table app.user_preferences
  add column document_agent_id uuid references app.ocr_agents (id) on delete set null,
  add column documents_read_from timestamptz; -- only files stored since; null: all
create index user_preferences_document_agent_idx on app.user_preferences (document_agent_id);

-- What became of a file that an agent was asked to read. One row per stored file (version), belonging to the document's owner.
create table app.document_readings (
  version_id  uuid primary key references app.document_versions (id) on delete cascade,
  document_id uuid not null references app.documents (id) on delete cascade,
  user_id     uuid not null references app.users (id) on delete cascade,
  status      text not null default 'waiting' check (status in ('waiting', 'reading', 'read', 'failed')),
  agent_id    uuid references app.ocr_agents (id) on delete set null,
  attempts    int not null default 0,
  lease_until timestamptz,
  error       text check (length(error) <= 200), -- one of the agent's own fixed reasons, never anything from the file
  suggested   bytea,       -- the proposals, encrypted with a key made from the file's own, like document_versions.text_sealed
  read_at     timestamptz,
  settled_at  timestamptz, -- accepted, changed or dismissed by the person
  created_at  timestamptz not null default now()
);
create index document_readings_document_idx on app.document_readings (document_id);
create index document_readings_user_idx on app.document_readings (user_id);
create index document_readings_agent_idx on app.document_readings (agent_id);

alter table app.document_readings enable row level security;
-- The owner only, also when the document is shared: the proposals are for the one who can take them over.
create policy document_readings_own on app.document_readings for select to ctrack_app using (user_id = app.current_user_id());
create policy document_readings_settle on app.document_readings for update to ctrack_app using (user_id = app.current_user_id()) with check (user_id = app.current_user_id());
grant select on app.document_readings to ctrack_app;
grant update (settled_at) on app.document_readings to ctrack_app;

-- Only one's own agent can be chosen, and only a file type it can open is ever handed out.
create function app.set_document_agent(p_agent uuid, p_all boolean) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
declare me uuid := app.current_user_id();
begin
  if me is null then raise exception 'not allowed' using errcode = '42501'; end if;
  if p_agent is not null and not exists (select 1 from app.ocr_agents where id = p_agent and owner_id = me and revoked_at is null) then return false; end if;
  insert into app.user_preferences (user_id, document_agent_id, documents_read_from)
  values (me, p_agent, case when p_all or p_agent is null then null else now() end)
  on conflict (user_id) do update set document_agent_id = excluded.document_agent_id,
    -- Another agent, or the same choice again, doesn't move the day.
    documents_read_from = case when p_all or p_agent is null then null
                               when user_preferences.document_agent_id is not null then coalesce(user_preferences.documents_read_from, now()) else now() end;
  return true;
end
$$;

create function app.agent_reads_type(p_type text) returns boolean language sql immutable as
$$ select p_type in ('application/pdf', 'image/jpeg', 'image/png') $$;

-- The files an agent still has to read: the newest version of its owner's own documents. Not what a community owns, not receipts (they are read
-- as receipts), nothing from the bin.
create function app.document_queue(p_agent uuid)
returns table (r_version uuid, r_document uuid, r_user uuid, r_created timestamptz)
language sql stable security definer set search_path = app, pg_temp as $$
  select v.id, d.id, a.owner_id, v.created_at
  from app.ocr_agents a
  join app.user_preferences p on p.user_id = a.owner_id and p.document_agent_id = a.id
  join app.documents d on d.owner_id = a.owner_id and d.deleted_at is null and d.source <> 'receipt'
  join lateral (select * from app.document_versions where document_id = d.id order by no desc limit 1) v on app.agent_reads_type(v.content_type)
  left join app.document_readings r on r.version_id = v.id
  where a.id = p_agent and a.revoked_at is null
    and (r.version_id is null and (p.documents_read_from is null or v.created_at >= p.documents_read_from)
         or r.status = 'waiting' or r.status = 'reading' and r.lease_until < now())
$$;

create function app.agent_next_document(p_agent uuid) returns table (r_version uuid, r_content_type text)
language plpgsql security definer set search_path = app, pg_temp as $$
declare next record;
begin
  if exists (select 1 from app.ocr_agents where id = p_agent and coalesce((settings ->> 'paused')::boolean, false)) then return; end if;
  -- One that ended the agent three times is not tried for ever.
  update app.document_readings set status = 'failed', lease_until = null, error = 'Reading was interrupted several times'
  where agent_id = p_agent and status = 'reading' and lease_until < now() and attempts >= 3;
  select * into next from app.document_queue(p_agent) order by r_created desc limit 1;
  if not found then return; end if;
  insert into app.document_readings as r (version_id, document_id, user_id, status, agent_id, attempts, lease_until)
  values (next.r_version, next.r_document, next.r_user, 'reading', p_agent, 1, now() + interval '1 hour')
  on conflict (version_id) do update set status = 'reading', agent_id = p_agent, attempts = r.attempts + 1, lease_until = now() + interval '1 hour', error = null
    where r.status = 'waiting' or r.status = 'reading' and r.lease_until < now();
  if not found then return; end if; -- asked twice at the same moment
  return query select v.id, v.content_type from app.document_versions v where v.id = next.r_version;
end
$$;

-- The file an agent holds, for the server to open. Nothing once the person has switched it off, revoked the agent, or thrown the document away.
create function app.agent_document(p_agent uuid, p_version uuid)
returns table (r_storage_key uuid, r_wrapped_key bytea, r_content_type text, r_bytes bigint, r_text bytea, r_file_name text, r_title text, r_type text, r_party text,
               r_from date, r_until date, r_tags text[])
language sql stable security definer set search_path = app, pg_temp as $$
  select v.storage_key, v.wrapped_key, v.content_type, v.bytes, v.text_sealed, v.file_name, d.title, d.type, d.party, d.valid_from, d.valid_until, d.tags
  from app.document_readings r
  join app.document_versions v on v.id = r.version_id
  join app.documents d on d.id = v.document_id and d.deleted_at is null
  join app.ocr_agents a on a.id = p_agent and a.revoked_at is null and a.owner_id = r.user_id and a.owner_id = d.owner_id
  join app.user_preferences p on p.user_id = r.user_id and p.document_agent_id = a.id
  where r.version_id = p_version and r.agent_id = p_agent and r.status = 'reading'
$$;

-- The words its owner already uses, so that the agent proposes the same ones, and the language of their app (null: whatever the browser says).
create function app.agent_document_words(p_agent uuid) returns table (r_tags text[], r_types text[], r_language text)
language sql stable security definer set search_path = app, pg_temp as $$
  with own as (
    select d.tags, d.type from app.documents d join app.ocr_agents a on a.id = p_agent and a.revoked_at is null and a.owner_id = d.owner_id
    join app.user_preferences p on p.user_id = a.owner_id and p.document_agent_id = a.id
    where d.deleted_at is null and d.source <> 'receipt'
  )
  select coalesce((select array_agg(x order by n desc, x) from (select x, count(*) n from own, unnest(tags) x group by x order by n desc, x limit 60) t), '{}'),
         coalesce((select array_agg(type order by n desc, type) from (select type, count(*) n from own where type is not null group by type order by n desc, type limit 30) t), '{}'),
         (select nullif(case when s.language_forced then s.language else coalesce(p.language, s.language) end, 'browser')
          from app.system_settings s, app.ocr_agents a left join app.user_preferences p on p.user_id = a.owner_id where a.id = p_agent)
$$;

-- p_text: null leaves the words that are there.
create function app.agent_submit_document(p_agent uuid, p_version uuid, p_text bytea, p_suggested bytea, p_error text) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  if not exists (select 1 from app.agent_document(p_agent, p_version)) then return false; end if;
  update app.document_readings set lease_until = null, read_at = now(), error = p_error, suggested = p_suggested, settled_at = null,
    status = case when p_error is null then 'read' else 'failed' end
  where version_id = p_version;
  if p_error is null and p_text is not null then update app.document_versions set text_sealed = p_text where id = p_version; end if;
  return true;
end
$$;

-- "Read again", or read one that is older than the day it was switched on.
create function app.read_document_again(p_document uuid) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
declare me uuid := app.current_user_id();
begin
  insert into app.document_readings as r (version_id, document_id, user_id)
  select v.id, d.id, me from app.documents d
  join lateral (select * from app.document_versions where document_id = d.id order by no desc limit 1) v on app.agent_reads_type(v.content_type)
  join app.user_preferences p on p.user_id = me and p.document_agent_id is not null
  where d.id = p_document and d.owner_id = me and d.deleted_at is null and d.source <> 'receipt'
  on conflict (version_id) do update set status = 'waiting', attempts = 0, lease_until = null, error = null, suggested = null, read_at = null, settled_at = null
    where r.status <> 'reading' or r.lease_until < now();
  return found;
end
$$;

-- How far the person's agent is.
create function app.document_reading_progress() returns table (r_waiting bigint, r_failed bigint)
language sql stable security definer set search_path = app, pg_temp as $$
  select (select count(*) from app.user_preferences p, app.document_queue(p.document_agent_id) where p.user_id = app.current_user_id())
           + (select count(*) from app.document_readings where user_id = app.current_user_id() and status = 'reading' and lease_until >= now()),
         (select count(*) from app.document_readings r join app.documents d on d.id = r.document_id and d.deleted_at is null
          where r.user_id = app.current_user_id() and r.status = 'failed')
$$;

-- The browser looks for words in a PDF once. When it finds none (a scan), it no longer removes what the agent has read.
create or replace function app.set_version_text(p_version uuid, p_sealed bytea) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  update app.document_versions v set text_sealed = coalesce(p_sealed, v.text_sealed), text_at = now()
  where v.id = p_version and v.text_at is null and app.can_edit_document(v.document_id);
  return found;
end
$$;

revoke execute on function app.set_document_agent(uuid, boolean), app.document_queue(uuid), app.agent_next_document(uuid), app.agent_document(uuid, uuid),
  app.agent_document_words(uuid), app.agent_submit_document(uuid, uuid, bytea, bytea, text), app.read_document_again(uuid), app.document_reading_progress() from public;
grant execute on function app.set_document_agent(uuid, boolean), app.agent_next_document(uuid), app.agent_document(uuid, uuid),
  app.agent_document_words(uuid), app.agent_submit_document(uuid, uuid, bytea, bytea, text), app.read_document_again(uuid), app.document_reading_progress() to ctrack_app;
-- ctrack_admin and ctrack_worker: nothing.
