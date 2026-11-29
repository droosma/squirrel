#!/usr/bin/env bash
# Local emulation of the Proxmox install (S3). Needs Docker and the .NET SDK. Runs in Git Bash or on Linux.
# An Alpine 3.23 container with OpenRC as PID 1 stands in for the LXC (deploy/test/lxc-emulation.Dockerfile).
# Two more containers stand in for nginx (allowed by the firewall) and another LAN host (blocked).
# Usage: deploy/test/test-install.sh   (KEEP=1 keeps the containers for inspection)
set -euo pipefail
export MSYS_NO_PATHCONV=1   # Git Bash: do not rewrite /paths in docker arguments
cd "$(dirname "$0")/../.."

case "$(docker info --format '{{.Architecture}}')" in
    aarch64 | arm64) rid=linux-musl-arm64 ;;
    *) rid=linux-musl-x64 ;;
esac
V1=0.0.1-test1 V2=0.0.2-test2 V3=0.0.3-broken
NET=squirrel-test LXC=squirrel-lxc NGINX_IP=172.31.250.20 LXC_IP=172.31.250.10
failures=0

pass() { echo "PASS  $*"; }
fail() { echo "FAIL  $*"; failures=$((failures + 1)); }
check() { local name="$1"; shift; if "$@" >/dev/null 2>&1; then pass "$name"; else fail "$name"; fi; }
lxc() { timeout 300 docker exec "$LXC" sh -c "$*"; }
from_nginx() { timeout 60 docker exec squirrel-nginx sh -c "$*"; }
cleanup() { docker rm -f "$LXC" squirrel-nginx squirrel-other >/dev/null 2>&1 || true; docker network rm "$NET" >/dev/null 2>&1 || true; }
if [ "${KEEP:-0}" != 1 ]; then trap cleanup EXIT; fi

# Release tarballs: one build like CI (reused when it exists), repacked with the current deploy/ scripts as V1 and V2.
# V3 has no web host dll: its update must fail and switch back.
BASE=0.0.0-testbase
tarball() { echo "dist/squirrel-$1-$rid.tar.gz"; }
repack() {
    local version="$1" tmp; tmp="$(mktemp -d)"
    tar -xzf "$(tarball "$BASE")" -C "$tmp"
    echo "$version" > "$tmp/VERSION"
    rm -rf "$tmp/deploy" && mkdir "$tmp/deploy" && cp -R deploy/proxmox "$tmp/deploy/"
    if [ "$version" = "$V3" ]; then rm "$tmp/app/Squirrel.Api.Web.dll"; fi
    tar -C "$tmp" -czf "$(tarball "$version")" VERSION app efbundle deploy
    printf '%s  %s\n' "$(sha256sum < "$(tarball "$version")" | cut -d ' ' -f 1)" "$(basename "$(tarball "$version")")" > "$(tarball "$version").sha256"
    rm -rf "$tmp"
}
[ -f "$(tarball "$BASE")" ] || bash deploy/build-release.sh "$BASE" "$rid"
repack "$V1"
repack "$V2"
repack "$V3"

echo "== Starting the containers"
cleanup
docker build -q -t squirrel-lxc-emu -f deploy/test/lxc-emulation.Dockerfile deploy/test >/dev/null
docker network create --subnet 172.31.250.0/24 "$NET" >/dev/null
docker run -d --name "$LXC" --hostname squirrel --network "$NET" --ip "$LXC_IP" --cap-add NET_ADMIN --memory 4g squirrel-lxc-emu >/dev/null
docker run -d --name squirrel-nginx --network "$NET" --ip "$NGINX_IP" alpine:3.23 sleep infinity >/dev/null
docker run -d --name squirrel-other --network "$NET" --ip 172.31.250.30 alpine:3.23 sleep infinity >/dev/null
timeout 120 docker exec squirrel-nginx apk add -q curl
timeout 120 docker exec squirrel-other apk add -q curl
for version in "$V1" "$V2" "$V3"; do docker cp "$(tarball "$version")" "$LXC:/root/"; docker cp "$(tarball "$version").sha256" "$LXC:/root/"; done
docker cp deploy/proxmox/install/squirrel-install.sh "$LXC:/root/"
check "sshd runs before the install (template stand-in)" lxc "pgrep sshd"

echo "== Installing $V1 (unattended)"
install_env="SQUIRREL_HOSTNAME=squirrel.example.test SQUIRREL_NGINX_IP=$NGINX_IP SQUIRREL_PORT=8080 SQUIRREL_ALLOWED_USERS=github:42 SQUIRREL_GH_CLIENT_ID=test-client-id SQUIRREL_GH_CLIENT_SECRET=test-client-secret"
# The first install downloads the .NET runtime, PostgreSQL and Claude Code: allow 15 minutes.
timeout 900 docker exec "$LXC" sh -c "apk add -q bash && env $install_env bash /root/squirrel-install.sh --from /root/$(basename "$(tarball "$V1")") </dev/null" || fail "install exits 0"

health() { from_nginx "curl -s -o /tmp/h -w '%{http_code}' http://$LXC_IP:8080/health; echo; cat /tmp/h"; }
healthy() { health | head -n 1 | grep -qx 200; }
health_has() { health | grep -qF "$1"; }
anonymous_post_is_401() {
    local headers
    headers="$(from_nginx "curl -s -D - -o /dev/null -X POST -H 'content-type: application/json' -d '{}' http://$LXC_IP:8080/api/captures")"
    echo "$headers" | grep -q '^HTTP/1.1 401' && ! echo "$headers" | grep -qi '^location:'
}
current_is() { [ "$(lxc "basename \$(readlink /opt/squirrel/current)")" = "$1" ]; }

echo "== Checks after the install"
check "squirrel-web is started" lxc "rc-service squirrel-web status"
check "postgresql is started" lxc "rc-service postgresql status"
check "the web host runs as squirrel" lxc "[ \"\$(stat -c %U /proc/\$(pgrep -f '^/usr/bin/dotnet /opt/squirrel'))\" = squirrel ]"
check "postgres runs as postgres" lxc "ps -o user,args | grep -v grep | grep 'postgres -D' | grep -q '^postgres '"
check "squirrel has no login shell and no home" lxc "getent passwd squirrel | grep -q ':/var/empty:/sbin/nologin$'"
check "postgres listens on localhost only" lxc "netstat -ltn | grep ':5432 ' | grep -vqE '127.0.0.1:5432|::1:5432' && exit 1 || netstat -ltn | grep -q '127.0.0.1:5432'"
health | tail -n 1
check "/health is 200 from nginx" healthy
check "/health: store, queue, migrations and disk healthy" health_has '"checks":{"store":"healthy","queue":"healthy","migrations":"healthy","disk":"healthy"}'
check "anonymous POST /api/captures is 401 without Location" anonymous_post_is_401
check "/.auth/me is a null principal" sh -c "timeout 30 docker exec squirrel-nginx curl -s http://$LXC_IP:8080/.auth/me | grep -qx '{\"clientPrincipal\":null}'"
check "the firewall blocks another LAN host" sh -c "! timeout 30 docker exec squirrel-other curl -s --max-time 5 -o /dev/null http://$LXC_IP:8080/health"
check "nftables has the nginx rule" lxc "nft list chain inet filter input | grep -q 'ip saddr $NGINX_IP tcp dport 8080 accept'"
check "nftables input policy is drop" lxc "nft list chain inet filter input | grep -q 'policy drop'"
check "env file is root:squirrel 0640" lxc "[ \"\$(stat -c '%U:%G %a' /etc/squirrel/squirrel.env)\" = 'root:squirrel 640' ]"
check "env file selects Postgres for store and queue" lxc "grep -q \"^Store__Provider='Postgres'\" /etc/squirrel/squirrel.env && grep -q \"^Queue__Provider='Postgres'\" /etc/squirrel/squirrel.env"
check "pg_dump file exists with mode 0600" lxc "ls /var/backups/squirrel/squirrel-*.dump && [ \"\$(stat -c %a /var/backups/squirrel/squirrel-*.dump | sort -u)\" = 600 ] && [ \"\$(stat -c %a /var/backups/squirrel)\" = 700 ]"
check "the dump restores (pg_restore --list)" lxc "su -s /bin/sh postgres -c 'pg_restore --list /var/backups/squirrel/'\$(ls -1t /var/backups/squirrel | head -n 1) | grep -q 'TABLE public captures'"
check "no sshd process" lxc "! pgrep sshd"
check "no SSH server package" lxc "[ -z \"\$(apk info -e openssh-server openssh dropbear)\" ]"
check "no compiler" lxc "! command -v gcc && ! command -v cc"
check "app folder is read-only for squirrel" lxc "! su -s /bin/sh squirrel -c 'touch /opt/squirrel/current/app/x'"
check "squirrel cannot read the dumps" lxc "! su -s /bin/sh squirrel -c 'ls /var/backups/squirrel'"
check "postgres needs a password over TCP" lxc "! su -s /bin/sh squirrel -c 'psql -h 127.0.0.1 -U squirrel -c \"select 1\" squirrel </dev/null'"
check "claude-code installed" lxc "claude --version"
check "claude-code pinned in /etc/apk/world" lxc "grep -qE '^claude-code=[0-9]' /etc/apk/world"
check "claude-code updates disabled" lxc "grep -q DISABLE_UPDATES /etc/claude-code/managed-settings.json"
check "nightly backup and OS update scheduled" lxc "[ -x /etc/periodic/daily/squirrel-backup ] && [ -x /etc/periodic/daily/squirrel-os-upgrade ] && rc-service crond status"
lxc "squirrel-status" || true

echo "== Update to $V2 (data must survive)"
lxc "su -s /bin/sh postgres -c \"psql -q squirrel -c \\\"INSERT INTO queue_jobs (item_id, reason, attempts) VALUES ('survivor', 'captured', 0)\\\"\""
lxc "squirrel-update --from /root/$(basename "$(tarball "$V2")")" || fail "squirrel-update exits 0"
check "current release is $V2" current_is "$V2"
check "/health is 200 after the update" healthy
check "the queue row survived the update" health_has '"queue":{"depth":1,'

echo "== Rollback"
lxc "squirrel-rollback" || fail "squirrel-rollback exits 0"
check "current release is $V1 after the rollback" current_is "$V1"
check "/health is 200 after the rollback" healthy

echo "== Broken update $V3 (must switch back)"
if lxc "squirrel-update --from /root/$(basename "$(tarball "$V3")")"; then fail "broken update exits non-zero"; else pass "broken update exits non-zero"; fi
check "current release is $V1 after the failed update" current_is "$V1"
check "/health is 200 after the failed update" healthy

echo "== Second install run: config change only, with the kept installer (idempotent)"
connection() { lxc "grep ^Postgres__ConnectionString= /etc/squirrel/squirrel.env"; }
before="$(connection)"
timeout 600 docker exec "$LXC" sh -c "env SQUIRREL_ALLOWED_USERS=github:42,github:43 bash /usr/local/lib/squirrel/squirrel-install.sh </dev/null" >/dev/null || fail "second install exits 0"
check "second run keeps the DB password" sh -c "[ \"\$(timeout 30 docker exec $LXC grep ^Postgres__ConnectionString= /etc/squirrel/squirrel.env)\" = \"\$1\" ]" _ "$before"
check "second run applies the new allow-list" lxc "grep -qx \"Auth__AllowedUsers='github:42,github:43'\" /etc/squirrel/squirrel.env"
check "second run keeps the other values" lxc "grep -qx \"SQUIRREL_GH_CLIENT_ID='test-client-id'\" /etc/squirrel/squirrel.env"
check "env file is still root:squirrel 0640" lxc "[ \"\$(stat -c '%U:%G %a' /etc/squirrel/squirrel.env)\" = 'root:squirrel 640' ]"
check "/health is 200 after the second run" healthy
check "the queue row is still there" health_has '"queue":{"depth":1,'

echo
if [ "$failures" = 0 ]; then echo "ALL CHECKS PASSED"; else echo "$failures CHECK(S) FAILED"; exit 1; fi
