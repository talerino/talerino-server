#!/usr/bin/env bash
# Runs tests of this folder as on a computer of their own: a container with its own Docker and its own ports. GitHub's machines have
# something of their own on port 443 (since 2026-12-30), and Talerino needs that port.
# Usage: on-a-clean-computer.sh "<images>" <test.sh>...     The images are taken along from this computer. Needs docker.
set -euo pipefail
images=$1; shift; cd "$(dirname "$0")"
box=$(docker run -d --privileged -e DOCKER_TLS_CERTDIR= -v "$PWD:/deploy:ro" -v "$PWD/../docs:/docs:ro" docker:29-dind)
trap 'docker rm -fv "$box" > /dev/null' EXIT
for _ in $(seq 1 60); do docker exec "$box" docker info > /dev/null 2>&1 && break; sleep 1; done
docker exec "$box" docker info > /dev/null || { docker logs --tail 30 "$box"; exit 1; }
docker exec "$box" apk add -q age bash coreutils curl diffutils findutils grep iproute2 jq openssl python3 sed sudo tar
# shellcheck disable=SC2086 # several names
docker save $images | docker exec -i "$box" docker load
for test in "$@"; do echo "==== $test"; docker exec "$box" bash "/deploy/$test"; done
