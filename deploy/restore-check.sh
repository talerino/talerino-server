#!/usr/bin/env bash
# Proves that a backup can be restored: puts it into a throw-away PostgreSQL on this computer, with the real roles, and stops at the first error.
# Nothing on the server is touched. Run it every three months and before every real restore (docs/operations.md).
# Usage: restore-check.sh <folder with the .age files> <file with the recovery key> [stamp]
#   The files of deploy/backup.sh (ctrack-<stamp>.dump.age and the others of that night; without a stamp the newest),
#   or an unpacked copy of the backup program (ctrack.dump.age and the others).
# Needs docker, age and tar, and Talerino's image to open the documents: the newest, or TALERINO_IMAGE. Prints counts and dates, no names or amounts.
set -euo pipefail
stop() { echo "NOT GOOD: $*" >&2; exit 1; }
[ $# -ge 2 ] || { sed -n '5,8s/^# \{0,1\}//p' "$0"; exit 2; }
folder=$(cd "$1" && pwd); key=$(realpath "$2"); here=$(cd "$(dirname "$0")" && pwd)
[ -f "$here/postgres/init-roles.sh" ] || stop "postgres/init-roles.sh must lie beside this script, as in the repository"
if [ -f "$folder/ctrack.dump.age" ]; then main=ctrack.dump.age admin=ctrack_admin.dump.age files=files.tar.age files_key=files.key.age signin=signin.keys.age
else
  stamp=${3:-$(find "$folder" -maxdepth 1 -name 'ctrack-*.dump.age' | sed 's/.*ctrack-\(.*\)\.dump\.age$/\1/' | sort | tail -n 1)}
  [ -n "$stamp" ] || stop "there is no ctrack-….dump.age in $folder"
  main=ctrack-$stamp.dump.age admin=ctrack_admin-$stamp.dump.age files=files-$stamp.tar.age files_key=files-$stamp.key.age signin=signin-$stamp.keys.age
fi
for f in "$main" "$admin" "$files"; do [ -f "$folder/$f" ] || stop "$f is missing; the backup is not complete"; done

box=ctrack-restore-check-$$
work=$(mktemp -d); trap 'docker rm -fv "$box" > /dev/null 2>&1 || true; rm -rf "${work:?}"' EXIT
password() { od -An -N18 -tx1 /dev/urandom | tr -d ' \n'; }
echo "Starting an empty PostgreSQL with Talerino's roles"
docker run -d --name "$box" --network none -e POSTGRES_PASSWORD="$(password)" -e CTRACK_OWNER_PASSWORD="$(password)" -e CTRACK_APP_PASSWORD="$(password)" \
  -e CTRACK_WORKER_PASSWORD="$(password)" -e CTRACK_ADMIN_DB_PASSWORD="$(password)" -e CTRACK_ADMIN_IDENTITY_PASSWORD="$(password)" \
  -v "$here/postgres/init-roles.sh:/docker-entrypoint-initdb.d/10-roles.sh:ro" postgres:17 > /dev/null
# While it sets itself up it listens on its socket only; over the network it answers when all is done.
for i in $(seq 1 60); do docker exec "$box" pg_isready -q -h 127.0.0.1 -U postgres && break; [ "$i" -lt 60 ] || stop "PostgreSQL did not start"; sleep 1; done
ask() { docker exec -i "$box" psql -v ON_ERROR_STOP=1 -U postgres -At -d "$@"; }

for part in "ctrack $main" "ctrack_admin $admin"; do
  read -r database file <<< "$part"
  echo "Restoring $database"
  age -d -i "$key" "$folder/$file" > "$work/dump" || stop "$file cannot be opened with this key"
  # The same as in the guide for a real restore, and it ends at the first error.
  docker exec -i "$box" pg_restore --exit-on-error -U postgres -d "$database" < "$work/dump" || stop "$database cannot be restored completely"
  rm "$work/dump"
done

# As the app, not as the superuser: rights and row-level security are part of what must come back.
[ "$(ask ctrack -c "set role ctrack_app; select count(*) from app.entries" | tail -n 1)" = 0 ] || stop "without signing in, the app sees entries: row-level security did not come back"
person=$(ask ctrack -c "select created_by from app.entries group by 1 order by count(*) desc limit 1")
if [ -n "$person" ]; then
  seen=$(ask ctrack -c "set role ctrack_app; select set_config('app.user_id', '$person', false); select count(*) from app.entries" | tail -n 1)
  [ "$seen" -gt 0 ] || stop "the person with the most entries sees none of them"
fi
ask ctrack_admin -c "select 1" > /dev/null

echo "Comparing the documents"
age -d -i "$key" "$folder/$files" | tar -t | sed -n 's#^\(\./\)\{0,1\}[0-9a-f]\{2\}/\([0-9a-f]\{32\}\)$#\2#p' | sort > "$work/there" || stop "$files cannot be opened"
ask ctrack -c "select distinct replace(storage_key::text, '-', '') from app.document_versions where store = 'disk'" | sed '/^$/d' | sort > "$work/known"
missing=$(comm -13 "$work/there" "$work/known" | wc -l)
[ "$missing" = 0 ] || stop "$missing documents that the database knows are not in the backup"

# A file that is there is not yet a document that can be read: each one is opened to the end, with the key from this backup.
if [ -s "$work/known" ]; then
  echo "Opening every document"
  [ -f "$folder/$files_key" ] || stop "$files_key is missing. Without it nobody can open the documents, unless you still have the CTRACK_FILES_KEY of that server"
  mkdir "$work/files"; age -d -i "$key" "$folder/$files" | tar -x -C "$work/files" || stop "$files cannot be unpacked"
  # The program in the image is not root, and the folder is only yours.
  chmod 755 "$work"; chmod -R a+rX "$work/files"
  { age -d -i "$key" "$folder/$files_key" | tr -d '\r\n'; echo
    ask ctrack -F ' ' -c "select replace(storage_key::text, '-', ''), encode(wrapped_key, 'hex'), bytes from app.document_versions where store = 'disk'"; } \
    | docker run --rm -i --network none -v "$work/files:/files:ro" "${TALERINO_IMAGE:-ghcr.io/talerino/talerino-server:latest}" migrator check-files /files \
    || stop "the documents cannot all be opened with the key in this backup"
fi

# Passwords, second factors and the secrets of sign-in methods open only with the server's own keys.
needed=$(ask ctrack -c "select exists (select 1 from app.local_accounts) or exists (select 1 from app.sign_in_methods where has_secret)")
if [ "$needed" = t ]; then
  [ -f "$folder/$signin" ] || stop "$signin is missing. Without it nobody can sign in with a password, unless you still have the .env of that server"
  keys=$(age -d -i "$key" "$folder/$signin") || stop "$signin cannot be opened with this key"
  for name in CTRACK_SIGNIN_KEY CTRACK_PASSWORD_KEY; do grep -q "^$name=." <<< "$keys" || stop "$name is not in $signin"; done
  unset keys
fi

ask ctrack -F ' ' -c "select 'People: ' || (select count(*) from app.users) || ', accounts: ' || (select count(*) from app.accounts) || ', entries: ' || (select count(*) from app.entries)
  || ', newest from ' || coalesce((select to_char(max(created_at), 'YYYY-MM-DD HH24:MI') from app.entries), 'never') || ' UTC, documents: ' || (select count(*) from app.document_versions)
  || ', last database update: ' || (select max(name collate \"C\") from public.schema_migrations)"
echo "GOOD: this backup can be restored. The newest entry should be from the day before it was made."
