#!/usr/bin/env bash
# Publish (or update) the GitHub release for the modinfo.json version, with the tested zip as its only .zip asset.
# Usage: tools/release.sh <mod_zip>     (needs GH_TOKEN, GITHUB_REPOSITORY, GITHUB_SHA; run from the repo root)
# If triggered by a published release, the tag must match modinfo.json.
set -euo pipefail

ZIP="$1"
VER=$(jq -r .version modinfo.json)
NAME=$(jq -r .name modinfo.json)
TAG="v$VER"

if [ "${GITHUB_EVENT_NAME:-}" = "release" ] && [ "${GITHUB_REF_NAME}" != "$TAG" ]; then
  echo "::error::Release tag ${GITHUB_REF_NAME} does not match modinfo.json version ($TAG)"; exit 1
fi

python3 tools/release_notes.py "$VER" > release-notes.md
echo "----- release notes -----"; cat release-notes.md

if gh release view "$TAG" -R "$GITHUB_REPOSITORY" >/dev/null 2>&1; then
  echo "Release $TAG exists: replacing its zip and notes"
  # exactly one .zip asset: drop any other zips
  gh release view "$TAG" -R "$GITHUB_REPOSITORY" --json assets -q '.assets[].name' | grep '\.zip$' | while read -r a; do
    [ "$a" = "$(basename "$ZIP")" ] || gh release delete-asset "$TAG" "$a" -R "$GITHUB_REPOSITORY" -y
  done
  gh release upload "$TAG" "$ZIP" --clobber -R "$GITHUB_REPOSITORY"
  gh release edit "$TAG" -R "$GITHUB_REPOSITORY" --title "$NAME $VER" --notes-file release-notes.md \
    --draft=false --prerelease=false --latest
else
  gh release create "$TAG" "$ZIP" -R "$GITHUB_REPOSITORY" --target "$GITHUB_SHA" \
    --title "$NAME $VER" --notes-file release-notes.md --latest
fi
echo "Published $TAG: https://github.com/$GITHUB_REPOSITORY/releases/tag/$TAG"
