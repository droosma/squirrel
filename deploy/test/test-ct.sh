#!/usr/bin/env bash
# Shell test for ct/squirrel.sh: select_template (pveam and dpkg stubbed) and the Ubuntu-only checks. No Docker, no Proxmox.
# Usage: deploy/test/test-ct.sh
# shellcheck disable=SC2329,SC2317,SC2034
set -u
cd "$(dirname "$0")/../.." || exit 1
script=deploy/proxmox/ct/squirrel.sh
fail=0
ok() { echo "ok   $1"; }
bad() { echo "FAIL $1"; fail=1; }

eval "$(sed -n '/^select_template() {/,/^}/p' "$script")"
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

out="$(var_os=alpine bash "$script" --dry-run --version v0.0.0 2>&1)"; rc=$?
if [ "$rc" = 1 ] && grep -q 'var_os must be ubuntu (D87)' <<<"$out"; then ok "5 var_os alpine refused"; else bad "5 var_os alpine refused ($rc)"; fi

out="$(SQUIRREL_HOSTNAME=s.example SQUIRREL_NGINX_IP=10.0.0.1 var_backup=no bash "$script" --dry-run --version v0.0.0 </dev/null 2>&1)"; rc=$?
if [ "$rc" = 0 ] && grep -q -- '--ostype ubuntu' <<<"$out" && grep -q 'nesting=0' <<<"$out" && grep -q 'getent.*hosts' <<<"$out" && ! grep -qi 'apk\|alpine' <<<"$out"; then ok "6 dry run"; else bad "6 dry run ($rc)"; fi

exit "$fail"
