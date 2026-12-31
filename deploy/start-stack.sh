#!/usr/bin/env bash
# Starts the version that is in .env. Called by the release in /opt/ctrack. Plugins that run get the new version too; the others are put there
# stopped, so that the admin console can install them (docs/plugins.md). "up" alone would leave running plugins on the old version.
# Whatever Docker can't answer ends this with an error: a plugin that silently stayed stopped would look like a good release.
set -euo pipefail
cd "$(dirname "$0")"
plugins() { local names; names=$("$@") || { echo "Docker didn't answer: $*" >&2; return 1; }; sed -n '/^plugin-/p' <<< "$names"; }
# ghcr.io now and then refuses somebody without an account in the middle of a download, and gives it out a moment later.
for try in 1 2 3 4; do
  if docker compose --profile plugins pull; then break; fi
  [ "$try" -lt 4 ] || { echo "The images can't be fetched." >&2; exit 1; }
  echo "Trying again"; sleep "${CTRACK_RETRY_SECONDS:-10}"
done
# Servers from up to build 120 have the bank plugin's key in a file. It is taken into the volume that only this plugin gets; the file stays.
if [ -s secrets/plugin-bank.key ]; then docker compose run --rm --no-deps -T prepare import-plugin-key bank < secrets/plugin-bank.key; fi
running=$(plugins docker compose --profile plugins ps --services --status running)
docker compose up -d --remove-orphans
known=$(plugins docker compose --profile plugins config --services)
if [ -n "$known" ]; then
  mapfile -t all <<< "$known"
  docker compose --profile plugins up -d --no-start --no-deps "${all[@]}"
  # A plugin that this version doesn't have any more is gone with the orphans.
  for one in $running; do
    if grep -qx "$one" <<< "$known"; then docker compose --profile plugins start "$one"; fi
  done
fi
# The web app of builds up to 119, which Caddy gave out from here. It is in the server's image now.
if [ -d web ] && [ ! -L web ] && ! grep -q '\./web:/srv' docker-compose.yml; then rm -rf ./web ./web.build; fi
# On a computer that runs other things too, what is unused is not ours to delete (install.sh).
[ -n "${CTRACK_KEEP_IMAGES:-}" ] || docker image prune -f
