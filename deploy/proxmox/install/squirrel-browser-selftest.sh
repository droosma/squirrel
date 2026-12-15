#!/usr/bin/env bash
# Measures the browser on this guest (DESIGN.md D96). Run as root: squirrel-browser-selftest.
# It renders one public page the way the worker does: squirrel-worker runs agent-browser as squirrel-browser through doas.
# Prints the page title, the agent-browser and Chrome versions and the peak RSS of all squirrel-browser processes.
# Fails when a squirrel-browser process is left after `close`. Test hook: SELFTEST_URL.
# Not covered here: the loopback address-check proxy (D75) is .NET code (PublicAddressProxy) and has its own tests.
# shellcheck disable=SC2329,SC2317,SC2016 # cleanup runs from a trap; the su -c script must expand in the inner shell
set -euo pipefail
export PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin

AB=/usr/local/lib/squirrel/browser/agent-browser
CHROME=/usr/local/lib/squirrel/browser/chrome
EXCHANGE=/var/lib/squirrel-exchange
URL="${SELFTEST_URL:-https://example.com/}"
SESSION="selftest-$$"

die() { echo "error: $*" >&2; exit 1; }
[ "$(id -u)" = 0 ] || die "run as root"
[ -x "$AB" ] || die "$AB is missing: run squirrel.sh browser"
id squirrel-browser >/dev/null 2>&1 || die "user squirrel-browser is missing"

# The worker runs the browser as the browser user, in a folder of the exchange folder (group squirrel-media), as in production.
work="$(mktemp -d -p "$EXCHANGE")"
chown squirrel-worker "$work"
chmod 0770 "$work"
peak_file="$work/peak"
echo 0 > "$peak_file"
cleanup() { doas_kill; rm -rf "$work"; }
doas_kill() { su -s /bin/sh squirrel-worker -c 'doas -u squirrel-browser /bin/kill -KILL -1' >/dev/null 2>&1 || true; }
trap cleanup EXIT

# agent-browser <args> as the worker does it.
ab() { su -s /bin/sh squirrel-worker -c 'cd "$1"; shift; exec doas -u squirrel-browser "$@"' -- sh "$work" "$AB" --session "$SESSION" "$@"; }
rss_kb() { ps -u squirrel-browser -o rss= 2>/dev/null | awk '{ s += $1 } END { print s + 0 }'; }

echo "agent-browser: $("$AB" --version)"
echo "chrome:        $(su -s /bin/sh squirrel-worker -c "doas -u squirrel-browser $CHROME --version" | head -n 1)"

# Sample the memory of the browser user while the page renders.
(
    while :; do
        kb="$(rss_kb)"
        if [ "$kb" -gt "$(cat "$peak_file")" ]; then echo "$kb" > "$peak_file"; fi
        sleep 0.2
    done
) &
sampler=$!
trap 'kill "$sampler" 2>/dev/null || true; cleanup' EXIT

ab open "$URL" >/dev/null || die "agent-browser could not open $URL"
title="$(ab get title)" || die "agent-browser could not read the title"
final="$(ab get url)" || die "agent-browser could not read the URL"
kb="$(rss_kb)"; if [ "$kb" -gt "$(cat "$peak_file")" ]; then echo "$kb" > "$peak_file"; fi
ab close >/dev/null 2>&1 || true
kill "$sampler" 2>/dev/null || true

[ -n "$title" ] || die "the page has no title"
echo "page:          $final"
echo "title:         $title"
echo "peak RSS:      $(( $(cat "$peak_file") / 1024 )) MiB (all squirrel-browser processes)"

# After close nothing of the browser user may run (the driver also kills them, so a leak would stay hidden in production).
for _ in $(seq 1 10); do
    if ! pgrep -u squirrel-browser >/dev/null; then echo "left over:     none"; exit 0; fi
    sleep 1
done
ps -u squirrel-browser -o pid,args | head -n 10 >&2
die "squirrel-browser processes are left after close"
