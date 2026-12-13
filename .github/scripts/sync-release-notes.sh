#!/usr/bin/env bash
# Sets the notes of each GitHub release to its section of CHANGELOG.md followed by the generated part of its
# current notes ("## What's Changed" / "**Full Changelog**"). Releases without a section are left alone.
# DRY_RUN=1 prints the notes instead of saving them.
set -euo pipefail

changelog="${CHANGELOG:-CHANGELOG.md}"
repo="${GITHUB_REPOSITORY:?set GITHUB_REPOSITORY to owner/name}"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

for tag in $(gh api "repos/$repo/releases?per_page=100" --jq '.[].tag_name'); do
  version="${tag#v}"
  awk -v heading="## $version" '$0 == heading { found = 1; next } found && /^## / { exit } found' "$changelog" \
    | sed -e '/./,$!d' -e :a -e '/^\n*$/{$d;N;ba' -e '}' > "$work/section.md"
  if ! grep -q '[^[:space:]]' "$work/section.md"; then
    echo "$tag: no section in $changelog, unchanged"
    continue
  fi

  gh api "repos/$repo/releases/tags/$tag" --jq '.body // ""' > "$work/current.md"
  awk '/^## What.s Changed/ || /^\*\*Full Changelog\*\*/ { found = 1 } found' "$work/current.md" > "$work/generated.md"
  { cat "$work/section.md"; echo; echo; cat "$work/generated.md"; } > "$work/notes.md"

  if [ "${DRY_RUN:-}" = 1 ]; then
    echo "===== $tag"; cat "$work/notes.md"; continue
  fi
  if diff -q <(tr -d '[:space:]' < "$work/notes.md") <(tr -d '[:space:]' < "$work/current.md") > /dev/null; then
    echo "$tag: up to date"
  else
    id="$(gh api "repos/$repo/releases/tags/$tag" --jq .id)"
    gh api -X PATCH "repos/$repo/releases/$id" -F "body=@$work/notes.md" > /dev/null
    echo "$tag: updated"
  fi
done
