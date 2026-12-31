#!/usr/bin/env bash
# Puts together what install.sh fetches: the stack files of one version, for setup.Dockerfile.
# Usage: make-setup.sh <tag of the images> <new folder>
set -euo pipefail
version=$1 out=$2
[[ "$version" =~ ^[0-9a-z]+$ ]] || { echo "Not a tag: $version" >&2; exit 1; }
mkdir "$out"; out=$(realpath "$out"); cd "$(dirname "$0")"
mkdir "$out/postgres"
cp docker-compose.yml Caddyfile .env.example backup.sh ensure-settings.sh start-stack.sh install.sh "$out/"
cp postgres/init-roles.sh "$out/postgres/"
bash stack-file.sh "$version" > "$out/docker-compose.yml"
# The install.sh of builds up to 119, which people have on their computers, insists on these two. The web app is in the server's image now.
printf '#!/bin/sh\n# Nothing to do any more. The next update removes this file.\n' > "$out/unpack-web.sh"
: > "$out/web.tgz"
echo "$version" > "$out/version"
