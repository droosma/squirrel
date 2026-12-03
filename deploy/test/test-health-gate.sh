#!/usr/bin/env bash
# Shell test for wait_healthy in squirrel.sh and squirrel-install.sh: only a worker beat from the restart on passes the gate.
# Usage: deploy/test/test-health-gate.sh
# Stubs and the port are used by the function loaded with eval.
# shellcheck disable=SC2329,SC2317,SC2034
set -u
cd "$(dirname "$0")/../proxmox/install" || exit 1
fail=0
body='{"status":"healthy","checks":{"worker":"healthy"},"worker":{"lastBeatAt":"@BEAT@","ageSeconds":5}}'

for script in squirrel.sh squirrel-install.sh; do
    # Load only the function; stub curl, sleep and seq so a failing gate returns at once.
    eval "$(sed -n '/^wait_healthy() {/,/^}/p' "$script")"
    SQUIRREL_PORT=8080
    sleep() { :; }
    seq() { echo 1; }
    check() { # name, expected status, lastBeatAt
        beat_at="$3"
        curl() { echo "${body/@BEAT@/$beat_at}"; }
        wait_healthy "2026-12-03T10:00:00" >/dev/null 2>&1
        local got=$?
        if [ "$got" = "$2" ]; then echo "ok   $script: $1"; else echo "FAIL $script: $1 (exit $got, want $2)"; fail=1; fi
    }
    check "old beat (before the restart) fails" 1 "2026-12-03T09:59:30.000Z"
    check "beat at the restart second passes" 0 "2026-12-03T10:00:00.250Z"
    check "fresh beat passes" 0 "2026-12-03T10:00:12.000Z"
    curl() { echo '{"status":"healthy","worker":null}'; }
    wait_healthy "2026-12-03T10:00:00" >/dev/null 2>&1 && { echo "FAIL $script: no heartbeat passes"; fail=1; } || echo "ok   $script: no heartbeat fails"
done
exit $fail
