#!/usr/bin/env bash
# Local emulation of the Proxmox install (S3). Needs Docker and the .NET SDK. Runs in Git Bash or on Linux.
# An Ubuntu 24.04 container with systemd as PID 1 stands in for the LXC (deploy/test/lxc-emulation.Dockerfile).
# Two more containers stand in for nginx (allowed by the firewall) and another LAN host (blocked both ways).
# Usage: deploy/test/test-install.sh                 all parts, one after the other
#        deploy/test/test-install.sh --part <name>   one part
#        deploy/test/test-install.sh --list          the names of the parts
# KEEP=1 keeps the containers for inspection.
# Which part to run for which change (CI runs all of them at the same time, .github/workflows/deploy-tests.yml):
#   install  squirrel-install.sh, its settings, users, services and file rights, the console, media, squirrel-setup,
#            the nginx address, squirrel-status
#   update   squirrel.sh update, rollback, the database conversion, the update request of the app, squirrel-os-upgrade
#   move     squirrel.sh export and import, their requests from the app, ct/squirrel.sh
# A change of deploy/test/install/common.sh, or of what more than one of these uses (the release, the helpers of
# squirrel.sh): run all parts.
# Each part starts from its own server and needs no other part, so parts run in any order and also at the same time.
# Each run has its own container names, image tag, network and subnet, so runs on the same Docker host do not meet.
# The release is built into dist/ and used again while the code is the same (release-cache.sh). SQUIRREL_TEST_REBUILD=1 always builds.
set -euo pipefail
export MSYS_NO_PATHCONV=1   # Git Bash: do not rewrite /paths in docker arguments
cd "$(dirname "$0")/../.."
self=deploy/test/test-install.sh
PARTS=(install update move)

list() {
    echo "install  provenance, install, checks, console, second run, media, first login, nginx address"
    echo "update   update, rollback, broken update, old databases, latest release, update in the container and from the app, nightly update, failure control"
    echo "move     export, import, both through the app, dry run on Proxmox"
}
usage() {
    echo "usage: $self [--part <name> | --list]. The parts:"
    list
}

run_part() {
    PART_NAME="$1"
    # shellcheck source=/dev/null
    . "deploy/test/install/$PART_NAME.sh"
}

run_all() {
    local part checks failed seconds total=0 total_failed=0 broken=()
    (
        # shellcheck source=SCRIPTDIR/install/common.sh
        . deploy/test/install/common.sh
        prepare_release
    )
    export SQUIRREL_TEST_REBUILD=0
    counts="$(mktemp)"
    trap 'rm -f "$counts"' EXIT
    trap 'exit 130' INT
    trap 'exit 143' TERM HUP
    for part in "${PARTS[@]}"; do
        SQUIRREL_TEST_COUNTS="$counts" bash "$self" --part "$part" || broken+=("$part")
    done
    echo
    while read -r part checks failed seconds; do
        echo "part $part: $checks checks, $failed failed, $((seconds / 60))m$((seconds % 60))s"
        total=$((total + checks)) total_failed=$((total_failed + failed))
    done < "$counts"
    echo "total: $total checks, $total_failed failed"
    if [ "${#broken[@]}" = 0 ]; then echo "ALL CHECKS PASSED"; else echo "FAILED PARTS: ${broken[*]}"; exit 1; fi
}

case "$#:${1:-}" in
    0:) run_all ;;
    1:--list) list ;;
    2:--part)
        for part in "${PARTS[@]}"; do
            if [ "$part" = "$2" ]; then run_part "$part"; exit 0; fi
        done
        echo "there is no part '$2'" >&2
        usage >&2
        exit 2
        ;;
    *)
        usage >&2
        exit 2
        ;;
esac
