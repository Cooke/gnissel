#!/usr/bin/env bash
# Usage: shipped-dependencies-changed.sh <latest released version>
# Prints "true" if the packages built from the working tree have other dependencies than the published ones,
# otherwise "false". Fails if the dependencies changed but the shipped code did too: such a release needs a
# version and a changelog section chosen by a human. Progress goes to stderr.
set -euo pipefail

latest="${1:?usage: $0 <latest released version>}"
cd "$(dirname "$0")/../.."
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# "id version" for each dependency, except those between our own packages
dependencies() {
  { grep -oE '<dependency [^>]*>' || true; } \
    | sed -E 's/.* id="([^"]*)".* version="([^"]*)".*/\1 \2/' \
    | { grep -v '^Cooke\.Gnissel' || true; } | sort
}

dotnet build src/Cooke.Gnissel.SourceGeneration/Cooke.Gnissel.SourceGeneration.csproj -c Release >&2

changed=false
for package in Cooke.Gnissel Cooke.Gnissel.Npgsql; do
  dotnet pack "src/$package/$package.csproj" -c Release -o "$work" -p:GnisselVersion="$latest" >&2
  id="${package,,}"
  curl -fsSL --retry 3 "https://api.nuget.org/v3-flatcontainer/$id/$latest/$id.nuspec" > "$work/published.nuspec"
  unzip -p "$work/$package.$latest.nupkg" "$package.nuspec" > "$work/built.nuspec"
  dependencies < "$work/published.nuspec" > "$work/published.txt"
  dependencies < "$work/built.nuspec" > "$work/built.txt"
  if ! diff -u --label "$package $latest" --label "$package main" "$work/published.txt" "$work/built.txt" >&2; then
    changed=true
  fi
done

if [ "$changed" = true ] && ! git diff --quiet "v$latest" HEAD -- \
  src/Cooke.Gnissel src/Cooke.Gnissel.Npgsql src/Cooke.Gnissel.SourceGeneration; then
  echo "::error::Dependencies changed since v$latest, but so did the shipped code. Set GnisselVersion and the changelog to release both." >&2
  exit 1
fi
echo "$changed"
