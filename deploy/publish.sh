#!/usr/bin/env bash
# The release's page on GitHub (docs/versions.md). Used by release.yml and publish.yml; needs gh with GH_TOKEN.
#   publish.sh next <build>     a pre-release with the two files of an installation
#   publish.sh check <build>    stops unless it is a pre-release, newer than what everybody has
#   publish.sh stable <build>   the same release becomes the one that everybody gets
set -euo pipefail
what=${1:-} build=${2:-}; here=$(cd "$(dirname "$0")" && pwd)
[[ "$build" =~ ^[1-9][0-9]{2,5}$ ]] || { echo "::error::Not a build number: $build"; exit 2; }
tag="server-$build"
stable() { gh api --paginate "repos/$GITHUB_REPOSITORY/releases?per_page=100" --jq '.[] | select(.draft or .prerelease | not) | .tag_name' | sed -n 's/^server-\([1-9][0-9]*\)$/\1/p' | sort -n | tail -n 1; }

case "$what" in
  next)
    files=$(mktemp -d); trap 'rm -rf "${files:?}"' EXIT
    bash "$here/stack-file.sh" "$build" > "$files/docker-compose.yml"
    cp "$here/.env.example" "$files/env.example"
    (cd "$files" && sha256sum docker-compose.yml env.example > SHA256SUMS)
    cat > "$files/notes" <<END
**Install:** [two files and one command](https://github.com/$GITHUB_REPOSITORY/blob/$tag/docs/easy-install.md). **Update:** download \`docker-compose.yml\` below in the place of yours, then \`docker compose up -d\`. The database is copied on your server before it changes.

What is new for people is in the [changelog](https://github.com/$GITHUB_REPOSITORY/blob/$tag/docs/CHANGELOG.md). Images: \`ghcr.io/${GITHUB_REPOSITORY_OWNER,,}/talerino-server:$build\`.
END
    if gh release view "$tag" -R "$GITHUB_REPOSITORY" > /dev/null 2>&1; then
      # A run that is repeated. One that everybody has already stays as it is.
      [ "$(gh release view "$tag" -R "$GITHUB_REPOSITORY" --json isPrerelease --jq .isPrerelease)" = true ] || { echo "$tag is stable already"; exit 0; }
      gh release upload "$tag" -R "$GITHUB_REPOSITORY" --clobber "$files/docker-compose.yml" "$files/env.example" "$files/SHA256SUMS"
    else
      from=$(stable)
      gh release create "$tag" -R "$GITHUB_REPOSITORY" --verify-tag --prerelease --latest=false --title "Talerino, build $build" --notes-file "$files/notes" \
        --generate-notes ${from:+--notes-start-tag "server-$from"} "$files/docker-compose.yml" "$files/env.example" "$files/SHA256SUMS"
    fi ;;
  check)
    pre=$(gh release view "$tag" -R "$GITHUB_REPOSITORY" --json isPrerelease --jq .isPrerelease 2> /dev/null) || { echo "::error::There is no release $tag. Run \"release\" first."; exit 1; }
    now=$(stable)
    if [ "$pre" != true ] && [ "$now" != "$build" ]; then echo "::error::$tag was stable before; everybody has build $now. An older one is not given to people again: their databases are newer."; exit 1; fi
    if [ "${now:-0}" -gt "$build" ]; then echo "::error::Everybody has build $now, which is newer than $build."; exit 1; fi
    echo "Build $build can take the place of ${now:-nothing}." ;;
  stable) gh release edit "$tag" -R "$GITHUB_REPOSITORY" --prerelease=false --latest ;;
  *) sed -n '3,5p' "$0"; exit 2 ;;
esac
