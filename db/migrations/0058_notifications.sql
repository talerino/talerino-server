-- Notifications (docs/notifications.md): browsers a person has allowed to be told something, what about, and what was sent already. The API makes and
-- sends them, reading as the person. ctrack_admin and ctrack_worker: nothing.
alter table app.events add column remind_minutes int constraint events_remind check (remind_minutes between 0 and 43200); -- before the start; of a whole day: before its morning. null: not
grant update (remind_minutes) on app.events to ctrack_app;

create table app.push_devices (
  id         uuid primary key default gen_random_uuid(),
  user_id    uuid not null default app.current_user_id() references app.users (id) on delete cascade,
  endpoint   text not null unique constraint push_devices_endpoint_length check (length(endpoint) <= 1000), -- where the browser's maker takes messages; who knows it can only send what the keys below allow
  p256dh     bytea not null check (length(p256dh) = 65),
  auth       bytea not null check (length(auth) = 16),
  name       text not null constraint push_devices_name_length check (length(name) between 1 and 100),
  created_at timestamptz not null default now(),
  sent_at    timestamptz
);
create index push_devices_user_idx on app.push_devices (user_id);

create table app.push_settings (
  user_id   uuid primary key default app.current_user_id() references app.users (id) on delete cascade,
  kinds     text[] not null default array['events', 'payments', 'documents', 'warranties', 'food'] check (kinds <@ array['events', 'payments', 'documents', 'warranties', 'food']),
  time_zone text not null default 'UTC' check (length(time_zone) <= 60),
  language  text not null default 'en' check (language ~ '^[a-z]{2}$'), -- as the app was last shown; what isn't Slovenian is told in English
  morning   time not null default '07:30',
  details   boolean not null default false -- names and amounts in the message itself, for everyone who sees the locked phone
);

-- Each message once, whatever is restarted. The key holds ids and dates, never a name.
create table app.push_sent (
  user_id uuid not null references app.users (id) on delete cascade,
  key     text not null check (length(key) <= 120),
  sent_at timestamptz not null default now(),
  primary key (user_id, key)
);

-- The server's own key pair (VAPID), made on first use. The private half is sealed with the API's key ring.
create table app.push_server (
  only_row   boolean primary key default true check (only_row),
  public_key bytea not null check (length(public_key) = 65),
  sealed     text not null
);

alter table app.push_devices enable row level security;
alter table app.push_settings enable row level security;
alter table app.push_sent enable row level security;
alter table app.push_server enable row level security;
create policy push_devices_own on app.push_devices for all to ctrack_app using (user_id = app.current_user_id()) with check (user_id = app.current_user_id());
create policy push_settings_own on app.push_settings for all to ctrack_app using (user_id = app.current_user_id()) with check (user_id = app.current_user_id());
create policy push_sent_own on app.push_sent for all to ctrack_app using (user_id = app.current_user_id()) with check (user_id = app.current_user_id());
create policy push_server_read on app.push_server for select to ctrack_app using (true);
create policy push_server_first on app.push_server for insert to ctrack_app with check (true);
create policy push_server_again on app.push_server for delete to ctrack_app using (true);
grant select, insert, delete on app.push_devices to ctrack_app;
grant update (sent_at) on app.push_devices to ctrack_app;
grant select, insert, update (kinds, time_zone, language, morning, details) on app.push_settings to ctrack_app;
grant select, insert, delete on app.push_sent to ctrack_app;
grant select, insert, delete on app.push_server to ctrack_app;

-- Another person signs in on the same browser: it is theirs from then on. The browser's address is a secret only it knows, so nobody takes another's.
create function app.push_take(p_endpoint text) returns void
language sql security definer set search_path = app, pg_temp as $$ delete from app.push_devices where endpoint = p_endpoint and user_id <> app.current_user_id() $$;

-- Whom to look at: everybody with a device who may sign in. Nothing about them.
create function app.push_people() returns setof uuid
language sql stable security definer set search_path = app, pg_temp as $$
  select distinct d.user_id from app.push_devices d join app.users u on u.id = d.user_id where u.status = 'active'
$$;
revoke all on function app.push_take(text), app.push_people() from public;
grant execute on function app.push_take(text), app.push_people() to ctrack_app;
