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
    check "beat in the restart second fails" 1 "2026-12-03T10:00:00.250Z"
    check "fresh beat passes" 0 "2026-12-03T10:00:12.000Z"
    curl() { echo '{"status":"healthy","worker":null}'; }
    wait_healthy "2026-12-03T10:00:00" >/dev/null 2>&1 && { echo "FAIL $script: no heartbeat passes"; fail=1; } || echo "ok   $script: no heartbeat fails"
done

# cmd_update with stubs: a failed restart goes through the gate, and the tools of the new release are installed.
update_case() { # name, gate result (0|1), expected current release
    local t gate="$2"
    t="$(mktemp -d)"
    mkdir -p "$t/new/deploy/proxmox/install" "$t/root/releases/1.0.0" "$t/lib"
    echo 2.0.0 > "$t/new/VERSION"
    : > "$t/new/efbundle"
    # The new release's own script: its tool list has one more file.
    printf '#!/bin/sh\ncase "$1" in tools) touch "%s/lib/extra.sh" ;; esac\n' "$t" > "$t/new/deploy/proxmox/install/squirrel.sh"
    tar -czf "$t/rel.tgz" -C "$t/new" .
    ln -s releases/1.0.0 "$t/root/current"
    (
        eval "$(sed '$d' squirrel.sh)"
        set +u
        ROOT="$t/root" LIB_DIR="$t/lib" OPT_FROM="$t/rel.tgz" OPT_TAG="" OPT_TO="" OPT_SKIP=1
        load_env() { :; }; get_release() { TARBALL="$t/rel.tgz" RELEASE_VERSION=2.0.0; }
        chown() { :; }; install_tools() { cp "$1/deploy/proxmox/install/squirrel.sh" "$LIB_DIR/squirrel.sh"; }; migrate() { :; }; grant_app_role() { :; }; prune_releases() { :; }
        rc-service() { return 1; }
        sleep() { :; }
        wait_healthy() { return "$gate"; }
        # shellcheck disable=SC2317
        cmd_update --from "$t/rel.tgz" --skip-provenance
    ) >"$t/out" 2>&1
    got="$(basename "$(readlink "$t/root/current")")"
    [ "$got" = "$3" ] || { echo "FAIL update: $1 (current $got, want $3)"; sed 's/^/     /' "$t/out"; fail=1; return; }
    if [ "$gate" = 1 ] && [ -e "$t/root/previous" ]; then echo "FAIL update: $1 (wrote previous)"; fail=1; return; fi
    if [ "$gate" = 0 ] && [ "$(cat "$t/root/previous")" != 1.0.0 ]; then echo "FAIL update: $1 (previous not 1.0.0)"; fail=1; return; fi
    [ -e "$t/lib/extra.sh" ] || { echo "FAIL update: $1 (tool of the new release missing)"; fail=1; return; }
    echo "ok   update: $1"
    rm -rf "$t"
}
update_case "restart fails, gate fails: switches back, no previous" 1 1.0.0
update_case "restart fails, gate passes: stays on the new release, previous written" 0 2.0.0
exit $fail
