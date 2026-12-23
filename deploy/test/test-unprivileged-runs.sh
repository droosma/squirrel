#!/usr/bin/env bash
# Shell test: downloaded binaries run as squirrel-worker, never as root (SEC-12-04).
# Usage: deploy/test/test-unprivileged-runs.sh
# shellcheck disable=SC2329,SC2317,SC2034,SC2016
set -u
cd "$(dirname "$0")/../proxmox/install" || exit 1
fail=0
check() { if eval "$2"; then echo "ok   $1"; else echo "FAIL $1"; fail=1; fi; }
die() { echo "$*" >&2; exit 1; }

for script in squirrel-ytdlp-update.sh squirrel-media-selftest.sh; do
    eval "$(sed -n '/^as_worker() {/,/^}/p' "$script")"
    su() { echo "su argv: $*"; }
    id() { if [ "${1:-}" = -u ]; then echo 0; else return 0; fi; }
    out="$(as_worker /tmp/yt-dlp --version)"
    check "$script: root runs the binary through su squirrel-worker" 'grep -q "su argv: -s /bin/sh squirrel-worker -c exec \"\$@\" -- sh /tmp/yt-dlp --version" <<<"$out"'
    id() { if [ "${1:-}" = -u ]; then echo 0; else return 1; fi; }
    check "$script: root without the squirrel-worker user stops" '! (as_worker /bin/true) 2>/dev/null'
    id() { if [ "${1:-}" = -u ]; then echo 1000; fi; }
    check "$script: a non-root caller runs the command directly" '[ "$(as_worker echo hi)" = hi ]'
    unset -f id su
done
check "the smoke test of the new binary goes through as_worker" 'grep -q "as_worker \"\$work/\$asset\" --version" squirrel-ytdlp-update.sh'
check "yt-dlp, ffmpeg and whisper go through as_worker in the selftest" '[ "$(grep -c "as_worker" squirrel-media-selftest.sh)" -ge 7 ]'

# The selftest reads the peak RAM of whisper-cli, not of its older su wrapper.
eval "$(grep '^whisper_pid() ' squirrel-media-selftest.sh)"
fake="/nonexistent-$$/whisper-cli" audio="/nonexistent-$$/audio.wav"
bash -c 'sleep 5; :' su -c 'exec "$@"' -- sh "$fake" -f "$audio" >/dev/null 2>&1 &
wrapper=$!
(exec -a "$fake" bash -c 'sleep 5; :' -f "/var/other.wav") >/dev/null 2>&1 &
other=$!
(exec -a "$fake" bash -c 'sleep 5; :' -f "$audio" -nt) >/dev/null 2>&1 &
whisper=$!
sleep 1
check "the selftest measures whisper-cli, not the su wrapper or another transcription" '[ "$(whisper_pid "$fake" "$audio")" = "$whisper" ]'
pkill -P "$wrapper,$other,$whisper"
kill "$wrapper" "$other" "$whisper" 2>/dev/null
exit $fail
