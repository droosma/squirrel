#!/usr/bin/env bash
# The update path from the v0.1.0 release to a release of this tree. Needs Docker, the .NET SDK and
# internet access: the LXC stand-in of test-install.sh installs the real v0.1.0 GitHub Release, with its provenance check.
# The release files come from the release download URLs, not from the GitHub API (its unauthenticated limit is 60 calls
# per hour per IP), and the v0.1.0 installer installs them with --from: checksum, version and cosign are checked.
# v0.1.0 has only a linux-musl-x64 tarball, so the container is linux/amd64 (emulated on an arm64 Docker host).
# Usage: deploy/test/test-update-from-v0.1.0.sh   (KEEP=1 keeps the container for inspection)
set -euo pipefail
export MSYS_NO_PATHCONV=1   # Git Bash: do not rewrite /paths in docker arguments
cd "$(dirname "$0")/../.."

OLD=0.1.0 NEW=0.0.5-test5 RID=linux-musl-x64 PLATFORM=linux/amd64
NET=squirrel-test-old LXC=squirrel-lxc-old NGINX_IP=172.31.251.20 LXC_IP=172.31.251.10
failures=0

pass() { echo "PASS  $*"; }
fail() { echo "FAIL  $*"; failures=$((failures + 1)); }
check() {
    local name="$1" out; shift
    if out="$("$@" 2>&1)"; then pass "$name"; else fail "$name"; printf '%s\n' "$out" | tail -n 20 | sed 's/^/      /'; fi
}
lxc() { timeout 900 docker exec "$LXC" sh -c "$*"; }
cleanup() { docker rm -f "$LXC" >/dev/null 2>&1 || true; docker network rm "$NET" >/dev/null 2>&1 || true; }
if [ "${KEEP:-0}" != 1 ]; then trap cleanup EXIT; fi
current_is() { [ "$(lxc "basename \$(readlink /opt/squirrel/current)")" = "$1" ]; }
healthy() { local answer; answer="$(lxc "curl -s http://127.0.0.1:8080/health")"; [[ "$answer" == *'"worker":"healthy"'* ]] || { echo "$answer"; return 1; }; }

# The new release: a build of this tree with the current deploy/ scripts.
new_tarball="dist/squirrel-$NEW-$RID.tar.gz"
bash deploy/build-release.sh "$NEW" "$RID"

echo "== Starting the LXC stand-in ($PLATFORM)"
cleanup
# Emulation (an amd64 container on an arm64 Docker host) has two limits, so the test adapts the container there only:
#   - .NET under qemu crashes in JIT-written code (AccessViolationException, "qemu: uncaught target signal 6") unless
#     DOTNET_EnableWriteXorExecute=0. OpenRC passes the variable to the services only through rc_env_allow.
#   - qemu has no nf_tables, so "rc-service nftables" fails: the test copy of the v$OLD installer skips setup_firewall.
#     The update path under test does not use the firewall.
emulated=0 emulation_env=()
if [ "$(docker info --format '{{.Architecture}}')" != x86_64 ]; then emulated=1 emulation_env=(-e DOTNET_EnableWriteXorExecute=0); fi
docker build -q --platform "$PLATFORM" -t squirrel-lxc-emu-amd64 -f deploy/test/lxc-emulation.Dockerfile deploy/test >/dev/null
docker network create --subnet 172.31.251.0/24 "$NET" >/dev/null
docker run -d --platform "$PLATFORM" --name "$LXC" --hostname squirrel --network "$NET" --ip "$LXC_IP" --cap-add NET_ADMIN --memory 4g \
    "${emulation_env[@]}" squirrel-lxc-emu-amd64 >/dev/null
if [ "$emulated" = 1 ]; then
    echo "note: emulated $PLATFORM: DOTNET_EnableWriteXorExecute=0 for every .NET process"
    lxc "echo 'rc_env_allow=\"DOTNET_EnableWriteXorExecute\"' >> /etc/rc.conf"
fi
# The same resolver change as in test-install.sh (loopback stub fallback included): nftables' "flush ruleset" removes Docker's resolver NAT rules.
lxc "ns=\$(sed -n 's/^# ExtServers: \[host(\([0-9.]*\))\].*/\1/p' /etc/resolv.conf) ; cat /etc/resolv.conf; case \"\$ns\" in ''|127.*) ns=1.1.1.1 ;; esac; printf 'nameserver %s\n' \"\$ns\" > /etc/resolv.conf"
# ct/squirrel.sh of v0.1.0 pushes the installer and squirrel.sh of its own tag.
git show "v$OLD:deploy/proxmox/install/squirrel-install.sh" > "dist/squirrel-install-$OLD.sh"
if [ "$emulated" = 1 ]; then
    echo "note: emulated $PLATFORM: the v$OLD installer runs without its setup_firewall step"
    sed -i 's/^    setup_firewall$/    : # setup_firewall skipped under emulation (deploy\/test\/test-update-from-v0.1.0.sh)/' "dist/squirrel-install-$OLD.sh"
    grep -q 'setup_firewall skipped under emulation' "dist/squirrel-install-$OLD.sh" || { echo "cannot skip setup_firewall"; exit 1; }
fi
git show "v$OLD:deploy/proxmox/install/squirrel.sh" > "dist/squirrel-$OLD.sh"
lxc "mkdir -p /root/old"
docker cp "dist/squirrel-install-$OLD.sh" "$LXC:/root/old/squirrel-install.sh"
docker cp "dist/squirrel-$OLD.sh" "$LXC:/root/old/squirrel.sh"
old_name="squirrel-$OLD-$RID.tar.gz"
mkdir -p "dist/v$OLD"
for file in "$old_name" "$old_name.sha256" "$old_name.sigstore.json"; do
    curl -fsSL -o "dist/v$OLD/$file" "https://github.com/droosma/squirrel/releases/download/v$OLD/$file"
    docker cp "dist/v$OLD/$file" "$LXC:/root/old/"
done
docker cp "$new_tarball" "$LXC:/root/"
docker cp "$new_tarball.sha256" "$LXC:/root/"

echo "== Installing the GitHub Release v$OLD with the v$OLD installer"
install_env="SQUIRREL_HOSTNAME=squirrel.example.test SQUIRREL_NGINX_IP=$NGINX_IP SQUIRREL_PORT=8080 SQUIRREL_ALLOWED_USERS=github:42 SQUIRREL_GH_CLIENT_ID=test-client-id SQUIRREL_GH_CLIENT_SECRET=test-client-secret SQUIRREL_CLAUDE_TOKEN=test-claude-token"
# Every later check needs the v$OLD install, so a failed install stops the test.
lxc "apk add -q bash && env $install_env bash /root/old/squirrel-install.sh --from /root/old/$old_name </dev/null" || { fail "the v$OLD install exits 0"; exit 1; }
check "current release is $OLD" current_is "$OLD"
check "/health is healthy on $OLD" healthy
check "$OLD runs on the .NET 10 runtime" lxc "apk info -e aspnetcore10-runtime"

NEW_FILE="/root/$(basename "$new_tarball")"
echo "== One squirrel-update from $OLD: both releases use the .NET 10 runtime"
lxc "squirrel-update --from $NEW_FILE --skip-provenance" || fail "the update from $OLD exits 0"
check "current release is $NEW after one update" current_is "$NEW"
check "/health is healthy on $NEW" healthy
check "the update installed the new squirrel.sh (with the runtime command)" lxc "grep -q '^ensure_runtime() {' /usr/local/lib/squirrel/squirrel.sh"
check "the .NET 10 runtime is installed" lxc "apk info -e aspnetcore10-runtime"

# CQ-12-04: the release that runs after a rollback must work on the new schema: one capture is written and read, and
# its worker run adds a step row. The URL refuses the connection, so the fetch step ends as a (failed) result at once.
rollback_writes() {
    local id="rollback-$RANDOM" n
    lxc "su -s /bin/sh postgres -c \"psql -q -v ON_ERROR_STOP=1 squirrel -c \\\"INSERT INTO captures (id, schema_version, url, source_type, status, captured_at, received_at, client) VALUES ('$id', 2, 'http://127.0.0.1:9/', 'web', 'captured', now(), now(), 'test'); INSERT INTO queue_jobs (item_id, reason, attempts) VALUES ('$id', 'captured', 0)\\\"\"" || return 1
    [ "$(lxc "su -s /bin/sh postgres -c \"psql -tA squirrel -c \\\"SELECT count(*) FROM captures WHERE id = '$id'\\\"\"")" = 1 ] || return 1
    for _ in $(seq 60); do
        n="$(lxc "su -s /bin/sh postgres -c \"psql -tA squirrel -c \\\"SELECT count(*) FROM capture_steps WHERE item_id = '$id'\\\"\"")"
        [ "$n" -gt 0 ] && return 0
        sleep 2
    done
    echo "no step row for $id after the rollback"; return 1
}

echo "== Rollback to $OLD and forward again"
lxc "squirrel-rollback" || fail "squirrel-rollback exits 0"
check "current release is $OLD after the rollback" current_is "$OLD"
check "/health is healthy on $OLD after the rollback" healthy
check "a capture is written and processed on $OLD after the rollback" rollback_writes
lxc "squirrel-rollback" || fail "the second squirrel-rollback exits 0"
check "current release is $NEW again" current_is "$NEW"
check "/health is healthy on $NEW again" healthy

echo
if [ "$failures" = 0 ]; then echo "ALL CHECKS PASSED"; else echo "$failures CHECK(S) FAILED"; exit 1; fi
