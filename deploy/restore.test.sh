#!/usr/bin/env bash
# A household loses its server. A real installation is filled over its own API (restore-test.py), copied, and deleted with every volume. On a new
# one, with new passwords and keys, the copy is restored with the commands of docs/operations.md (Real restore). Then both people sign in and see
# the same, down to the content of every file, and go on working. With images tagged "ci"; needs docker, age, jq and python3.
set -euo pipefail
cd "$(dirname "$0")"; here=$PWD; work=$(mktemp -d); mkdir "$work/old" "$work/new" "$work/pc"
end() { for one in old new; do (cd "$work/$one" && docker compose down -v) > /dev/null 2>&1 || true; done; rm -rf "$work"; }
trap 'code=$?; [ $code = 0 ] || { docker compose ps -a; docker compose logs --tail 40 prepare migrator api admin backup; } || true; end; exit $code' EXIT
fail() { echo "FAILED: $*"; exit 1; }
db() { docker compose exec -T postgres psql -v ON_ERROR_STOP=1 -U postgres -At "$@"; }
use() { python3 "$here/restore-test.py" "$@"; }
keys() { docker compose run --rm --no-deps -T prepare show-keys < /dev/null 2> /dev/null; }
ready() { for _ in $(seq 1 60); do ! curl -kfsS -o /dev/null https://localhost/auth/methods 2> /dev/null || return 0; sleep 2; done; fail "the server isn't ready"; }
# What stands in each table, as one line a table. Not the list of the copies themselves: the last one is still being made while it is taken.
tables() {
  db -d "$1" -c "select format('select %L || '' '' || count(*) || '' '' || coalesce(md5(string_agg(t::text, chr(10) order by t::text collate \"C\")), ''-'') from %I.%I t;', n.nspname || '.' || c.relname, n.nspname, c.relname)
    from pg_class c join pg_namespace n on n.oid = c.relnamespace where c.relkind = 'r' and n.nspname in ('app', 'public') and c.relname <> 'system_backups' order by 1" | db -d "$1"
}
copy() { # $1 where to; as the console and the backup program do it
  local id state
  id=$(db -q -d ctrack -c "insert into app.system_backups default values returning id")
  for _ in $(seq 1 90); do
    state=$(db -d ctrack -c "select case when error is not null then 'failed: ' || error when created_at is not null then 'ready, documents ' || with_files else 'waiting' end from app.system_backups where id = '$id'")
    [ "$state" = waiting ] || break; sleep 2
  done
  [ "$state" = "ready, documents true" ] || fail "the backup is $state"
  mkdir "$1"; docker compose cp "backup:/data/backups/$id.tar" - | tar -xO | tar -x -C "$1"
}
export ADMIN_PASSWORD="made-up-$(openssl rand -hex 12)" TALERINO_IMAGE=ghcr.io/talerino/talerino-server:ci
# As the guide says: age 1.4 makes another kind by itself, which the server can't use; older ones don't know the word.
age-keygen -pq=false -o "$work/pc/key.txt" 2> /dev/null || age-keygen -o "$work/pc/key.txt" 2> /dev/null
start() { cp "$here/docker-compose.yml" .; printf '%s\n' CTRACK_DOMAIN=localhost CTRACK_VERSION=ci "BACKUP_AGE_RECIPIENT=$(age-keygen -y "$work/pc/key.txt")" > .env; docker compose up -d --quiet-pull --pull missing; ready; }

echo "== a household in use"
cd "$work/old"; start; old=$(keys)
copy "$work/pc/first"   # documents can be stored once there is a copy
invite() { docker compose run --rm -T migrator invite "$1@example.com" "$1" < /dev/null | grep -oE 'https://localhost/welcome#[A-Za-z0-9_-]+'; }
use fill "$work/pc/state.json" "$(invite ana)" "$(invite bor)"
use admin docker compose run --rm -T admin create-admin keeper
docker compose stop caddy api worker admin 2> /dev/null   # so that nothing changes between the copy and the comparison
copy "$work/pc/copy"
{ tables ctrack; tables ctrack_admin; } > "$work/pc/tables"
[ "$(sed -n 's/^app\.entries \([0-9]*\) .*/\1/p' "$work/pc/tables")" -ge 121 ] || fail "the entries aren't there"
echo "== everything is lost"
docker compose down -v > /dev/null 2>&1; [ -z "$(docker volume ls -q --filter name=ctrack_)" ] || fail "a volume of the old server is left"

echo "== the copy is checked on the person's own computer"
grep -rqa "Marked\|ana@example.com" "$work/pc/copy" && fail "the copy is readable without the key"
bash "$here/restore-check.sh" "$work/pc/copy" "$work/pc/key.txt" | tee "$work/pc/said"
grep -q "^GOOD" "$work/pc/said" && grep -q "People: 2, accounts: 4, entries: 121" "$work/pc/said" && grep -q "Documents opened: 4" "$work/pc/said" || fail "the check says something else"

echo "== a new server"
cd "$work/new"; start
for name in CTRACK_FILES_KEY CTRACK_SIGNIN_KEY CTRACK_PASSWORD_KEY CTRACK_OWNER_PASSWORD; do [ "$(keys | grep "^$name=")" != "$(grep "^$name=" <<< "$old")" ] || fail "$name of the old server is still here"; done
open() { age -d -i "$work/pc/key.txt" "$work/pc/copy/$1.age"; }
open manifest.json | docker compose run --rm --no-deps -T migrator check-copy | grep -q "This server can take it" || fail "the new server doesn't take the copy"
docker compose stop caddy api worker admin backup 2> /dev/null
for pair in "ctrack ctrack_owner" "ctrack_admin ctrack_admin_identity"; do
  read -r name owner <<< "$pair"
  docker compose exec -T postgres psql -v ON_ERROR_STOP=1 -U postgres -c "alter database $name rename to ${name}_before" -c "create database $name owner $owner" > /dev/null
  open "$name.dump" | docker compose exec -T postgres pg_restore --exit-on-error -U postgres -d "$name"
done
docker compose exec -T postgres psql -U postgres -c "revoke all on database ctrack from public" -c "grant connect on database ctrack to ctrack_app, ctrack_worker, ctrack_admin" > /dev/null
docker compose exec -T postgres psql -U postgres -c "revoke all on database ctrack_admin from public" > /dev/null
docker compose exec -T postgres psql -U postgres -d ctrack -c "update app.system_backups set error = 'other', finished_at = now() where finished_at is null" > /dev/null
{ tables ctrack; tables ctrack_admin; } | diff "$work/pc/tables" - || fail "a table came back different"
open files.tar > files.tar
docker run --rm -v ctrack_files:/data/files -v "$PWD:/from:ro" ubuntu:26.04 sh -c "tar -xf /from/files.tar -C /data/files && chown -R 1654:1654 /data/files"
{ printf 'CTRACK_FILES_KEY=%s\n' "$(open files.key)"; open signin.keys; } >> .env
docker compose up -d --force-recreate > /dev/null 2>&1; rm files.tar; ready
for name in CTRACK_FILES_KEY CTRACK_SIGNIN_KEY CTRACK_PASSWORD_KEY; do [ "$(keys | grep "^$name=")" = "$(grep "^$name=" <<< "$old")" ] || fail "$name isn't the one from before"; done

echo "== both people and the administrator are back"
use compare "$work/pc/state.json"
docker compose run --rm --no-deps -T backup check-files < /dev/null || fail "a document is missing or damaged"
echo "== and the new server makes good copies too, without the keys in .env"
sed -i '/^CTRACK_.*_KEY=/d' .env; docker compose up -d --force-recreate > /dev/null 2>&1; ready
copy "$work/pc/later"; bash "$here/restore-check.sh" "$work/pc/later" "$work/pc/key.txt" | grep -q "^GOOD" || fail "the copy of the new server"
echo "All good."
