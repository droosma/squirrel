#!/usr/bin/env bash
# Builds the Proxmox host script for a release: ct/squirrel.sh with the release tag written into it. release.yml uses this script.
# Usage: deploy/build-ct.sh <version>   (version without "v", for example 0.1.0)
# Output: dist/squirrel-lxc.sh and dist/squirrel-lxc.sh.sha256
set -euo pipefail

version="${1:?usage: build-ct.sh <version>}"
case "$version" in *[!A-Za-z0-9._+-]*) echo "error: version '$version' has characters other than A-Z a-z 0-9 . _ + -" >&2; exit 1 ;; esac

cd "$(dirname "$0")/.."
source=deploy/proxmox/ct/squirrel.sh
name=squirrel-lxc.sh
grep -q '^RELEASE_TAG=""' "$source" || { echo "error: $source has no line RELEASE_TAG=\"\" to write the tag into" >&2; exit 1; }
mkdir -p dist
sed "s/^RELEASE_TAG=\"\".*/RELEASE_TAG=\"v$version\"/" "$source" > "dist/$name"
printf '%s  %s\n' "$(sha256sum < "dist/$name" | cut -d ' ' -f 1)" "$name" > "dist/$name.sha256"
echo "dist/$name"
