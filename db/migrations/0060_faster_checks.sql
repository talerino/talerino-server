-- Whose entries one sees is asked once for each query, not once for each entry of everybody on the server. The rule itself stays in one
-- place, app.member_role, and stays the same.

-- As before, but in a language that keeps its plan: asked for one row at a time, planning took far longer than the answer.
create or replace function app.member_role(p_account uuid) returns text
language plpgsql stable security definer set search_path = app, pg_temp as $$
begin
  return coalesce(
    (select case when cm.role in ('owner', 'admin') then 'owner' when cm.role = 'viewer' then 'viewer' else a.community_role end
     from app.accounts a
     join app.community_members cm on cm.community_id = a.community_id and cm.user_id = app.current_user_id()
     where a.id = p_account and a.owner_id is null),
    (select m.role from app.account_members m where m.account_id = p_account and m.user_id = app.current_user_id()),
    (select case when cm.role = 'viewer' then 'viewer' else a.community_role end
     from app.accounts a
     join app.community_members cm on cm.community_id = a.community_id and cm.user_id = app.current_user_id()
     where a.id = p_account));
end
$$;

create or replace function app.community_role(p_community uuid) returns text
language plpgsql stable security definer set search_path = app, pg_temp as $$
begin
  return (select m.role from app.community_members m where m.community_id = p_community and m.user_id = app.current_user_id());
end
$$;

-- The accounts on which the person who asks has any role. Where to look is only a shortcut; member_role decides.
create function app.my_accounts() returns uuid[]
language plpgsql stable security definer set search_path = app, pg_temp as $$
begin
  return (select coalesce(array_agg(x.id), '{}') from (
    select m.account_id as id from app.account_members m where m.user_id = app.current_user_id()
    union
    select a.id from app.accounts a join app.community_members cm on cm.community_id = a.community_id where cm.user_id = app.current_user_id()) x
  where app.member_role(x.id) is not null);
end
$$;
revoke all on function app.my_accounts() from public;
grant execute on function app.my_accounts() to ctrack_app, ctrack_worker;

alter policy entries_select on app.entries using (
  account_id = any ((select app.my_accounts())::uuid[]) or (to_account_id is not null and to_account_id = any ((select app.my_accounts())::uuid[])));
