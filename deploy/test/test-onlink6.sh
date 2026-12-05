#!/usr/bin/env bash
# The worker IPv6 reject rule (issue #264): ruleset out, old table removed. Runs `nft -c` when nft exists.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
out="$(sh "$here/../proxmox/install/squirrel-onlink6.sh" --print)"
echo "$out"
grep -q 'meta skuid { "squirrel-worker"[^}]*} oifname != "lo" meta nfproto ipv6 reject' <<<"$out" || { echo "FAIL: IPv6 reject rule"; exit 1; }
grep -q '^delete table inet squirrel_onlink$' <<<"$out" || { echo "FAIL: old table not removed"; exit 1; }
if command -v nft >/dev/null; then sudo=""; [ "$(id -u)" = 0 ] || sudo=sudo; $sudo nft -c -f - <<<"$out"; echo "nft -c ok"; else echo "nft not installed: syntax check skipped"; fi
echo "PASS"
