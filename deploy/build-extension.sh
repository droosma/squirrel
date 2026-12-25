#!/usr/bin/env bash
# Builds the browser extension zip for a release (DESIGN.md D56). release.yml uses this script.
# Usage: deploy/build-extension.sh <version>
# Output: dist/squirrel-extension-<version>.zip and dist/squirrel-extension-<version>.zip.sha256
# The zip holds the files that the browser loads: manifest.json, the pages, lib/ (with lib/shared) and icons/.
# It does not hold e2e/, tests/, tools/, node_modules/, package.json or README.md.
# The build writes the version into manifest.json (the committed version does not count):
#   a release version (1 to 4 numbers, for example 0.1.0)  -> "version": "<version>"
#   another version (a manual build, 0.0.0-dev.12.abc1234)  -> "version": its leading numbers, "version_name": "<version>"
# Needs node, jq and zip.
set -euo pipefail

version="${1:?usage: build-extension.sh <version>}"
case "$version" in *[!A-Za-z0-9._+-]*) echo "error: version '$version' has characters other than A-Z a-z 0-9 . _ + -" >&2; exit 1 ;; esac
numbers='^[0-9]+(\.[0-9]+){0,3}$'
if [[ "$version" =~ $numbers ]]; then
    manifest_version="$version" version_name=""
else
    manifest_version="${version%%[!0-9.]*}" version_name="$version"
    manifest_version="${manifest_version%.}"
    [[ "$manifest_version" =~ $numbers ]] || { echo "error: version '$version' does not start with a number such as 0.1.0" >&2; exit 1; }
fi

cd "$(dirname "$0")/.."
name="squirrel-extension-$version"
stage="dist/$name"
rm -rf "$stage" "dist/$name.zip" "dist/$name.zip.sha256"
mkdir -p "$stage"
node extension/tools/copy-shared.mjs
cp -R extension/. "$stage/"
rm -rf "$stage/e2e" "$stage/tests" "$stage/tools" "$stage/node_modules" "$stage/package.json" "$stage/package-lock.json" "$stage/README.md"
jq --arg v "$manifest_version" --arg n "$version_name" \
    '.version = $v | if $n == "" then del(.version_name) else .version_name = $n end' \
    extension/manifest.json > "$stage/manifest.json"
jq -e '.key | length > 0' "$stage/manifest.json" >/dev/null || { echo "error: manifest.json has no key (the stable extension id)" >&2; exit 1; }
test -f "$stage/lib/shared/tags.js" || { echo "error: lib/shared is missing" >&2; exit 1; }

(cd "$stage" && zip -q -r -X "../$name.zip" .)
printf '%s  %s\n' "$(sha256sum < "dist/$name.zip" | cut -d ' ' -f 1)" "$name.zip" > "dist/$name.zip.sha256"
rm -rf "$stage"
echo "dist/$name.zip"
