#!/usr/bin/env bash
# Builds the self-hosted release tarball (DESIGN.md D30, D32, D34). CI (release.yml) and deploy/test use this script.
# Usage: [ONEDRIVE_CLIENT_ID=<guid>] deploy/build-release.sh <version> [rid]   (rid default linux-x64)
# ONEDRIVE_CLIENT_ID goes to OneDrive:ClientId in the settings of the web host and the worker. Empty: no OneDrive.
# Output: dist/squirrel-<version>-<rid>.tar.gz and dist/squirrel-<version>-<rid>.tar.gz.sha256
# Tarball layout: VERSION, CHANGELOG.md, app/ (web host, framework-dependent, PWA in app/wwwroot), worker/ (pipeline worker, framework-dependent),
# efbundle (migration bundle), whisper/ (whisper.cpp CLI and the pinned model checksum, D73), deploy/proxmox/.
set -euo pipefail

version="${1:?usage: build-release.sh <version> [rid]}"
rid="${2:-linux-x64}"
case "$version" in *[!A-Za-z0-9._+-]*) echo "error: version '$version' has characters other than A-Z a-z 0-9 . _ + -" >&2; exit 1 ;; esac
onedrive_client_id="${ONEDRIVE_CLIENT_ID:-}"
if [ -n "$onedrive_client_id" ]; then
    [[ "$onedrive_client_id" =~ ^[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$ ]] || { echo "error: ONEDRIVE_CLIENT_ID is not a GUID" >&2; exit 1; }
    command -v jq >/dev/null || { echo "error: ONEDRIVE_CLIENT_ID is set, which needs jq" >&2; exit 1; }
fi

cd "$(dirname "$0")/.."
name="squirrel-$version-$rid"
stage="dist/$name"
rm -rf "$stage" "dist/$name.tar.gz" "dist/$name.tar.gz.sha256"
mkdir -p "$stage"

dotnet publish src/Squirrel.Api.Web -c Release -r "$rid" --self-contained false -o "$stage/app" -p:DebugType=none
dotnet publish src/Squirrel.Worker -c Release -r "$rid" --self-contained false -o "$stage/worker" -p:DebugType=none
if [ -n "$onedrive_client_id" ]; then
    for settings in "$stage/app/appsettings.json" "$stage/worker/appsettings.json"; do
        jq --arg id "$onedrive_client_id" '.OneDrive.ClientId = $id' "$settings" > "$settings.new"
        mv "$settings.new" "$settings"
    done
fi
dotnet tool restore
dotnet ef migrations bundle --project src/Squirrel.Adapters --configuration Release --target-runtime "$rid" --output "$stage/efbundle" --force
bash deploy/build-whisper.sh "$stage/whisper" "$rid"
mkdir -p "$stage/deploy"
cp -R deploy/proxmox "$stage/deploy/"
printf '%s\n' "$version" > "$stage/VERSION"
cp CHANGELOG.md "$stage/"   # the app shows what is new in this release (#1171)

tar -C "$stage" --owner=0 --group=0 --mode='u+rwX,go+rX,go-w' -czf "dist/$name.tar.gz" VERSION CHANGELOG.md app worker efbundle whisper deploy
# Text-mode line ("<hash>  <name>"), so every sha256sum -c accepts it.
printf '%s  %s\n' "$(sha256sum < "dist/$name.tar.gz" | cut -d ' ' -f 1)" "$name.tar.gz" > "dist/$name.tar.gz.sha256"
rm -rf "$stage"
echo "dist/$name.tar.gz"
