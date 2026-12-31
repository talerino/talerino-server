#!/usr/bin/env bash
# The stack file of one release, as people download it: it names its version, so the file and the images always fit.
# Usage: stack-file.sh <build number>
set -euo pipefail
version=$1; [[ "$version" =~ ^[0-9a-z]+$ ]] || { echo "Not a tag: $version" >&2; exit 1; }
file="$(cd "$(dirname "$0")" && pwd)/docker-compose.yml"
sed "s/\${CTRACK_VERSION:-latest}/\${CTRACK_VERSION:-$version}/" "$file"
! grep 'talerino-server:' "$file" | grep -qvF ':${CTRACK_VERSION:-latest}' || { echo "An image without a version" >&2; exit 1; }
