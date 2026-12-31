#!/usr/bin/env bash
# The installation as docs/easy-install.md has it: docker-compose.yml, a file .env with an address, and nothing else. Then what must never
# happen: new keys for old data. With images tagged "ci" on this computer.
set -euo pipefail
cd "$(dirname "$0")"; here=$PWD; work=$(mktemp -d); cd "$work"
end() { docker compose --profile plugins down -v > /dev/null 2>&1 || true; rm -rf "$work"; }
trap 'code=$?; [ $code = 0 ] || { docker compose ps -a; docker compose logs --tail 40 prepare postgres migrator api caddy; } || true; end; exit $code' EXIT
fail() { echo "FAILED: $*"; exit 1; }
up() { docker compose up -d --quiet-pull --pull missing "$@"; }
get() { curl -kfsS --retry 40 --retry-all-errors --retry-delay 2 "$@"; }
keys() { docker compose run --rm --no-deps -T prepare show-keys < /dev/null 2> /dev/null; }

echo "== two files"
cp "$here/docker-compose.yml" .; printf 'CTRACK_DOMAIN=localhost\nCTRACK_VERSION=ci\n' > .env
up; [ "$(ls -A | sort | paste -sd ' ')" = ".env docker-compose.yml" ] || fail "something else was put beside them: $(ls -A)"
get https://localhost/ | grep -q '/assets/' || fail "no page"
link=$(docker compose run --rm -T migrator invite ana@example.com "Ana Demo" < /dev/null | grep -oE 'https://localhost/welcome#[A-Za-z0-9_-]+'); token=${link#*#}
jar="$work/../jar.$$"; send() { curl -kfsS -b "$jar" -c "$jar" -H 'X-Ctrack-Csrf: 1' -H 'Content-Type: application/json' -d "$2" "https://localhost$1"; }
for _ in $(seq 1 15); do get https://localhost/auth/methods | grep -q '"password":null' || break; sleep 1; done
send /auth/local/link/accept "{\"token\":\"$token\",\"name\":\"Ana Demo\",\"password\":\"green-Kettle-41-window\"}" > /dev/null || fail "the first person can't come in"
works() { get -b "$jar" https://localhost/api/accounts > /dev/null || fail "$1"; }; works "not signed in"

echo "== nobody sees a password who doesn't need it"
kept=$(keys); [ "$(wc -l <<< "$kept")" = 11 ] || fail "not all keys are kept"
for box in $(docker compose --profile plugins ps -aq); do
  seen=$(docker inspect "$box"); while IFS= read -r line; do ! grep -Fq -- "${line#*=}" <<< "$seen" || fail "docker inspect shows ${line%%=*}"; done <<< "$kept"
done
for one in api worker; do
  ! docker compose exec -T "$one" sh -c 'cat /run/talerino/env' | grep -Fq -e "$(sed -n 's/^POSTGRES_PASSWORD=//p' <<< "$kept")" -e ctrack_owner -e ctrack_admin || fail "$one has a password that isn't its own"
  docker compose exec -T "$one" sh -c '! touch /run/talerino/x 2> /dev/null' || fail "$one can write its keys"
done

echo "== starting again changes nothing"
up; docker compose restart > /dev/null 2>&1; works "after a restart"
[ "$(keys)" = "$kept" ] || fail "the keys changed"
docker compose down > /dev/null 2>&1; up; works "after down and up"

echo "== damaged keys are said, not replaced"
docker compose down > /dev/null 2>&1
at() { docker run --rm -v ctrack_keys:/k busybox sh -c "$1"; }
at 'cp -p /k/keys.env /k/whole; sed -i "/^CTRACK_FILES_KEY=/d" /k/keys.env'
if up > "$work/out" 2>&1; then fail "started with a new key for old documents"; fi
docker compose logs prepare | grep -q "not all here: CTRACK_FILES_KEY" || fail "it doesn't say which"
docker compose down > /dev/null 2>&1; at 'mv /k/whole /k/keys.env'; up; works "with the whole file again"

echo "== lost keys are said, not replaced"
docker compose down > /dev/null 2>&1; docker volume rm ctrack_keys > /dev/null
if up > "$work/out" 2>&1; then fail "started with new keys for old data"; fi
docker compose logs prepare | grep -q "There is a database already" || fail "it doesn't say why"
echo "== and what the person has kept brings them back"
sed 's/^PLUGIN_BANK_KEY=.*//' <<< "$kept" >> .env; up; works "with the keys from the password manager"
sed -i '3,$d' .env; up --force-recreate; works "without them in .env again"
rm -f "$jar"; echo "All good."
