#!/usr/bin/env bash
# Builds the self-hosted release tarball (DESIGN.md D30, D32, D34). CI (release.yml) and deploy/test use this script.
# Usage: deploy/build-release.sh <version> [rid]   (rid default linux-musl-x64)
# Output: dist/squirrel-<version>-<rid>.tar.gz and dist/squirrel-<version>-<rid>.tar.gz.sha256
# Tarball layout: VERSION, app/ (web host, framework-dependent, PWA in app/wwwroot), worker/ (pipeline worker, framework-dependent),
# efbundle (migration bundle), whisper/ (static whisper.cpp CLI and the pinned model checksum, D73), deploy/proxmox/.
set -euo pipefail

version="${1:?usage: build-release.sh <version> [rid]}"
rid="${2:-linux-musl-x64}"
case "$version" in *[!A-Za-z0-9._+-]*) echo "error: version '$version' has characters other than A-Z a-z 0-9 . _ + -" >&2; exit 1 ;; esac

cd "$(dirname "$0")/.."
name="squirrel-$version-$rid"
stage="dist/$name"
rm -rf "$stage" "dist/$name.tar.gz" "dist/$name.tar.gz.sha256"
mkdir -p "$stage"

dotnet publish src/Squirrel.Api.Web -c Release -r "$rid" --self-contained false -o "$stage/app" -p:DebugType=none
dotnet publish src/Squirrel.Worker -c Release -r "$rid" --self-contained false -o "$stage/worker" -p:DebugType=none
dotnet tool restore
dotnet ef migrations bundle --project src/Squirrel.Adapters --configuration Release --target-runtime "$rid" --output "$stage/efbundle" --force
bash deploy/build-whisper.sh "$stage/whisper" "$rid"
mkdir -p "$stage/deploy"
cp -R deploy/proxmox "$stage/deploy/"
printf '%s\n' "$version" > "$stage/VERSION"

tar -C "$stage" --owner=0 --group=0 --mode='u+rwX,go+rX,go-w' -czf "dist/$name.tar.gz" VERSION app worker efbundle whisper deploy
# Text-mode line ("<hash>  <name>"), so BusyBox sha256sum -c accepts it.
printf '%s  %s\n' "$(sha256sum < "dist/$name.tar.gz" | cut -d ' ' -f 1)" "$name.tar.gz" > "dist/$name.tar.gz.sha256"
rm -rf "$stage"
echo "dist/$name.tar.gz"
