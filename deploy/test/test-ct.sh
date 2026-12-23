#!/usr/bin/env bash
# Shell test for ct/squirrel.sh: select_template (pveam, pvesm, curl and dpkg stubbed), the Ubuntu-only checks and the release file
# of build-ct.sh. No Docker, no Proxmox.
# Usage: deploy/test/test-ct.sh
# shellcheck disable=SC2329,SC2317,SC2034
set -u
cd "$(dirname "$0")/../.." || exit 1
script=deploy/proxmox/ct/squirrel.sh
fail=0
ok() { echo "ok   $1"; }
bad() { echo "FAIL $1"; fail=1; }

eval "$(sed -n '/^select_template() {/,/^}/p' "$script")"
eval "$(sed -n '/^canonical_template() {/,/^}/p' "$script")"
eval "$(sed -n '/^pve() {/,/^}/p' "$script")"
msg() { :; }
die() { echo "error: $*" >&2; exit 1; }
DRY_RUN=0 var_version=24.04 var_template_storage=local
LIST=""
AVAILABLE="system ubuntu-24.04-standard_24.04-1_amd64.tar.zst
system ubuntu-24.04-standard_24.04-2_amd64.tar.zst
system ubuntu-24.04-standard_24.04-2_arm64.tar.zst
system ubuntu-22.04-standard_22.04-1_amd64.tar.zst"
ARCH=amd64
dpkg() { echo "$ARCH"; }
pveam() {
    case "$1" in
        list) echo "$LIST" ;;
        update) ;;
        available) echo "$AVAILABLE" ;;
        download) echo "download $2 $3" >> "$CALLS" ;;
    esac
}
CALLS="$(mktemp)"
trap 'rm -f "$CALLS"' EXIT
LIST="local:vztmpl/ubuntu-24.04-standard_24.04-2_amd64.tar.zst  120MB"
: > "$CALLS"; select_template
if [ "$TEMPLATE" = ubuntu-24.04-standard_24.04-2_amd64.tar.zst ] && [ ! -s "$CALLS" ]; then ok "1 on storage"; else bad "1 on storage"; fi
LIST=""
: > "$CALLS"; select_template
if [ "$TEMPLATE" = ubuntu-24.04-standard_24.04-2_amd64.tar.zst ] && [ "$(cat "$CALLS")" = "download local ubuntu-24.04-standard_24.04-2_amd64.tar.zst" ]; then ok "2 download newest"; else bad "2 download newest"; fi
ARCH=arm64
: > "$CALLS"; select_template
if [ "$TEMPLATE" = ubuntu-24.04-standard_24.04-2_arm64.tar.zst ]; then ok "3 arm64"; else bad "3 arm64"; fi
ARCH=amd64 AVAILABLE="system ubuntu-22.04-standard_22.04-1_amd64.tar.zst
system alpine-3.23-default_20250101_amd64.tar.xz"
out="$(select_template 2>&1)"; rc=$?
if [ "$rc" = 1 ] && grep -q 'no Ubuntu 24.04 template' <<<"$out"; then ok "4 no 24.04"; else bad "4 no 24.04 ($rc: $out)"; fi

# arm64: pveam lists amd64 only, so the template comes from Canonical's image (a small fake one here).
TMP="$(mktemp -d)"
trap 'rm -rf "$CALLS" "$TMP"' EXIT
mkdir -p "$TMP/root/dev" "$TMP/root/etc" "$TMP/site" "$TMP/work"
touch "$TMP/root/dev/console" "$TMP/root/dev/null" "$TMP/root/etc/os-release"
IMAGE=ubuntu-24.04-server-cloudimg-arm64-root.tar.xz
tar -C "$TMP/root" -cJf "$TMP/site/$IMAGE" dev etc
(cd "$TMP/site" && sha256sum --binary "$IMAGE" > SHA256SUMS)
curl() { # curl -fsSL -o <file> <url>
    echo "curl $4" >> "$CALLS"
    cp "$TMP/site/${4##*/}" "$3"
}
pvesm() { echo "$TMP/cache/${2##*/}"; }
WORK="$TMP/work" ARCH=arm64 AVAILABLE="system ubuntu-24.04-standard_24.04-2_amd64.tar.zst"
made=ubuntu-24.04-standard_24.04-canonical_arm64.tar.zst
: > "$CALLS"; select_template
content="$(zstd -dc "$TMP/cache/$made" | tar -t)"
if [ "$TEMPLATE" = "$made" ] && grep -qx etc/os-release <<<"$content" && ! grep -q '^dev/.' <<<"$content" \
    && grep -q "^curl https://cloud-images.ubuntu.com/releases/24.04/release/$IMAGE$" "$CALLS" && ! grep -q '^download' "$CALLS"; then
    ok "5 arm64 from Canonical"
else
    bad "5 arm64 from Canonical ($TEMPLATE: $content)"
fi
rm -rf "$TMP/cache"
echo "0000000000000000000000000000000000000000000000000000000000000000 *$IMAGE" > "$TMP/site/SHA256SUMS"
out="$(select_template 2>&1)"; rc=$?
if [ "$rc" = 1 ] && grep -q 'does not match' <<<"$out" && [ ! -e "$TMP/cache/$made" ]; then ok "6 wrong checksum refused"; else bad "6 wrong checksum ($rc: $out)"; fi
unset -f curl

out="$(var_os=alpine bash "$script" --dry-run --version v0.0.0 2>&1)"; rc=$?
if [ "$rc" = 1 ] && grep -q 'var_os must be ubuntu (D87)' <<<"$out"; then ok "7 var_os alpine refused"; else bad "7 var_os alpine refused ($rc)"; fi

out="$(SQUIRREL_HOSTNAME=s.example SQUIRREL_NGINX_IP=10.0.0.1 var_backup=no bash "$script" --dry-run --version v0.0.0 </dev/null 2>&1)"; rc=$?
if [ "$rc" = 0 ] && grep -q -- '--ostype ubuntu' <<<"$out" && grep -q 'nesting=0' <<<"$out" && grep -q 'getent.*hosts' <<<"$out" && ! grep -qi 'apk\|alpine' <<<"$out"; then ok "8 dry run"; else bad "8 dry run ($rc)"; fi

# The release file (build-ct.sh), built in a copy of the tree so the test does not write to dist/.
rel="$TMP/release"
mkdir -p "$rel/deploy/proxmox/ct" "$rel/bin"
cp deploy/build-ct.sh "$rel/deploy/"
cp "$script" "$rel/deploy/proxmox/ct/"
out="$(bash "$rel/deploy/build-ct.sh" 9.9.9 2>&1)"; rc=$?
if [ "$rc" = 0 ] && grep -qx 'RELEASE_TAG="v9.9.9"' "$rel/dist/squirrel-lxc.sh" && bash -n "$rel/dist/squirrel-lxc.sh" \
    && (cd "$rel/dist" && sha256sum --check --status squirrel-lxc.sh.sha256); then ok "9 release file"; else bad "9 release file ($rc: $out)"; fi

# Run it as the one-line install does (bash -c, no file next to it), with curl stubbed for the two install scripts.
# shellcheck disable=SC2016 # $3 expands in the stub
printf '#!/bin/sh\ntouch "$3"\n' > "$rel/bin/curl"
chmod +x "$rel/bin/curl"
release_dry() {
    PATH="$rel/bin:$PATH" SQUIRREL_HOSTNAME=s.example SQUIRREL_NGINX_IP=10.0.0.1 var_backup=no \
        bash -c "$(cat "$rel/dist/squirrel-lxc.sh")" _ --dry-run "$@" </dev/null 2>&1
}
out="$(release_dry)"; rc=$?
if [ "$rc" = 0 ] && grep -q 'install scripts of v9\.9\.9' <<<"$out" && grep -q -- '--version v9\.9\.9' <<<"$out"; then ok "10 stamped tag"; else bad "10 stamped tag ($rc: $out)"; fi
out="$(release_dry --version v1.2.3)"; rc=$?
if [ "$rc" = 0 ] && grep -q -- '--version v1\.2\.3' <<<"$out" && ! grep -q 'v9\.9\.9' <<<"$out"; then ok "11 --version wins"; else bad "11 --version wins ($rc: $out)"; fi
out="$(release_dry --update 100)"; rc=$?
if [ "$rc" = 0 ] && ! grep -q 'v9\.9\.9' <<<"$out"; then ok "12 update installs the latest"; else bad "12 update installs the latest ($rc: $out)"; fi

out="$(bash "$script" --dry-run </dev/null 2>&1)"; rc=$?
if [ "$rc" = 1 ] && grep -q 'give --version' <<<"$out"; then ok "13 no tag"; else bad "13 no tag ($rc: $out)"; fi

sed -i '/^RELEASE_TAG=/d' "$rel/deploy/proxmox/ct/squirrel.sh"
out="$(bash "$rel/deploy/build-ct.sh" 9.9.9 2>&1)"; rc=$?
if [ "$rc" = 1 ] && grep -q 'has no line RELEASE_TAG' <<<"$out"; then ok "14 no stamp line"; else bad "14 no stamp line ($rc: $out)"; fi

exit "$fail"
