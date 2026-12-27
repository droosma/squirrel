#!/usr/bin/env bash
# Shell test for wait_healthy in squirrel.sh (squirrel-install.sh calls it through "squirrel.sh wait-healthy"): only a worker beat from the restart on passes the gate.
# Usage: deploy/test/test-health-gate.sh
# Stubs and the port are used by the function loaded with eval.
# shellcheck disable=SC2329,SC2317,SC2034
set -u
cd "$(dirname "$0")/../proxmox/install" || exit 1
fail=0
body='{"status":"healthy","checks":{"worker":"healthy"},"worker":{"lastBeatAt":"@BEAT@","ageSeconds":5}}'

# shellcheck disable=SC2043 # one script today; the loop keeps the body unchanged
for script in squirrel.sh; do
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

# The root check, lock, log, job wait and backup of cmd_update (test-install.sh tests them).
stub_update_guards() {
    stub_dir="$1"
    UPDATE_LOCK="$stub_dir/lock" UPDATE_LOG="$stub_dir/update.log"
    id() { echo 0; }
    cmd_wait_quiet() { :; }
    cmd_backup() { BACKUP_FILE="$stub_dir/backup"; }
}

# cmd_update with stubs: a failed restart goes through the gate, and the tools of the new release are installed.
update_case() { # name, gate result (0|1), expected current release
    local t gate="$2"
    t="$(mktemp -d)"
    mkdir -p "$t/new/deploy/proxmox/install" "$t/root/releases/1.0.0" "$t/lib"
    echo 2.0.0 > "$t/new/VERSION"
    : > "$t/new/efbundle"
    # The new release's own script: its tool list has one more file.
    cat > "$t/new/deploy/proxmox/install/squirrel.sh" <<EOF
#!/bin/sh
case "\$1" in tools) touch "$t/lib/extra.sh" ;; esac
EOF
    tar -czf "$t/rel.tgz" -C "$t/new" .
    ln -s releases/1.0.0 "$t/root/current"
    (
        eval "$(sed '$d' squirrel.sh)"
        set +u
        ROOT="$t/root" LIB_DIR="$t/lib" OPT_FROM="$t/rel.tgz" OPT_TAG="" OPT_TO="" OPT_SKIP=1
        load_env() { :; }; get_release() { TARBALL="$t/rel.tgz" RELEASE_VERSION=2.0.0; }
        stub_update_guards "$t"
        chown() { :; }; install_tools() { cp "$1/deploy/proxmox/install/squirrel.sh" "$LIB_DIR/squirrel.sh"; }; migrate() { :; }; ensure_utf8_database() { :; }; grant_app_role() { :; }; prune_releases() { :; }
        systemctl() { return 1; }
        sleep() { :; }
        wait_healthy() { return "$gate"; }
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

# A failed update switches back and runs the tools hook of the old release: its init scripts replace the new ones.
switch_back_case() {
    local t; t="$(mktemp -d)"
    mkdir -p "$t/root/releases/1.0.0/deploy/proxmox/install" "$t/root/releases/2.0.0/deploy/proxmox/install" "$t/lib"
    for v in 1.0.0 2.0.0; do
        # shellcheck disable=SC2016 # the $1 belongs to the generated script
        printf '#!/bin/sh\ncase "$1" in tools) echo %s > "%s/initd" ;; esac\n' "$v" "$t/lib" > "$t/root/releases/$v/deploy/proxmox/install/squirrel.sh"
    done
    echo 2.0.0 > "$t/root/releases/2.0.0/VERSION"; : > "$t/root/releases/2.0.0/efbundle"
    tar -czf "$t/rel.tgz" -C "$t/root/releases/2.0.0" .
    rm -rf "$t/root/releases/2.0.0"
    ln -s releases/1.0.0 "$t/root/current"
    (
        eval "$(sed '$d' squirrel.sh)"
        set +u
        ROOT="$t/root" LIB_DIR="$t/lib" OPT_FROM="$t/rel.tgz" OPT_TAG="" OPT_TO="" OPT_SKIP=1
        load_env() { :; }; get_release() { TARBALL="$t/rel.tgz" RELEASE_VERSION=2.0.0; }
        stub_update_guards "$t"
        chown() { :; }; migrate() { :; }; ensure_utf8_database() { :; }; grant_app_role() { :; }; systemctl() { return 0; }; sleep() { :; }
        # Both release scripts write the init script of their own version through the tools hook.
        install_tools() { cp "$1/deploy/proxmox/install/squirrel.sh" "$LIB_DIR/squirrel.sh"; bash "$LIB_DIR/squirrel.sh" tools "$1"; }
        wait_healthy() { [ "$(cat "$t/lib/initd")" = 1.0.0 ]; }
        cmd_update --from "$t/rel.tgz" --skip-provenance
    ) >"$t/out" 2>&1
    if [ "$(cat "$t/lib/initd")" != 1.0.0 ] || [ "$(basename "$(readlink "$t/root/current")")" != 1.0.0 ]; then
        echo "FAIL switch back: old tools not restored"; sed 's/^/     /' "$t/out"; fail=1; return
    fi
    echo "ok   switch back: tools of the old release restored"
    rm -rf "$t"
}
switch_back_case

# #926: systemctl stop sends SIGTERM to every process of the unit, also to those that the EXIT trap starts.
stopped_update_case() {
    local t; t="$(mktemp -d)"
    mkdir -p "$t/new" "$t/root/releases/1.0.0" "$t/bin"
    echo 1.0.0 > "$t/root/releases/1.0.0/VERSION"
    echo 2.0.0 > "$t/new/VERSION"
    tar -czf "$t/rel.tgz" -C "$t/new" .
    ln -s releases/1.0.0 "$t/root/current"
    # After the stop, the jq that writes the state gets the signal too.
    printf '#!/bin/sh\n[ ! -e "%s/stopped" ] || kill -TERM $$\nexec "%s" "$@"\n' "$t" "$(command -v jq)" > "$t/bin/jq"
    chmod 0755 "$t/bin/jq"
    { (
        eval "$(sed '$d' squirrel.sh)"
        set +u
        PATH="$t/bin:$PATH"
        ROOT="$t/root" UPDATE_STATE="$t/state.json" OPT_FROM="$t/rel.tgz" OPT_TAG="" OPT_TO="" OPT_SKIP=1
        load_env() { :; }; get_release() { TARBALL="$t/rel.tgz" RELEASE_VERSION=2.0.0; }
        stub_update_guards "$t"
        cmd_wait_quiet() { touch "$t/stopped"; kill -TERM "$BASHPID"; }
        cmd_update --from "$t/rel.tgz" --skip-provenance
    ) >"$t/out" 2>&1; } 2>/dev/null
    if [ "$(jq -r '"\(.state) \(.from) \(.to)"' "$t/state.json")" != "failed 1.0.0 2.0.0" ]; then
        echo "FAIL update: a stopped update ends as failed"; sed 's/^/     /' "$t/out" "$t/state.json"; fail=1; return
    fi
    echo "ok   update: a stopped update ends as failed"
    rm -rf "$t"
}
stopped_update_case

# os-upgrade: a failing postgresql restart starts web and worker again, then fails.
os_upgrade_case() {
    local t out; t="$(mktemp -d)"
    out="$(
        eval "$(sed '$d' squirrel.sh)"
        set +u
        dpkg-query() { date +%N; }; apt_get() { :; }
        ensure_runtime() { :; }; sleep() { :; }; wait_healthy() { :; }; refresh_collations() { :; }
        systemctl() { echo "systemctl $*" >> "$t/calls"; [ "$*" != "restart postgresql" ]; }
        cmd_os_upgrade 2>&1
    )"; local got=$?
    if [ "$got" != 0 ] && grep -q 'systemctl restart squirrel-web squirrel-worker' "$t/calls"; then
        echo "ok   os-upgrade: services restarted after a failed postgresql restart"
    else echo "FAIL os-upgrade: exit $got"; printf '%s\n' "$out" | sed 's/^/     /'; cat "$t/calls"; fail=1; fi
    rm -rf "$t"
}
os_upgrade_case

# D83: an older guest gets lane knowledge and the owner; a custom lane value and an existing owner stay.
knowledge_env_case() { # name, lanes line, owner line (or empty), expected lanes line, expected owner line
    local t; t="$(mktemp -d)"
    printf "Auth__AllowedUsers='github:42,github:43'\n" > "$t/web"
    printf '%s\n' "$2" > "$t/worker"
    [ -z "$3" ] || printf '%s\n' "$3" >> "$t/worker"
    (eval "$(sed '$d' squirrel.sh)"; set +u; ensure_knowledge_env "$t/worker" "$t/web"; ensure_knowledge_env "$t/worker" "$t/web")
    if [ "$(grep ^Worker__Lanes "$t/worker")" = "$4" ] && [ "$(grep -c ^Knowledge__Owner "$t/worker")" = 1 ] && [ "$(grep ^Knowledge__Owner "$t/worker")" = "$5" ]; then
        echo "ok   knowledge env: $1"
    else echo "FAIL knowledge env: $1"; sed 's/^/     /' "$t/worker"; fail=1; fi
    rm -rf "$t"
}
knowledge_env_case "old lanes and no owner" "Worker__Lanes='default,media'" "" "Worker__Lanes='default,media,knowledge'" "Knowledge__Owner='github:42'"
knowledge_env_case "custom lanes and an owner stay" "Worker__Lanes='default'" "Knowledge__Owner='github:7'" "Worker__Lanes='default'" "Knowledge__Owner='github:7'"
exit $fail
