#!/usr/bin/env bash
# Tests how test-install.sh runs its parts, with the real common.sh, stub parts, a stub release build and a stub docker.
# Needs jq. Usage: deploy/test/test-install-parts.sh
set -euo pipefail
repo="$(cd "$(dirname "$0")/../.." && pwd)"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
failures=0
pass() { echo "PASS  $*"; }
fail() { echo "FAIL  $*"; failures=$((failures + 1)); }
expect() { local name="$1"; shift; if "$@"; then pass "$name"; else fail "$name"; printf '%s\n' "${out:-}" | sed 's/^/      /'; fi; }
has() { local text; for text in "$@"; do [[ "$out" == *"$text"* ]] || return 1; done; }
# ends <exit code> <text>...: the run ended with this code and printed each text.
ends() { [ "$rc" = "$1" ] && shift && has "$@"; }

mkdir -p "$tmp/repo/deploy/test/install" "$tmp/repo/deploy/proxmox" "$tmp/bin"
cp "$repo/deploy/test/test-install.sh" "$tmp/repo/deploy/test/"
cp "$repo/deploy/test/install/common.sh" "$tmp/repo/deploy/test/install/"
cat > "$tmp/repo/deploy/test/release-cache.sh" <<'STUB'
release_inputs_hash() { echo same; }
base_release() {
    mkdir building 2>/dev/null || echo overlap >> overlaps
    sleep 0.3
    if [ ! -f "dist/squirrel-$1-$2.tar.gz" ]; then
        local d; d="$(mktemp -d)"
        mkdir "$d/app" "$d/worker" "$d/whisper"
        echo '{}' > "$d/app/appsettings.json"
        echo '{}' > "$d/worker/appsettings.json"
        touch "$d/efbundle" "$d/app/Squirrel.Api.Web.dll"
        echo "$1" > "$d/VERSION"
        tar -C "$d" -czf "dist/squirrel-$1-$2.tar.gz" VERSION app worker efbundle whisper
        rm -rf "$d"
        echo built >> builds
    fi
    rmdir building 2>/dev/null || true
}
STUB
cat > "$tmp/bin/docker" <<'STUB'
#!/bin/sh
echo "$*" >> "$DOCKER_LOG"
[ "$1" != info ] || echo x86_64
STUB
chmod +x "$tmp/bin/docker"
export PATH="$tmp/bin:$PATH" DOCKER_LOG="$tmp/docker.log"
unset KEEP SQUIRREL_TEST_REBUILD SQUIRREL_TEST_COUNTS
cd "$tmp/repo"

# stub_part <name> <body>
stub_part() { printf '. deploy/test/install/common.sh\nbegin_part\n%s\nend_part\n' "$2" > "deploy/test/install/$1.sh"; }
healthy_parts() {
    stub_part install 'check one true; check two true'
    stub_part update 'check one true'
    stub_part move 'check one true'
}
run() { rc=0; out="$(bash deploy/test/test-install.sh "$@" 2>&1)" || rc=$?; }
removed() { grep -c '^rm -f squirrel-lxc-' "$DOCKER_LOG" || true; }
healthy_parts

run --list
expect "--list prints the three names, one line each" [ "$rc $(cut -d ' ' -f 1 <<< "$out" | tr '\n' ' ')" = "0 install update move " ]
matrix="$(sed -n 's/^ *part: \[\(.*\)\]$/\1/p' "$repo/.github/workflows/deploy-tests.yml" | tr -d ,)"
expect "the workflow matrix has the parts of --list ($matrix)" [ "$matrix" = "$(cut -d ' ' -f 1 <<< "$out" | paste -sd ' ')" ]
: > "$DOCKER_LOG"
run --part nothing
expect "an unknown part: exit 2 and the list" ends 2 "there is no part" "install  provenance" "move     export"
expect "an unknown part starts nothing" [ ! -s "$DOCKER_LOG" ]
run --part
expect "--part without a name: exit 2" [ "$rc" = 2 ]

run --part update
expect "one part: exit 0, its number of checks and its time" ends 0 "part update: 1 checks, 0 failed, 0m"
other_parts() { has "part install" || has "part move"; }
absent() { ! "$@"; }
expect "one part runs no other part" absent other_parts

: > "$DOCKER_LOG"; rm -rf dist builds
SQUIRREL_TEST_REBUILD=0 run
expect "all parts: exit 0, each count and the total" ends 0 "part install: 2 checks, 0 failed" "part move: 1 checks, 0 failed" "total: 4 checks, 0 failed" "ALL CHECKS PASSED"
expect "all parts: the release is built once" [ "$(wc -l < builds)" = 1 ]
expect "all parts: each part removes its containers" [ "$(removed)" = 3 ]

stub_part update 'check one false'
run
expect "a failed check: exit 1, the part is named, the others run" ends 1 "FAILED PARTS: update" "total: 4 checks, 1 failed" "part move: 1 checks, 0 failed"
: > "$DOCKER_LOG"
stub_part update 'check one true; false; check two true'
run
expect "a part that stops halfway: exit 1, it says so, the others run" ends 1 "part update stopped before its end" "FAILED PARTS: update" "part move: 1 checks, 0 failed"
expect "a part that stops halfway removes its containers" [ "$(removed)" = 3 ]

for signal in INT TERM HUP; do
    stub_part update 'touch running; sleep 2; check late true'
    : > "$DOCKER_LOG"; rm -f running
    # A group of its own, as a terminal or a cancelled CI job signals it.
    set -m
    bash deploy/test/test-install.sh > stopped.out 2>&1 &
    pid=$!
    set +m
    for _ in $(seq 100); do [ -e running ] && break; sleep 0.1; done
    kill -s "$signal" -- "-$pid"
    rc=0; wait "$pid" || rc=$?
    out="$(cat stopped.out)"
    stopped() { [ "$rc" != 0 ] && [ "$(removed)" = 2 ] && absent has "part move"; }
    expect "SIG$signal during a part: not 0, containers removed, no later part starts" stopped
done

healthy_parts
if command -v flock >/dev/null; then
    rm -rf dist overlaps
    bash deploy/test/test-install.sh --part install > a.out 2>&1 & first=$!
    bash deploy/test/test-install.sh --part update > b.out 2>&1 & second=$!
    rc=0; wait "$first" || rc=$?; wait "$second" || rc=$?
    out="$(cat a.out b.out)"
    one_writer() { [ "$rc" = 0 ] && [ ! -e overlaps ]; }
    expect "two parts at the same time: both pass and only one writes dist/ at a time" one_writer
fi

[ "$failures" = 0 ] || { echo "$failures failed"; exit 1; }
echo "all passed"
