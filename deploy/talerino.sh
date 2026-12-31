#!/bin/sh
# The start of every container of the server's image: which part of Talerino this one runs, and what that part is told.
case "${1:-}" in
  api) program=Ctrack.Api ;;
  worker) program=Ctrack.Worker ;;
  admin) program=Ctrack.Admin ;;
  docker-gate) program=Ctrack.DockerGate ;;
  migrator) program=Ctrack.Migrator ;;
  prepare) program=Ctrack.Migrator ;;
  "")
    echo "Talerino is a few containers that work together, so this image isn't started by itself."
    echo "How to install it: https://github.com/talerino/talerino-server/blob/main/docs/easy-install.md"
    exit 0 ;;
  *) echo "There is no part \"$1\". Known: api, worker, admin, docker-gate, migrator, prepare." >&2; exit 64 ;;
esac
part=$1; shift
if [ "$part" = prepare ]; then part=migrator; set -- prepare "$@"; fi
# The passwords and keys of this container, from the volume that only it gets ("prepare"). What the stack file sets counts first.
if [ -r "${TALERINO_KEYS:-/run/talerino}/env" ]; then
  while IFS= read -r line; do
    name=${line%%=*}
    eval "set_already=\${$name:-}"
    [ -n "$set_already" ] || export "$line"
  done < "${TALERINO_KEYS:-/run/talerino}/env"
  unset line name set_already
fi
# Each part finds its own settings and pages beside its program.
cd "${TALERINO_APP:-/app}/$part" && exec dotnet "$program.dll" "$@"
