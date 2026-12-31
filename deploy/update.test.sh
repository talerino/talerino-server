#!/usr/bin/env bash
# From the newest version that people can get to this one, as they do it: with the install.sh they already have, and with data in it.
# Needs docker, the internet, and this version's images tagged "ci" on this computer.
set -euo pipefail
cd "$(dirname "$0")"; here=$PWD
work=$(mktemp -d); at="$work/talerino"
end() { [ ! -f "$at/docker-compose.yml" ] || (cd "$at" && docker compose --profile plugins down -v > /dev/null 2>&1) || true; rm -rf "$work"; }
trap 'code=$?; [ $code = 0 ] || (cd "$at" 2> /dev/null && docker compose ps -a && docker compose logs --tail 40 api migrator caddy) || true; end; exit $code' EXIT
fail() { echo "FAILED: $*"; exit 1; }

echo "== what is published"
box=$(docker create ghcr.io/talerino/ctrack-setup:latest none); docker cp -q "$box:/setup" "$work/published"; docker rm "$box" > /dev/null
echo "build $(cat "$work/published/version")"
# Again when ghcr.io refuses a download in the middle, as a person would.
for try in 1 2 3 4 5; do
  if TALERINO_ADDRESS=localhost TALERINO_EMAIL=ana@example.com TALERINO_NAME="Ana Demo" bash "$work/published/install.sh" "$at" < /dev/null | tee "$work/out"; then break; fi
  [ "$try" -lt 5 ] || fail "the published version can't be installed"; sleep 20
done
token=$(grep -oE 'https://localhost/welcome#[A-Za-z0-9_-]+' "$work/out" | head -n 1); token=${token#*#}; [ -n "$token" ] || fail "no link"
jar="$work/jar"
send() { curl -kfsS -b "$jar" -c "$jar" -H 'X-Ctrack-Csrf: 1' -H 'Content-Type: application/json' -d "$2" "https://localhost$1"; }
for _ in $(seq 1 15); do curl -kfsS --retry 10 --retry-all-errors https://localhost/auth/methods | grep -q '"password":null' || break; sleep 1; done
send /auth/local/link/accept "{\"token\":\"$token\",\"name\":\"Ana Demo\",\"password\":\"green-Kettle-41-window\"}" > /dev/null
send /api/accounts '{"name":"From before","currency":"EUR"}' > /dev/null
cp "$at/.env" "$work/before"; bank=$(cat "$at/secrets/plugin-bank.key" 2> /dev/null || true)

echo "== to this version, with the script from before"
mkdir "$work/bin"; printf '#!/bin/sh\nfor a in "$@"; do [ "$a" != pull ] || exit 0; done\nexec %s "$@"\n' "$(command -v docker)" > "$work/bin/docker"; chmod +x "$work/bin/docker"
update() { PATH="$work/bin:$PATH" TALERINO_VERSION=ci bash "$1" "$at" < /dev/null; }
works() {
  curl -kfsS --retry 10 --retry-all-errors --retry-delay 2 https://localhost/ | grep -q '/assets/' || fail "no page"
  curl -kfsS -b "$jar" https://localhost/api/accounts | grep -q "From before" || fail "the data is gone, or nobody is signed in"
  (cd "$at" && docker compose exec -T api sh -c 'test -s /app/web/index.html') || fail "not this version"
  [ ! -d "$at/web" ] || fail "the old web app is still there"
  [ -z "$bank" ] || [ "$(cd "$at" && docker run --rm -v ctrack_keys-plugin-bank:/k:ro --entrypoint cat ghcr.io/talerino/talerino-server:ci /k/plugin_bank_key)" = "$bank" ] || fail "the bank plugin got another key"
  diff <(sed '/^CTRACK_VERSION=/d' "$work/before") <(sed '/^CTRACK_VERSION=/d' "$at/.env") > /dev/null || fail "the settings changed"
}
update "$at/install.sh"; works
cmp "$here/install.sh" "$at/install.sh" || fail "the script was not updated"

in_updates() { docker run --rm -v ctrack_updates:/u:ro --entrypoint ls ghcr.io/talerino/talerino-server:ci /u; }
if [ -n "$(in_updates)" ]; then
  echo "== back to the copy from before the update"
  send /api/accounts '{"name":"From after","currency":"EUR"}' > /dev/null
  undo() { (cd "$at" && docker compose run --rm --no-deps -T backup undo-update <<< "$1"); }
  if undo yes > "$work/out" 2>&1; then fail "undone while people work with it"; fi; grep -q "still uses the database" "$work/out" || fail "it doesn't say why"
  (cd "$at" && docker compose stop caddy api worker admin backup > /dev/null 2>&1)
  if undo no > /dev/null 2>&1; then fail "undone without a yes"; fi
  undo yes || fail "undo-update"
  (cd "$at" && docker compose up -d > /dev/null 2>&1); works
  if curl -kfsS -b "$jar" https://localhost/api/accounts | grep -q "From after"; then fail "not the database from before"; fi
  # Updated again just now, so there is one more.
  [ "$(in_updates | grep -c '^before-.*\.dump$')" = 2 ] || fail "the copies: $(in_updates)"
  (cd "$at" && docker compose exec -T postgres psql -U postgres -Atc "select count(*) from pg_database where datname like 'ctrack_replaced_%'" | grep -qx 1) || fail "the replaced database is gone"
else echo "The published version has the same database already: no copy to try."; fi

echo "== and once more, with the new one"
update "$at/install.sh"; works
[ ! -e "$at/unpack-web.sh" ] || fail "something of before is left"
echo "All good."
