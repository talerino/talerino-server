#!/usr/bin/env bash
# Puts a build that is at ghcr.io on Docker Hub too, as it is, for every processor. Without a token there is nothing to do.
# Usage: docker-hub.sh <build> <next|latest>     DOCKERHUB_TOKEN: a token of the account that may read and write. Needs docker buildx.
set -euo pipefail
build=$1 name=$2
[[ "$build" =~ ^[1-9][0-9]{2,5}$ && "$name" =~ ^(next|latest)$ ]] || { echo "::error::docker-hub.sh $build $name"; exit 2; }
if [ -z "${DOCKERHUB_TOKEN:-}" ]; then echo "::notice::The secret DOCKERHUB_TOKEN is not set, so nothing was put on Docker Hub."; exit 0; fi
account=${DOCKERHUB_ACCOUNT:-talerino}
docker login -u "$account" --password-stdin <<< "$DOCKERHUB_TOKEN"
docker buildx imagetools create -t "docker.io/$account/talerino-server:$build" -t "docker.io/$account/talerino-server:$name" "ghcr.io/${GITHUB_REPOSITORY_OWNER,,}/talerino-server:$build"
