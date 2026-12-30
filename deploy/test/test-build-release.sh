#!/usr/bin/env bash
# Tests the OneDrive client id of deploy/build-release.sh (#1020). Needs jq. Stubs stand in for dotnet and the whisper
# build, in a copy of the files that the script reads, so it needs no SDK and writes nothing into this repository.
set -euo pipefail
cd "$(dirname "$0")/../.."
repo="$PWD"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
fail() { echo "FAIL: $*" >&2; exit 1; }

mkdir -p "$work/repo/deploy/proxmox" "$work/repo/src/Squirrel.Api.Web" "$work/repo/src/Squirrel.Worker" "$work/bin"
cp deploy/build-release.sh "$work/repo/deploy/"
cp CHANGELOG.md "$work/repo/"
cp src/Squirrel.Api.Web/appsettings.json "$work/repo/src/Squirrel.Api.Web/"
cp src/Squirrel.Worker/appsettings.json "$work/repo/src/Squirrel.Worker/"
# shellcheck disable=SC2016 # the stub expands it, not this script
echo 'mkdir -p "$1"' > "$work/repo/deploy/build-whisper.sh"
cat > "$work/bin/dotnet" <<'STUB'
#!/usr/bin/env bash
project="$2" out="" bundle=""
while [ $# -gt 1 ]; do
    case "$1" in -o) out="$2" ;; --output) bundle="$2" ;; esac
    shift
done
if [ -n "$out" ]; then mkdir -p "$out" && cp "$project/appsettings.json" "$out/"; fi
if [ -n "$bundle" ]; then touch "$bundle"; fi
STUB
chmod +x "$work/bin/dotnet"

version=0.0.0-test
tgz="$work/repo/dist/squirrel-$version-linux-x64.tar.gz"
build() { ONEDRIVE_CLIENT_ID="$1" PATH="$work/bin:$PATH" bash "$work/repo/deploy/build-release.sh" "$version" linux-x64 2>&1; }
settings() { tar -xzOf "$tgz" "$1/appsettings.json"; }
source_of() {
    case "$1" in
        app) echo "$repo/src/Squirrel.Api.Web/appsettings.json" ;;
        worker) echo "$repo/src/Squirrel.Worker/appsettings.json" ;;
    esac
}

build "" >/dev/null || fail "a build without a client id failed"
for part in app worker; do
    cmp -s <(settings "$part") "$(source_of "$part")" || fail "without a client id the settings of $part differ from the source"
    echo "ok: without a client id the settings of $part are those of the source"
done
cmp -s <(tar -xzOf "$tgz" CHANGELOG.md) "$repo/CHANGELOG.md" || fail "the tarball has no CHANGELOG.md"
echo "ok: the tarball has CHANGELOG.md, from which the app shows what is new"

client_id=01234567-89ab-cdef-0123-456789ABCDEF
build "$client_id" >/dev/null || fail "a build with a client id failed"
for part in app worker; do
    [ "$(settings "$part" | jq -r .OneDrive.ClientId)" = "$client_id" ] || fail "the settings of $part have no client id"
    [ "$(settings "$part" | jq -S 'del(.OneDrive)')" = "$(jq -S . "$(source_of "$part")")" ] || fail "the settings of $part lost a value"
    echo "ok: with a client id the settings of $part have it"
done

rm -rf "$work/repo/dist"
for wrong in not-a-guid "${client_id}0" " $client_id"; do
    out="$(build "$wrong")" && fail "the client id '$wrong' was accepted"
    [ "$out" = "error: ONEDRIVE_CLIENT_ID is not a GUID" ] || fail "no client id error: $out"
    [ ! -e "$tgz" ] || fail "a refused client id left a tarball"
done
echo "ok: a variable that is not a GUID stops the release"

# shellcheck disable=SC2016 # the text of the workflow, not a variable
grep -qF 'ONEDRIVE_CLIENT_ID: ${{ vars.ONEDRIVE_CLIENT_ID }}' .github/workflows/release.yml \
    || fail "release.yml does not give the repository variable to the build"
echo "ok: release.yml gives the repository variable to the build"
echo PASS
