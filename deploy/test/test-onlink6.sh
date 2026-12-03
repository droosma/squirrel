#!/usr/bin/env bash
# The on-link IPv6 rule generator (issue #110): sample `ip -6 route` output in, ruleset out. Runs `nft -c` when nft exists.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
gen="$here/../proxmox/install/squirrel-onlink6.sh"
out="$(printf '%s\n' \
  '2001:db8:1:2::/64 dev eth0 proto kernel metric 256 expires 86390sec pref medium' \
  '2001:db8:1:2::/64 dev eth0 proto ra metric 1024 expires 1790sec' \
  'fd12:3456::/64 dev eth0 proto kernel metric 256' \
  'fe80::/64 dev eth0 proto kernel metric 256' \
  'default via fe80::1 dev eth0 proto ra metric 1024' | sh "$gen" --print)"
echo "$out"
grep -q 'meta skuid "squirrel-worker" ip6 daddr { 2001:db8:1:2::/64 } reject' <<<"$out" || { echo "FAIL: global prefix rule"; exit 1; }
! grep -q 'fd12\|fe80' <<<"$out" || { echo "FAIL: ULA or link-local listed"; exit 1; }
none="$(printf 'fe80::/64 dev eth0 proto kernel\n' | sh "$gen" --print)"
! grep -q reject <<<"$none" || { echo "FAIL: rule without a prefix"; exit 1; }
if command -v nft >/dev/null; then sudo=""; [ "$(id -u)" = 0 ] || sudo=sudo; $sudo nft -c -f - <<<"$out"; echo "nft -c ok"; else echo "nft not installed: syntax check skipped"; fi
echo "PASS"
