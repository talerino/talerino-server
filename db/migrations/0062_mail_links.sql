-- Accounts that people make themselves, and forgotten passwords, by a link sent to their address (docs/auth.md, "By email").
-- Only a server with a mail server in .env sends any. The console can't name one: whoever got into it could have the links sent to themselves.

-- 'register' makes a new account, 'forgot' sets a password for a person there is. Both are made only by mail_link below.
alter table app.sign_in_links
  drop constraint sign_in_links_kind_check,
  drop constraint sign_in_links_check,
  add constraint sign_in_links_kind_check check (kind in ('invite', 'reset', 'register', 'forgot')),
  add constraint sign_in_links_check check ((kind in ('reset', 'forgot')) = (user_id is not null));
create index sign_in_links_email_idx on app.sign_in_links (lower(email));

-- How many emails went out, in all and to each address. The keys are keyed hashes: no address can be read here.
create table app.mail_counts (
  day  date not null,
  key  bytea not null check (octet_length(key) = 32),
  sent int not null default 0,
  primary key (day, key)
);
alter table app.mail_counts enable row level security;
-- No policy and no grant: the function below only.

-- Counts one for each key before it is sent. False, and nothing counted, when one of them has had its share for today.
create function app.mail_count(p_keys bytea[], p_most int[]) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  v_day date := (now() at time zone 'UTC')::date;
begin
  delete from app.mail_counts where day < v_day - 1;
  insert into app.mail_counts (day, key) select v_day, k from unnest(p_keys) k order by k on conflict do nothing;
  perform 1 from app.mail_counts where day = v_day and key = any (p_keys) order by key for update;
  if exists (select 1 from unnest(p_keys, p_most) as u (k, m) join app.mail_counts c on c.day = v_day and c.key = u.k where c.sent >= u.m) then return false; end if;
  update app.mail_counts set sent = sent + 1 where day = v_day and key = any (p_keys);
  return true;
end
$$;

-- What to write to this address, and the link for it if there is one:
--   register, forgot  the link was made
--   known             has an account with a password already
--   other             has an account, but signs in another way
--   unconfirmed       has a password, but nobody has confirmed that the address is theirs: a link could give the account to somebody else
--   none              nothing; nobody is told that
create function app.mail_link(p_hash bytea, p_email text, p_want text, p_allowed boolean) returns text
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  v_user uuid;
  v_active boolean;
  v_confirmed boolean;
begin
  if p_want not in ('register', 'forgot') then raise exception 'not this way' using errcode = '42501'; end if;
  select u.id, u.status = 'active', u.email_verified and lower(u.email) = lower(l.email) into v_user, v_active, v_confirmed
  from app.local_accounts l join app.users u on u.id = l.user_id where lower(l.email) = lower(p_email);
  if found then
    if not v_active then return 'none'; end if;
    if p_want = 'register' then return 'known'; end if;
    if not v_confirmed then return 'unconfirmed'; end if;
    insert into app.sign_in_links (token_hash, kind, email, user_id, expires_at) values (p_hash, 'forgot', p_email, v_user, now() + interval '1 hour');
    return 'forgot';
  end if;
  if exists (select 1 from app.users where lower(email) = lower(p_email) and email_verified and status = 'active') then return 'other'; end if;
  if p_want = 'forgot' or not p_allowed then return 'none'; end if;
  insert into app.sign_in_links (token_hash, kind, email, expires_at) values (p_hash, 'register', p_email, now() + interval '1 day');
  return 'register';
end
$$;

-- As in 0033, and the two new kinds.
create or replace function app.link_accept(p_hash bytea, p_name text, p_password text, p_codes bytea[]) returns uuid
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  l app.sign_in_links;
  uid uuid;
begin
  select * into l from app.sign_in_links where token_hash = p_hash for update;
  if not found or not app.link_good(l) then return null; end if;
  if l.kind in ('invite', 'register') then
    if exists (select 1 from app.local_accounts where lower(email) = lower(l.email)) then return null; end if;
    -- An invitation's address is what the console typed: never trusted, so it opens no invitation to a household. A 'register' link was
    -- sent to the address, so whoever has it reads the mail there.
    insert into app.users (email, display_name, email_verified, email_from, last_seen_at)
    values (l.email, left(p_name, 300), l.kind = 'register', case when l.kind = 'register' then 'local' end, now()) returning id into uid;
    insert into app.local_accounts (user_id, email, password_hash) values (uid, l.email, p_password);
    insert into app.user_identities (provider, subject, user_id) values ('local', uid::text, uid);
    insert into app.audit_log (actor_kind, actor, action) values ('user', uid::text, case when l.kind = 'register' then 'sign_in.registered' else 'sign_in.joined' end);
  elsif l.kind = 'forgot' then
    uid := l.user_id;
    -- Still the same person at the same confirmed address. The second factor and the recovery codes stay as they are: reading somebody's
    -- mail replaces their password and nothing more.
    if not exists (select 1 from app.users u join app.local_accounts a on a.user_id = u.id
                   where u.id = uid and u.status = 'active' and u.email_verified and lower(u.email) = lower(l.email) and lower(a.email) = lower(l.email)) then return null; end if;
    perform app.password_set(uid, p_password, null);
  else
    uid := l.user_id;
    if not exists (select 1 from app.users where id = uid and status = 'active') then return null; end if;
    insert into app.local_accounts (user_id, email, password_hash, reset_by_server_at) values (uid, l.email, p_password, now())
    on conflict (user_id) do update set password_hash = excluded.password_hash, password_set_at = now(), reset_by_server_at = now(),
      totp_sealed = case when l.clear_second_factor then null else local_accounts.totp_sealed end,
      totp_since = case when l.clear_second_factor then null else local_accounts.totp_since end, totp_pending = null;
    insert into app.user_identities (provider, subject, user_id) values ('local', uid::text, uid) on conflict do nothing;
    delete from app.sessions where user_id = uid;
    insert into app.audit_log (actor_kind, actor, action) values ('user', uid::text, 'sign_in.reset_by_server');
  end if;
  if l.kind <> 'forgot' then perform app.recovery_codes_new(uid, p_codes); end if;
  update app.sign_in_links set used_at = now() where id = l.id;
  -- Others that were sent to this address are good for nothing any more.
  update app.sign_in_links set withdrawn_at = now() where kind in ('register', 'forgot') and lower(email) = lower(l.email) and used_at is null and withdrawn_at is null;
  return uid;
end
$$;

-- The console shows which mail server .env has, and can ask the app for a test email.
alter table app.sign_in_settings
  add column mail_server            text check (length(mail_server) <= 700),
  add column mail_test_to           text check (length(mail_test_to) <= 320),
  add column mail_test_requested_at timestamptz,
  add column mail_tested_at         timestamptz,
  add column mail_test_problem      text check (length(mail_test_problem) <= 300);   -- one of the app's own sentences; null: it was accepted
grant update (mail_server, mail_tested_at, mail_test_problem) on app.sign_in_settings to ctrack_app;
grant update (mail_test_to, mail_test_requested_at) on app.sign_in_settings to ctrack_admin;

revoke execute on function app.mail_count(bytea[], int[]), app.mail_link(bytea, text, text, boolean) from public;
grant execute on function app.mail_count(bytea[], int[]), app.mail_link(bytea, text, text, boolean) to ctrack_app;
-- ctrack_admin and ctrack_worker: neither function.
