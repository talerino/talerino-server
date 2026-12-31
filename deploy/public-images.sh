#!/usr/bin/env bash
# Whether everybody can fetch the images of the newest release: without an account, for Intel/AMD and for ARM.
# Usage: public-images.sh ghcr.io/talerino [version]
set -euo pipefail
from=$1 version=${2:-latest}
here=$(cd "$(dirname "$0")" && pwd)
# Signed in nowhere, whoever runs this.
DOCKER_CONFIG=$(mktemp -d); export DOCKER_CONFIG; trap 'rm -rf "${DOCKER_CONFIG:?}"' EXIT
images="ctrack-setup $(grep -oE '/(talerino-server|ctrack-[a-z-]+):' "$here/docker-compose.yml" | tr -d '/:' | sort -u)"
# Plugins have their own numbers, and are always ours.
plugins=$(grep -oE 'ghcr\.io/talerino/talerino-plugin-[a-z0-9]+:[0-9]+' "$here/docker-compose.yml" | sort -u)
bad=0
for image in $images $plugins; do
  case "$image" in */*) at=$image ;; *) at="$from/$image:$version" ;; esac
  # A public one is refused too now and then, for a moment. A private one always is.
  for try in 1 2 3 4; do
    if list=$(docker manifest inspect "$at" 2>&1); then break; fi
    if [ "$try" = 4 ]; then
      echo "::error::$image can't be fetched without an account: ${list##*$'\n'}"
      echo "If it is private: Packages > $image > Package settings > Change visibility (docs/deployment.md)"; bad=1; continue 2
    fi
    sleep 15
  done
  for processor in amd64 arm64; do
    grep -q "\"architecture\": \"$processor\"" <<< "$list" || { echo "::error::$image has no version for $processor"; bad=1; }
  done
  echo "$image: looked at"
done
[ $bad = 0 ] && echo "Everybody can fetch all of them."
exit $bad
