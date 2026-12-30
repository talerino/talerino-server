#!/bin/sh
# The start of every container of the server's image: which part of Talerino this one runs, and what that part is told.
case "${1:-}" in
  api) program=Ctrack.Api ;;
  worker) program=Ctrack.Worker ;;
  admin) program=Ctrack.Admin ;;
  docker-gate) program=Ctrack.DockerGate ;;
  migrator) program=Ctrack.Migrator ;;
  "")
    echo "Talerino is a few containers that work together, so this image isn't started by itself."
    echo "How to install it: https://github.com/talerino/talerino-server/blob/main/docs/easy-install.md"
    exit 0 ;;
  *) echo "There is no part \"$1\". Known: api, worker, admin, docker-gate, migrator." >&2; exit 64 ;;
esac
part=$1; shift
# Each part finds its own settings and pages beside its program.
cd "${TALERINO_APP:-/app}/$part" && exec dotnet "$program.dll" "$@"
