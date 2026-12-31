#!/usr/bin/env bash
# publish.sh, docker-hub.sh and stack-file.sh, with stand-ins for gh and docker: who gets what, and when it is refused.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd); t=$(mktemp -d); trap 'rm -r "${t:?}"' EXIT; cd "$t"
fail() { echo "FAILED: $1" >&2; cat log said 2> /dev/null >&2; exit 1; }
mkdir bin
# RELEASES: "server-126:true" is a pre-release, ":false" a stable one.
cat > bin/gh <<'X'
#!/usr/bin/env bash
echo "gh $*" >> "$LOG"
case "$1 $2" in
  "api --paginate") for r in $RELEASES; do [ "${r#*:}" = true ] || echo "${r%:*}"; done ;;
  "release view") for r in $RELEASES; do if [ "${r%:*}" = "$3" ]; then echo "${r#*:}"; exit 0; fi; done; exit 1 ;;
  "release create") for a in "$@"; do case "$a" in */docker-compose.yml) cp "$a" "$OUT/created.yml" ;; esac; done ;;
esac
X
printf '#!/usr/bin/env bash\necho "docker $*" >> "$LOG"; [ "$1" != login ] || cat > /dev/null\n' > bin/docker
chmod +x bin/*; export PATH="$t/bin:$PATH" LOG="$t/log" OUT="$t" GITHUB_REPOSITORY=talerino/talerino-server GITHUB_REPOSITORY_OWNER=Talerino
run() { : > log; env RELEASES="$1" bash "$here/publish.sh" "${@:2}" > said 2>&1; }

old="ocr-agent-116:false server-119:false server-121:true"
run "$old" next 126 || fail "a new pre-release"
grep -q "release create server-126 .*--prerelease --latest=false .*--notes-start-tag server-119" log || fail "not a pre-release, or compared with the wrong one"
[ "$(grep -c 'talerino-server:${CTRACK_VERSION:-126}' created.yml)" = 7 ] || fail "the stack file doesn't name its version"
run "$old server-126:true" next 126 && grep -q "release upload server-126" log || fail "again"
run "$old server-126:false" next 126 && ! grep -Eq "upload|create" log || fail "a stable one was changed"
run "$old server-126:true" check 126 || fail "it can become stable"
if run "$old" check 126; then fail "one that isn't there"; fi
if run "$old server-126:false server-125:true" check 125; then fail "an older one than people have"; fi
if run "$old server-126:false" check 119; then fail "back to an older one"; fi
run "$old server-126:false" check 126 || fail "a run that is repeated"
if run "$old" check "126; rm -rf x"; then fail "not a number"; fi
run "$old server-126:true" stable 126 && grep -Fxq "gh release edit server-126 -R talerino/talerino-server --prerelease=false --latest" log || fail "stable"

: > log; env -u DOCKERHUB_TOKEN bash "$here/docker-hub.sh" 126 next > said || fail "without a token"; [ ! -s log ] || fail "asked Docker Hub without a token"
DOCKERHUB_TOKEN=very-secret bash "$here/docker-hub.sh" 126 latest > said || fail "Docker Hub"
grep -Fxq "docker buildx imagetools create -t docker.io/talerino/talerino-server:126 -t docker.io/talerino/talerino-server:latest ghcr.io/talerino/talerino-server:126" log || fail "the wrong image"
if grep -q very-secret log said; then fail "the token can be seen"; fi
echo ok
