-- The history of outgoing email ends after 30 days, also on a server that sends nothing any more: until now old rows went only when a new one came.
create function app.mail_tidy() returns void
language sql security definer set search_path = app, pg_temp as $$
  delete from app.mail_log where at < now() - interval '30 days';
  delete from app.mail_counts where day < (now() at time zone 'UTC')::date - 1;
$$;
revoke execute on function app.mail_tidy() from public;
grant execute on function app.mail_tidy() to ctrack_app;
