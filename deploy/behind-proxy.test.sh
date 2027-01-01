#!/usr/bin/env bash
# Talerino behind a real Nginx, with behind-proxy.yml as docs/behind-proxy.md has it: once with the stack file and image of this tree ("ci"),
# once with those that people have now. Passwords must be limited by who somebody is, never by what they say they are.
set -euo pipefail
cd "$(dirname "$0")"; here=$PWD; work=$(mktemp -d); cd "$work"
end() { docker rm -f front inside > /dev/null 2>&1 || true; docker compose down -v > /dev/null 2>&1 || true; }
trap 'code=$?; [ $code = 0 ] || { docker compose ps -a; docker compose logs --tail 40 migrator api caddy; docker logs --tail 20 front; } || true; end; rm -rf "$work"; exit $code' EXIT
fail() { echo "FAILED: $*"; exit 1; }
name=budget.example.com
openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj "/CN=$name" -keyout key.pem -out cert.pem 2> /dev/null; chmod 644 key.pem
# The lines of the guide itself, so that they are known to work.
sed -n '/^```nginx$/,/^```$/p' "$here/../docs/behind-proxy.md" | grep -v '^```' > lines
[ -s lines ] || fail "the guide has no lines for Nginx"
site() { printf 'server {\n listen %s ssl;\n ssl_certificate /w/cert.pem;\n ssl_certificate_key /w/key.pem;\n%s\n}\n' "$1" "$(sed -e "s|http://127.0.0.1:8088|$2|" lines)"; }
site 443 http://127.0.0.1:8088 > front.conf; site 8444 http://talerino > inside.conf
ask() { curl -ks -m 20 --resolve "$name:443:127.0.0.1" --resolve "$name:8444:127.0.0.1" "$@"; }
code() { ask -o /dev/null -w '%{http_code}' "$@"; }
# wrong <visitor's address> [what they say they are]: a wrong password, from an address of this computer
wrong() { code --interface "$1" ${2:+-H "X-Forwarded-For: $2"} -H 'X-Ctrack-Csrf: 1' -H 'Content-Type: application/json' -d '{"email":"ana@example.com","password":"not-The-right-1"}' "https://$name/auth/local/sign-in" || true; }

round() {
  printf '%s\n' "CTRACK_DOMAIN=$name" COMPOSE_FILE=docker-compose.yml:behind-proxy.yml PROXY_ADDRESS=private_ranges ${1:+"CTRACK_VERSION=$1"} > .env
  cp "$here/behind-proxy.yml" .
  docker compose up -d --quiet-pull --pull missing
  docker run -d --name front --network host -v "$work:/w:ro" -v "$work/front.conf:/etc/nginx/conf.d/default.conf:ro" nginx:1 > /dev/null
  docker run -d --name inside --network talerino-proxy -p 127.0.0.1:8444:8444 -v "$work:/w:ro" -v "$work/inside.conf:/etc/nginx/conf.d/default.conf:ro" nginx:1 > /dev/null
  for _ in $(seq 1 60); do [ "$(code "https://$name/health")" = 200 ] && break; sleep 2; done
  [ "$(code "https://$name/health")" = 200 ] || fail "no answer through the proxy"
  ask "https://$name/" | grep -q '/assets/' || fail "no page"
  ask "https://$name:8444/" | grep -q '/assets/' || fail "no page through a proxy in the same network of Docker"
  # Talerino itself is on no port but its own, and that one only on this computer.
  [ "$(docker compose port caddy 80)" = 127.0.0.1:8088 ] || fail "the port is open to others"
  ! docker compose ps caddy --format '{{.Ports}}' | grep -qE ':(80|443|8443)->' || fail "it takes the proxy's ports"

  echo "== somebody comes in, and the cookie is one for https"
  link=$(docker compose run --rm -T migrator invite ana@example.com "Ana Demo" < /dev/null | grep -oE "https://$name/welcome#[A-Za-z0-9_-]+") || fail "no link"
  for _ in $(seq 1 15); do ask "https://$name/auth/methods" | grep -q '"password":null' || break; sleep 1; done
  rm -f jar; ask -f -c jar -H 'X-Ctrack-Csrf: 1' -H 'Content-Type: application/json' -d "{\"token\":\"${link#*#}\",\"name\":\"Ana Demo\",\"password\":\"green-Kettle-41-window\"}" "https://$name/auth/local/link/accept" > /dev/null || fail "the first person can't come in"
  [ "$(code -b jar "https://$name/api/accounts")" = 200 ] || fail "not signed in"

  echo "== a document of 20 MB goes through"
  { printf '%%PDF-1.4\n'; head -c 20000000 /dev/urandom; } > big.pdf
  docker compose exec -T postgres psql -q -v ON_ERROR_STOP=1 -U postgres -d ctrack -c "update app.file_settings set accepted_without_backup = true"
  got=$(code -b jar -H 'X-Ctrack-Csrf: 1' -H 'X-File-Name: big.pdf' -H 'Content-Type: application/octet-stream' --data-binary @big.pdf "https://$name/api/documents"); [ "$got" = 201 ] || fail "the document: $got"

  echo "== one person's wrong passwords are theirs, whatever they say"
  # Five are free, then each doubles the pause: after the ninth it is 16 seconds, enough for what follows.
  counted=0; for _ in $(seq 1 60); do if [ "$(wrong 127.0.0.2)" = 429 ]; then sleep 1; else counted=$((counted + 1)); [ "$counted" -lt 9 ] || break; fi; done
  [ "$counted" = 9 ] && [ "$(wrong 127.0.0.2)" = 429 ] || fail "no pause after $counted wrong passwords from one address"
  for fake in 203.0.113.7 "192.168.1.9, 203.0.113.8" 127.0.0.3; do [ "$(wrong 127.0.0.2 "$fake")" = 429 ] || fail "a made-up address ends the pause: $fake"; done
  [ "$(wrong 127.0.0.3)" != 429 ] || fail "somebody else has to wait too: the visitors' addresses are lost"

  echo "== past the proxy there is nothing, and a proxy that forgets the name is told"
  docker run --rm --network talerino-proxy nginx:1 curl -s -m 10 http://talerino/ | grep -q 'header Host' || fail "it doesn't say what is missing"
  sed -i 's/^PROXY_ADDRESS=.*/PROXY_ADDRESS=192.0.2.1/' .env; docker compose up -d 2> /dev/null
  for _ in $(seq 1 15); do [ "$(code "https://$name/health")" = 502 ] && break; sleep 1; done
  [ "$(code "https://$name/health")" = 502 ] || fail "it answers somebody who isn't the proxy"

  echo "== back to being on its own"
  docker rm -f front > /dev/null; sed -i -e '/^COMPOSE_FILE=/d' -e '/^PROXY_ADDRESS=/d' -e 's/^CTRACK_DOMAIN=.*/CTRACK_DOMAIN=localhost/' .env; docker compose up -d 2> /dev/null
  curl -kfsS --retry 30 --retry-all-errors --retry-delay 2 https://localhost/ | grep -q '/assets/' || fail "no page without the proxy"
  end
}

echo "==== this version"; cp "$here/docker-compose.yml" .; round ci
echo "==== the version that people have"
curl -fsSL --retry 5 --retry-all-errors -o docker-compose.yml https://github.com/talerino/talerino-server/releases/latest/download/docker-compose.yml; round
echo "All good."
