#!/usr/bin/env bash
# Local emulation of the Proxmox install (S3). Needs Docker and the .NET SDK. Runs in Git Bash or on Linux.
# An Alpine 3.23 container with OpenRC as PID 1 stands in for the LXC (deploy/test/lxc-emulation.Dockerfile).
# Two more containers stand in for nginx (allowed by the firewall) and another LAN host (blocked both ways).
# Usage: deploy/test/test-install.sh   (KEEP=1 keeps the containers for inspection)
# The release is built once into dist/ and reused; delete dist/squirrel-0.0.0-testbase-* after a code change.
set -euo pipefail
export MSYS_NO_PATHCONV=1   # Git Bash: do not rewrite /paths in docker arguments
cd "$(dirname "$0")/../.."

case "$(docker info --format '{{.Architecture}}')" in
    aarch64 | arm64) rid=linux-musl-arm64 ;;
    *) rid=linux-musl-x64 ;;
esac
V1=0.0.1-test1 V2=0.0.2-test2 V3=0.0.3-broken
NET=squirrel-test LXC=squirrel-lxc NGINX_IP=172.31.250.20 LXC_IP=172.31.250.10 OTHER_IP=172.31.250.30
HOST=squirrel.example.test
failures=0

pass() { echo "PASS  $*"; }
fail() { echo "FAIL  $*"; failures=$((failures + 1)); }
# A failed check prints the output of its command, indented, to show why.
check() {
    local name="$1" out; shift
    if out="$("$@" 2>&1)"; then pass "$name"; else fail "$name"; printf '%s
' "$out" | tail -n 20 | sed 's/^/      /'; fi
}
fails() { ! "$@"; }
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
    tar -C "$tmp" -czf "$(tarball "$version")" VERSION app worker efbundle deploy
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
# Another LAN host with a web server: the LXC must not reach it (INST-3).
docker run -d --name squirrel-other --network "$NET" --ip "$OTHER_IP" alpine:3.23 sleep infinity >/dev/null
timeout 120 docker exec squirrel-nginx apk add -q curl
timeout 120 docker exec squirrel-other apk add -q curl busybox-extras
docker exec -d squirrel-other sh -c 'mkdir -p /www && echo lan > /www/index.html && exec httpd -f -p 8081 -h /www'
# Docker only: the container's resolver 127.0.0.11 works through NAT rules in the container, and nftables'
# "flush ruleset" removes them. A Proxmox LXC has a real resolver, so use Docker's upstream resolver directly.
lxc "ns=\$(sed -n 's/^# ExtServers: \[host(\([0-9.]*\))\].*/\1/p' /etc/resolv.conf) && [ -n \"\$ns\" ] && printf 'nameserver %s\n' \"\$ns\" > /etc/resolv.conf"
for version in "$V1" "$V2" "$V3"; do docker cp "$(tarball "$version")" "$LXC:/root/"; docker cp "$(tarball "$version").sha256" "$LXC:/root/"; done
docker cp deploy/proxmox/install/squirrel-install.sh "$LXC:/root/"
check "sshd runs before the install (template stand-in)" lxc "pgrep sshd"

echo "== Installing $V1 (unattended)"
install_env="SQUIRREL_HOSTNAME=$HOST SQUIRREL_NGINX_IP=$NGINX_IP SQUIRREL_PORT=8080 SQUIRREL_ALLOWED_USERS=github:42 SQUIRREL_GH_CLIENT_ID=test-client-id SQUIRREL_GH_CLIENT_SECRET=test-client-secret SQUIRREL_CLAUDE_TOKEN=test-claude-token"
# The first install downloads the .NET runtime, PostgreSQL and Claude Code: allow 15 minutes.
timeout 900 docker exec "$LXC" sh -c "apk add -q bash && env $install_env bash /root/squirrel-install.sh --from /root/$(basename "$(tarball "$V1")") </dev/null" || fail "install exits 0"

# Requests from nginx carry the public host name, like the nginx config in deploy/proxmox/README.md (AllowedHosts, INST-4).
web() { from_nginx "curl -s -H 'Host: $HOST' $*"; }
health() { web "-o /tmp/h -w '%{http_code}' http://$LXC_IP:8080/health; echo; cat /tmp/h"; }
healthy() {
    local answer; answer="$(health)"
    [ "$(echo "$answer" | head -n 1)" = 200 ] && return 0
    echo "from nginx: $answer"
    lxc "curl -s -w ' %{http_code}' http://127.0.0.1:8080/health; echo; rc-service squirrel-web status; tail -n 15 /var/log/squirrel/web.log"
    return 1
}
# The detailed /health answer goes only to loopback or an allowed user (SEC-6): read it inside the LXC.
# Output is captured before the match: "cmd | grep -q" under pipefail fails when grep exits before cmd finished writing (SIGPIPE).
health_has() { local answer; answer="$(lxc "curl -s http://127.0.0.1:8080/health")"; [[ "$answer" == *"$1"* ]]; }
anonymous_post_is_401() {
    local headers
    headers="$(web "-D - -o /dev/null -X POST -H 'content-type: application/json' -d '{}' http://$LXC_IP:8080/api/captures")"
    [[ "$headers" == "HTTP/1.1 401"* ]] && ! grep -qi '^location:' <<< "$headers"
}
current_is() { [ "$(lxc "basename \$(readlink /opt/squirrel/current)")" = "$1" ]; }
runs_as() { lxc "[ \"\$(stat -c %U /proc/\$(pgrep -f '^/usr/bin/dotnet /opt/squirrel/current/$1/'))\" = $2 ]"; }
# psql as the services' database role, with the password from the worker env file.
app_sql() { lxc "PGPASSWORD=\$(sed -n \"s/.*Username=squirrel_app;Password=\\([^;]*\\).*/\\1/p\" /etc/squirrel/worker.env) psql -h 127.0.0.1 -U squirrel_app -d squirrel -v ON_ERROR_STOP=1 -tAc '$1' </dev/null"; }
worker_curl() { lxc "su -s /bin/sh squirrel-worker -c 'curl -s -o /dev/null --max-time 5 $1'"; }

echo "== Checks after the install"
check "squirrel-web is started" lxc "rc-service squirrel-web status"
check "squirrel-worker is started" lxc "rc-service squirrel-worker status"
check "postgresql is started" lxc "rc-service postgresql status"
check "the web host runs as squirrel" runs_as app squirrel
check "the worker runs as squirrel-worker" runs_as worker squirrel-worker
check "postgres runs as postgres" lxc "ps -o user,args | grep -v grep | grep 'postgres -D' | grep -q '^postgres '"
check "squirrel has no login shell and no home" lxc "getent passwd squirrel | grep -q ':/var/empty:/sbin/nologin$'"
check "squirrel-worker has no login shell" lxc "getent passwd squirrel-worker | grep -q ':/var/lib/squirrel-worker:/sbin/nologin$'"
check "postgres listens on localhost only" lxc "netstat -ltn | grep ':5432 ' | grep -vqE '127.0.0.1:5432|::1:5432' && exit 1 || netstat -ltn | grep -q '127.0.0.1:5432'"
health | tail -n 1
lxc "curl -s http://127.0.0.1:8080/health"; echo
check "/health is 200 from nginx" healthy
check "/health from nginx shows the status only" sh -c "[ \"\$(timeout 60 docker exec squirrel-nginx curl -s -H 'Host: $HOST' http://$LXC_IP:8080/health)\" = '{\"status\":\"healthy\"}' ]"
check "/health: store, queue, migrations, worker and disk healthy" health_has '"checks":{"store":"healthy","queue":"healthy","migrations":"healthy","worker":"healthy","disk":"healthy"}'
check "anonymous POST /api/captures is 401 without Location" anonymous_post_is_401
check "/.auth/me is a null principal" sh -c "timeout 30 docker exec squirrel-nginx curl -s -H 'Host: $HOST' http://$LXC_IP:8080/.auth/me | grep -qx '{\"clientPrincipal\":null}'"
check "a request with another Host header is 400" sh -c "[ \"\$(timeout 30 docker exec squirrel-nginx curl -s -o /dev/null -w '%{http_code}' -H 'Host: evil.example' http://$LXC_IP:8080/health)\" = 400 ]"
check "the firewall blocks another LAN host" sh -c "! timeout 30 docker exec squirrel-other curl -s --max-time 5 -o /dev/null http://$LXC_IP:8080/health"
check "nftables has the nginx rule" lxc "nft list chain inet filter input | grep -q 'ip saddr $NGINX_IP tcp dport 8080 accept'"
check "nftables input policy is drop" lxc "nft list chain inet filter input | grep -q 'policy drop'"
check "the LAN host's web server answers nginx (control)" from_nginx "curl -s --max-time 5 http://$OTHER_IP:8081/ | grep -qx lan"
check "egress: the worker cannot reach a LAN host" fails worker_curl "http://$OTHER_IP:8081/"
check "egress: the worker cannot reach the metadata address" fails worker_curl http://169.254.169.254/
check "egress: the worker reaches a public HTTPS site" worker_curl https://dl-cdn.alpinelinux.org/alpine/
check "egress: DNS works" lxc "nslookup dl-cdn.alpinelinux.org"
check "web env file is root:squirrel 0640" lxc "[ \"\$(stat -c '%U:%G %a' /etc/squirrel/squirrel.env)\" = 'root:squirrel 640' ]"
check "worker env file is root:squirrel-worker 0640" lxc "[ \"\$(stat -c '%U:%G %a' /etc/squirrel/worker.env)\" = 'root:squirrel-worker 640' ]"
check "migration env file is root:root 0600" lxc "[ \"\$(stat -c '%U:%G %a' /etc/squirrel/migrate.env)\" = 'root:root 600' ]"
check "env file selects Postgres for store and queue" lxc "grep -q \"^Store__Provider='Postgres'\" /etc/squirrel/squirrel.env && grep -q \"^Queue__Provider='Postgres'\" /etc/squirrel/squirrel.env"
check "only the worker env file has the Claude token" lxc "grep -q test-claude-token /etc/squirrel/worker.env && ! grep -q test-claude-token /etc/squirrel/squirrel.env /etc/squirrel/migrate.env"
check "squirrel cannot read the worker env file" lxc "! su -s /bin/sh squirrel -c 'cat /etc/squirrel/worker.env'"
check "squirrel-worker cannot read the web env file" lxc "! su -s /bin/sh squirrel-worker -c 'cat /etc/squirrel/squirrel.env'"
check "the services cannot read the migration env file" lxc "! su -s /bin/sh squirrel -c 'cat /etc/squirrel/migrate.env' && ! su -s /bin/sh squirrel-worker -c 'cat /etc/squirrel/migrate.env'"
check "both services connect as squirrel_app" lxc "grep -q \"^Postgres__ConnectionString='.*Username=squirrel_app;\" /etc/squirrel/squirrel.env /etc/squirrel/worker.env"
check "squirrel_app reads the data" app_sql "SELECT count(*) FROM captures"
check "squirrel_app cannot create a table" fails app_sql "CREATE TABLE x (i int)"
check "squirrel_app cannot change the migration history" fails app_sql 'DELETE FROM "__EFMigrationsHistory"'
check "AllowedHosts is the public host name and loopback" lxc "grep -qx \"AllowedHosts='$HOST;localhost;127.0.0.1'\" /etc/squirrel/squirrel.env"
check "pg_dump file exists with mode 0600" lxc "ls /var/backups/squirrel/squirrel-*.dump && [ \"\$(stat -c %a /var/backups/squirrel/squirrel-*.dump | sort -u)\" = 600 ] && [ \"\$(stat -c %a /var/backups/squirrel)\" = 700 ]"
check "the dump restores (pg_restore --list)" lxc "su -s /bin/sh postgres -c 'pg_restore --list /var/backups/squirrel/'\$(ls -1t /var/backups/squirrel | head -n 1) | grep -q 'TABLE public captures'"
check "no sshd process" lxc "! pgrep sshd"
check "no SSH server package" lxc "[ -z \"\$(apk info -e openssh-server openssh dropbear)\" ]"
check "no compiler" lxc "! command -v gcc && ! command -v cc"
check "app folder is read-only for squirrel" lxc "! su -s /bin/sh squirrel -c 'touch /opt/squirrel/current/app/x'"
check "worker folder is read-only for squirrel-worker" lxc "! su -s /bin/sh squirrel-worker -c 'touch /opt/squirrel/current/worker/x'"
check "squirrel cannot read the dumps" lxc "! su -s /bin/sh squirrel -c 'ls /var/backups/squirrel'"
check "postgres needs a password over TCP" lxc "! su -s /bin/sh squirrel -c 'psql -h 127.0.0.1 -U squirrel -c \"select 1\" squirrel </dev/null'"
check "claude-code installed" lxc "claude --version"
check "claude-code runs as squirrel-worker" lxc "su -s /bin/sh squirrel-worker -c 'HOME=/var/lib/squirrel-worker claude --version'"
check "claude-code pinned in /etc/apk/world" lxc "grep -qE '^claude-code=[0-9]' /etc/apk/world"
check "claude-code updates disabled" lxc "grep -q DISABLE_UPDATES /etc/claude-code/managed-settings.json"
check "nightly backup and OS update scheduled" lxc "[ -x /etc/periodic/daily/squirrel-backup ] && [ -x /etc/periodic/daily/squirrel-os-upgrade ] && rc-service crond status"
check "log folder is root:root 0755" lxc "[ \"\$(stat -c '%U:%G %a' /var/log/squirrel)\" = 'root:root 755' ]"
check "service logs belong to their services" lxc "[ \"\$(stat -c %U /var/log/squirrel/web.log)\" = squirrel ] && [ \"\$(stat -c %U /var/log/squirrel/worker.log)\" = squirrel-worker ]"
check "logrotate config is valid and covers the logs" lxc "logrotate -d /etc/logrotate.d/squirrel 2>&1 | grep -q '/var/log/squirrel/web.log'"
lxc "squirrel-status" || true

echo "== Update to $V2 (data must survive)"
# A poisoned job: the worker leaves it alone, so it must still be there after the update.
lxc "su -s /bin/sh postgres -c \"psql -q squirrel -c \\\"INSERT INTO queue_jobs (item_id, reason, attempts, poisoned_at) VALUES ('survivor', 'captured', 9, now())\\\"\""
lxc "squirrel-update --from /root/$(basename "$(tarball "$V2")")" || fail "squirrel-update exits 0"
check "current release is $V2" current_is "$V2"
check "/health is 200 after the update" healthy
check "the queue row survived the update" health_has '"queue":{"depth":0,"poisoned":1}'
# Both use the current release ($V2), which squirrel-update would accept as "already current" without the checks.
check "squirrel-update refuses a tarball without its .sha256" fails lxc "cp /root/$(basename "$(tarball "$V2")") /tmp/nosum.tar.gz && squirrel-update --from /tmp/nosum.tar.gz"
check "squirrel-update refuses a wrong checksum" fails lxc "cp /root/$(basename "$(tarball "$V2")") /tmp/badsum.tar.gz && printf '%064d  badsum.tar.gz\n' 0 > /tmp/badsum.tar.gz.sha256 && squirrel-update --from /tmp/badsum.tar.gz"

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
check "second run keeps the Claude token" lxc "grep -qx \"CLAUDE_CODE_OAUTH_TOKEN='test-claude-token'\" /etc/squirrel/worker.env"
check "env file is still root:squirrel 0640" lxc "[ \"\$(stat -c '%U:%G %a' /etc/squirrel/squirrel.env)\" = 'root:squirrel 640' ]"
check "/health is 200 after the second run" healthy
check "the queue row is still there" health_has '"queue":{"depth":0,"poisoned":1}'

echo
if [ "$failures" = 0 ]; then echo "ALL CHECKS PASSED"; else echo "$failures CHECK(S) FAILED"; exit 1; fi
