#!/usr/bin/env bash
# Local emulation of the Proxmox install (S3). Needs Docker and the .NET SDK. Runs in Git Bash or on Linux.
# An Alpine 3.25 container with OpenRC as PID 1 stands in for the LXC (deploy/test/lxc-emulation.Dockerfile).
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
V1=0.0.1-test1 V2=0.0.2-test2 V3=0.0.3-broken V4=0.0.4-test4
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
cleanup() { docker rm -f "$LXC" squirrel-nginx squirrel-other squirrel-old-guest squirrel-canary >/dev/null 2>&1 || true; docker network rm "$NET" >/dev/null 2>&1 || true; }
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
    tar -C "$tmp" -czf "$(tarball "$version")" VERSION app worker efbundle whisper deploy
    printf '%s  %s\n' "$(sha256sum < "$(tarball "$version")" | cut -d ' ' -f 1)" "$(basename "$(tarball "$version")")" > "$(tarball "$version").sha256"
    rm -rf "$tmp"
}
[ -f "$(tarball "$BASE")" ] || bash deploy/build-release.sh "$BASE" "$rid"
repack "$V1"
repack "$V2"
repack "$V3"
repack "$V4"

echo "== Starting the containers"
cleanup
docker build -q -t squirrel-lxc-emu -f deploy/test/lxc-emulation.Dockerfile deploy/test >/dev/null
docker network create --subnet 172.31.250.0/24 "$NET" >/dev/null
docker run -d --name "$LXC" --hostname squirrel --network "$NET" --ip "$LXC_IP" --cap-add NET_ADMIN --memory 4g squirrel-lxc-emu >/dev/null
docker run -d --name squirrel-nginx --network "$NET" --ip "$NGINX_IP" alpine:3.25 sleep infinity >/dev/null
# Another LAN host with a web server: the LXC must not reach it (INST-3).
docker run -d --name squirrel-other --network "$NET" --ip "$OTHER_IP" alpine:3.25 sleep infinity >/dev/null
timeout 120 docker exec squirrel-nginx apk add -q curl
timeout 120 docker exec squirrel-other apk add -q curl busybox-extras
docker exec -d squirrel-other sh -c 'mkdir -p /www && echo lan > /www/index.html && exec httpd -f -p 8081 -h /www'
# Docker only: the container's resolver 127.0.0.11 works through NAT rules in the container, and nftables'
# "flush ruleset" removes them. A Proxmox LXC has a real resolver, so use Docker's upstream resolver directly.
# On a GitHub runner that resolver is the host's loopback stub (127.0.0.53), which the container cannot reach: use 1.1.1.1
# (the product firewall allows DNS to any address, INST-3). The cat prints the resolv.conf Docker gave, as evidence.
lxc "ns=\$(sed -n 's/^# ExtServers: \[host(\([0-9.]*\))\].*/\1/p' /etc/resolv.conf) ; cat /etc/resolv.conf; case \"\$ns\" in ''|127.*) ns=1.1.1.1 ;; esac; printf 'nameserver %s\n' \"\$ns\" > /etc/resolv.conf"
for version in "$V1" "$V2" "$V3" "$V4"; do docker cp "$(tarball "$version")" "$LXC:/root/"; docker cp "$(tarball "$version").sha256" "$LXC:/root/"; done
docker cp deploy/proxmox/install/squirrel-install.sh "$LXC:/root/"
# squirrel-install.sh checks the release with the squirrel.sh next to it, as ct/squirrel.sh pushes both (D55).
docker cp deploy/proxmox/install/squirrel.sh "$LXC:/root/"
# other-artifact.sigstore.json: the real attestation bundle of squirrel-extension-0.0.0-dev.1.4e710cd.zip from the manual
# release.yml run 46441497798 (refs/heads/main). cosign must refuse it for the test tarballs (another digest and ref).
docker cp deploy/test/other-artifact.sigstore.json "$LXC:/root/"
check "sshd runs before the install (template stand-in)" lxc "pgrep sshd"

echo "== Provenance check before the install (D55)"
install_env="SQUIRREL_HOSTNAME=$HOST SQUIRREL_NGINX_IP=$NGINX_IP SQUIRREL_PORT=8080 SQUIRREL_ALLOWED_USERS=github:42 SQUIRREL_GH_CLIENT_ID=test-client-id SQUIRREL_GH_CLIENT_SECRET=test-client-secret SQUIRREL_CLAUDE_TOKEN=test-claude-token"
V1_FILE="/root/$(basename "$(tarball "$V1")")"
installer() { timeout 900 docker exec "$LXC" sh -c "apk add -q bash && env $install_env bash /root/squirrel-install.sh $* </dev/null" 2>&1; }
nothing_installed() { lxc "[ ! -e /opt/squirrel ] && [ ! -e /etc/init.d/squirrel-web ] && [ -z \"\$(apk info -e postgresql18 aspnetcore10-runtime)\" ]"; }
refused_with() { local out; if out="$(installer "$2")"; then echo "$out"; return 1; fi; [[ "$out" == *"$1"* ]] || { echo "$out"; return 1; }; }
check "the install refuses a tarball without its .sigstore.json" refused_with "sigstore.json is missing" "--from $V1_FILE"
check "nothing is installed after the refusal" nothing_installed
# The tarball and its checksum are good; the bundle is a real GitHub attestation, but of another file from a branch run.
lxc "mkdir -p /root/wrong && cp $V1_FILE $V1_FILE.sha256 /root/wrong/ && cp /root/other-artifact.sigstore.json /root/wrong/$(basename "$V1_FILE").sigstore.json"
check "the install refuses a real attestation of another file (cosign)" refused_with "has no valid build provenance" "--from /root/wrong/$(basename "$V1_FILE")"
check "nothing is installed after the cosign refusal" nothing_installed
check "cosign is the Alpine package, 2.4 or later (--new-bundle-format)" lxc "cosign version 2>&1 | grep -qE 'GitVersion: +v?(2\.([4-9]|[1-9][0-9])|[3-9])\.'"

echo "== Installing $V1 (unattended)"
# The test tarballs are built here, so they have no attestation: --skip-provenance (the checks above cover cosign).
# The first install downloads the .NET runtime, PostgreSQL and Claude Code: allow 15 minutes.
installer "--from $V1_FILE --skip-provenance" || fail "install exits 0"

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
# nft 1.1 prints user ids, not names, and "reject with icmpv6" for an IPv6 reject: match the list of the three ids.
check "nftables rejects IPv6 output of the worker" lxc "ids=\$(id -u squirrel-worker),\ \$(id -u squirrel-media),\ \$(id -u squirrel-claude); nft list ruleset | grep -E \"skuid \\{ \$ids \\} oifname != .lo. (meta nfproto ipv6 reject|reject with icmpv6)\""
check "no squirrel_onlink table" fails lxc "nft list ruleset | grep -q squirrel_onlink"
check "egress: DNS works" lxc "nslookup dl-cdn.alpinelinux.org"
check "web env file is root:squirrel 0640" lxc "[ \"\$(stat -c '%U:%G %a' /etc/squirrel/squirrel.env)\" = 'root:squirrel 640' ]"
check "worker env file is root:squirrel-worker 0640" lxc "[ \"\$(stat -c '%U:%G %a' /etc/squirrel/worker.env)\" = 'root:squirrel-worker 640' ]"
check "migration env file is root:root 0600" lxc "[ \"\$(stat -c '%U:%G %a' /etc/squirrel/migrate.env)\" = 'root:root 600' ]"
check "env file selects Postgres for store and queue" lxc "grep -q \"^Store__Provider='Postgres'\" /etc/squirrel/squirrel.env && grep -q \"^Queue__Provider='Postgres'\" /etc/squirrel/squirrel.env"
check "only the claude env file has the Claude token" lxc "grep -q test-claude-token /etc/squirrel/claude.env && ! grep -q test-claude-token /etc/squirrel/squirrel.env /etc/squirrel/worker.env /etc/squirrel/migrate.env"
check "claude env file is root:squirrel-claude 0640" lxc "[ \"\$(stat -c '%U:%G %a' /etc/squirrel/claude.env)\" = 'root:squirrel-claude 640' ]"
# SEC-12-05: the children run as other users. A positive control comes first, so a missing pid cannot make the "cannot read" checks pass.
worker_pid() { lxc "pgrep -u squirrel-worker -f Squirrel.Worker.dll | head -n 1"; }
check "the worker reads its own environ (control)" lxc "su -s /bin/sh squirrel-worker -c 'grep -qa Postgres__ConnectionString /proc/$(worker_pid)/environ'"
for child in squirrel-media squirrel-claude; do
    check "$child cannot read worker.env" lxc "! su -s /bin/sh $child -c 'cat /etc/squirrel/worker.env'"
    check "$child cannot read the worker environ (the DB connection string)" lxc "! su -s /bin/sh $child -c 'cat /proc/$(worker_pid)/environ'"
    check "$child cannot read the migration env file" lxc "! su -s /bin/sh $child -c 'cat /etc/squirrel/migrate.env'"
done
check "squirrel-media cannot read the Claude token" lxc "! su -s /bin/sh squirrel-media -c 'cat /etc/squirrel/claude.env'"
check "the worker has no Claude token in its environment" lxc "! grep -qa CLAUDE_CODE_OAUTH_TOKEN /proc/$(worker_pid)/environ"
check "the worker env names the child users" lxc "grep -qx \"SQUIRREL_MEDIA_USER='squirrel-media'\" /etc/squirrel/worker.env && grep -qx \"SQUIRREL_CLAUDE_USER='squirrel-claude'\" /etc/squirrel/worker.env"
check "the worker runs a media child as squirrel-media through doas" lxc "[ \"\$(su -s /bin/sh squirrel-worker -c 'doas -u squirrel-media id -un')\" = squirrel-media ]"
check "the worker cannot run a child as root or another user" lxc "! su -s /bin/sh squirrel-worker -c 'doas -u root id' && ! su -s /bin/sh squirrel-worker -c 'doas -u squirrel id'"
check "a media child sees no secret in its environment" lxc "! su -s /bin/sh squirrel-worker -c 'doas -u squirrel-media /usr/bin/env' | grep -Eq 'ConnectionString|CLAUDE_CODE'"
check "the claude launcher gives the token to the CLI only" lxc "su -s /bin/sh squirrel-worker -c 'doas -u squirrel-claude /usr/local/lib/squirrel/squirrel-claude-run.sh /usr/bin/env' | grep -q CLAUDE_CODE_OAUTH_TOKEN=test-claude-token && ! su -s /bin/sh squirrel-worker -c 'doas -u squirrel-claude /usr/local/lib/squirrel/squirrel-claude-run.sh /usr/bin/env' | grep -q ConnectionString"
check "the exchange folder is squirrel-worker:squirrel-media 2770" lxc "[ \"\$(stat -c '%U:%G %a' /var/lib/squirrel-exchange)\" = 'squirrel-worker:squirrel-media 2770' ]"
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
check "claude-code runs as squirrel-claude" lxc "su -s /bin/sh squirrel-claude -c 'HOME=/var/lib/squirrel-claude claude --version'"
check "claude-code pinned in /etc/apk/world" lxc "grep -qE '^claude-code=[0-9]' /etc/apk/world"
check "claude-code updates disabled" lxc "grep -q DISABLE_UPDATES /etc/claude-code/managed-settings.json"
check "nightly backup and OS update scheduled" lxc "[ -x /etc/periodic/daily/squirrel-backup ] && [ -x /etc/periodic/daily/squirrel-os-upgrade ] && rc-service crond status"
check "ffmpeg and quickjs installed" lxc "ffmpeg -version >/dev/null && qjs --help >/dev/null 2>&1; apk info -e ffmpeg quickjs | wc -l | grep -qx 2"
check "yt-dlp installed, signed and run by the nightly cron" lxc "/usr/local/lib/squirrel/ytdlp/yt-dlp --version && [ -x /etc/periodic/daily/squirrel-ytdlp-update ]"
check "yt-dlp folder is root-owned and read-only for the worker" lxc "[ \"\$(stat -c %U /usr/local/lib/squirrel/ytdlp)\" = root ] && ! su -s /bin/sh squirrel-worker -c 'touch /usr/local/lib/squirrel/ytdlp/x'"
check "a second squirrel-ytdlp-update finds yt-dlp current" lxc "squirrel-ytdlp-update | grep -q 'is current'"
check "the release has whisper.cpp and the model checksum" lxc "/opt/squirrel/current/whisper/whisper-cli --help >/dev/null 2>&1; [ -x /opt/squirrel/current/whisper/whisper-cli ] && grep -q ggml-small.bin /opt/squirrel/current/whisper/ggml-small.bin.sha256 && command -v squirrel-media-selftest"
check "log folder is root:root 0755" lxc "[ \"\$(stat -c '%U:%G %a' /var/log/squirrel)\" = 'root:root 755' ]"
check "service logs belong to their services" lxc "[ \"\$(stat -c %U /var/log/squirrel/web.log)\" = squirrel ] && [ \"\$(stat -c %U /var/log/squirrel/worker.log)\" = squirrel-worker ]"
check "logrotate config is valid and covers the logs" lxc "logrotate -d /etc/logrotate.d/squirrel 2>&1 | grep -q '/var/log/squirrel/web.log'"
lxc "squirrel-status" || true

echo "== A guest from v0.12.1: no child users, no doas rule, no claude.env, the token in worker.env (SEC-12-05 follow-up)"
# The update of v0.12.1 calls only "tools" and "runtime" of the new script: the old layout must be rebuilt by that path (no children call).
lxc "rc-service squirrel-worker stop; sed -i '/^SQUIRREL_MEDIA_USER=/d;/^SQUIRREL_CLAUDE_USER=/d' /etc/squirrel/worker.env; printf \"SQUIRREL_CLAUDE_TOKEN='test-claude-token'\\nCLAUDE_CODE_OAUTH_TOKEN='test-claude-token'\\n\" >> /etc/squirrel/worker.env; rm -f /etc/squirrel/claude.env /etc/doas.d/doas.conf; deluser squirrel-media; deluser squirrel-claude; chown squirrel-worker:squirrel-worker /var/lib/squirrel-exchange; rc-service squirrel-worker start"
check "the old layout has no child users and the token in worker.env" lxc "! id squirrel-media && ! id squirrel-claude && grep -q test-claude-token /etc/squirrel/worker.env && [ ! -e /etc/squirrel/claude.env ]"

echo "== Update to $V2 (data must survive)"
# A poisoned job: the worker leaves it alone, so it must still be there after the update.
lxc "su -s /bin/sh postgres -c \"psql -q squirrel -c \\\"INSERT INTO queue_jobs (item_id, reason, attempts, poisoned_at) VALUES ('survivor', 'captured', 9, now())\\\"\""
lxc "squirrel-update --from /root/$(basename "$(tarball "$V2")") --skip-provenance" || fail "squirrel-update exits 0"
check "current release is $V2" current_is "$V2"
check "/health is 200 after the update" healthy
check "after the update: IPv6 reject rule and no squirrel_onlink table" lxc "nft list ruleset | grep -qE 'meta nfproto ipv6 reject|reject with icmpv6' && ! nft list ruleset | grep -q squirrel_onlink"
check "the queue row survived the update" health_has '"queue":{"depth":0,"poisoned":1}'
# Both use the current release ($V2), which squirrel-update would accept as "already current" without the checks.
# --skip-provenance: only the checksum can stop these two.
check "squirrel-update refuses a tarball without its .sha256" fails lxc "cp /root/$(basename "$(tarball "$V2")") /tmp/nosum.tar.gz && squirrel-update --from /tmp/nosum.tar.gz --skip-provenance"
check "squirrel-update refuses a wrong checksum" fails lxc "cp /root/$(basename "$(tarball "$V2")") /tmp/badsum.tar.gz && printf '%064d  badsum.tar.gz\n' 0 > /tmp/badsum.tar.gz.sha256 && squirrel-update --from /tmp/badsum.tar.gz --skip-provenance"
# The command $2 in the LXC must fail with a message that contains $1.
lxc_refused() { local out; if out="$(lxc "$2 2>&1")"; then echo "$out"; return 1; fi; [[ "$out" == *"$1"* ]] || { echo "$out"; return 1; }; }
V4_FILE="/root/$(basename "$(tarball "$V4")")"
check "squirrel-update refuses a tarball without its .sigstore.json" lxc_refused "sigstore.json is missing" "squirrel-update --from $V4_FILE"
lxc "cp /root/other-artifact.sigstore.json $V4_FILE.sigstore.json"
check "squirrel-update refuses a real attestation of another file (cosign)" lxc_refused "has no valid build provenance" "squirrel-update --from $V4_FILE"
lxc "rm $V4_FILE.sigstore.json"
check "current release is still $V2 after the refusals" current_is "$V2"

# The #342 checks, now on an updated guest.
check "update: the child users, the doas rule and claude.env exist" lxc "id squirrel-media && id squirrel-claude && grep -q 'as squirrel-claude' /etc/doas.d/doas.conf && [ \"\$(stat -c '%U:%G %a' /etc/squirrel/claude.env)\" = 'root:squirrel-claude 640' ] && [ \"\$(stat -c '%U:%G %a' /var/lib/squirrel-exchange)\" = 'squirrel-worker:squirrel-media 2770' ]"
check "update: only the claude env file has the Claude token" lxc "grep -qx \"CLAUDE_CODE_OAUTH_TOKEN='test-claude-token'\" /etc/squirrel/claude.env && ! grep -q test-claude-token /etc/squirrel/squirrel.env /etc/squirrel/worker.env /etc/squirrel/migrate.env"
check "update: the worker env names the child users and is root:squirrel-worker 0640" lxc "grep -qx \"SQUIRREL_MEDIA_USER='squirrel-media'\" /etc/squirrel/worker.env && grep -qx \"SQUIRREL_CLAUDE_USER='squirrel-claude'\" /etc/squirrel/worker.env && [ \"\$(stat -c '%U:%G %a' /etc/squirrel/worker.env)\" = 'root:squirrel-worker 640' ]"
check "update: the worker has no Claude token in its environment" lxc "! grep -qa CLAUDE_CODE_OAUTH_TOKEN /proc/$(worker_pid)/environ"
for child in squirrel-media squirrel-claude; do
    check "update: $child cannot read worker.env" lxc "! su -s /bin/sh $child -c 'cat /etc/squirrel/worker.env'"
done
check "update: squirrel-claude cannot read the worker environ" lxc "! su -s /bin/sh squirrel-claude -c 'cat /proc/$(worker_pid)/environ'"
check "update: the worker runs a media child as squirrel-media through doas" lxc "[ \"\$(su -s /bin/sh squirrel-worker -c 'doas -u squirrel-media id -un')\" = squirrel-media ]"
check "update: the claude launcher gives the token to the CLI only" lxc "su -s /bin/sh squirrel-worker -c 'doas -u squirrel-claude /usr/local/lib/squirrel/squirrel-claude-run.sh /usr/bin/env' | grep -q CLAUDE_CODE_OAUTH_TOKEN=test-claude-token"
state() { lxc "cat /etc/squirrel/worker.env /etc/squirrel/claude.env /etc/doas.d/doas.conf; stat -c '%U:%G %a' /etc/squirrel/worker.env /etc/squirrel/claude.env"; }
state_before="$(state)"
lxc "bash /usr/local/lib/squirrel/squirrel.sh children >/dev/null 2>&1" || fail "a second squirrel.sh children exits 0"
check "a second run of the update step changes nothing" [ "$(state)" = "$state_before" ]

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

echo "== Rollback"
# A v0.12.1 release has no squirrel-claude-run.sh and its worker reads the token from worker.env: hide the file to stand in for it.
lxc "mv /opt/squirrel/releases/$V1/deploy/proxmox/install/squirrel-claude-run.sh /root/claude-run.keep"
lxc "squirrel-rollback" || fail "squirrel-rollback exits 0"
check "rollback to a release without children puts the token back in worker.env" lxc "grep -qx \"CLAUDE_CODE_OAUTH_TOKEN='test-claude-token'\" /etc/squirrel/worker.env"
check "the old worker has the Claude token in its environment after the rollback" lxc "grep -qa CLAUDE_CODE_OAUTH_TOKEN /proc/$(worker_pid)/environ"
lxc "mv /root/claude-run.keep /opt/squirrel/releases/$V1/deploy/proxmox/install/squirrel-claude-run.sh"
check "current release is $V1 after the rollback" current_is "$V1"
check "/health is 200 after the rollback" healthy
check "a capture is written and processed after the rollback" rollback_writes

echo "== Broken update $V3 (must switch back)"
if lxc "squirrel-update --from /root/$(basename "$(tarball "$V3")") --skip-provenance"; then fail "broken update exits non-zero"; else pass "broken update exits non-zero"; fi
check "current release is $V1 after the failed update" current_is "$V1"
check "/health is 200 after the failed update" healthy

echo "== Second install run: config change only, with the kept installer (idempotent)"
connection() { lxc "grep ^Postgres__ConnectionString= /etc/squirrel/squirrel.env"; }
before="$(connection)"
timeout 600 docker exec "$LXC" sh -c "env SQUIRREL_ALLOWED_USERS=github:42,github:43 bash /usr/local/lib/squirrel/squirrel-install.sh </dev/null" >/dev/null || fail "second install exits 0"
check "second run keeps the DB password" sh -c "[ \"\$(timeout 30 docker exec $LXC grep ^Postgres__ConnectionString= /etc/squirrel/squirrel.env)\" = \"\$1\" ]" _ "$before"
check "second run applies the new allow-list" lxc "grep -qx \"Auth__AllowedUsers='github:42,github:43'\" /etc/squirrel/squirrel.env"
check "second run keeps the other values" lxc "grep -qx \"SQUIRREL_GH_CLIENT_ID='test-client-id'\" /etc/squirrel/squirrel.env"
check "the worker env has the Media yt-dlp path, no YouTube__ line and no Media__Enabled (D84)" lxc "grep -qx \"Media__YtDlpPath='/usr/local/lib/squirrel/ytdlp/yt-dlp'\" /etc/squirrel/worker.env && ! grep -q YouTube__ /etc/squirrel/worker.env && ! grep -q Media__Enabled /etc/squirrel/worker.env"
check "the worker env polls lane knowledge and names the owner (D83)" lxc "grep -qx \"Worker__Lanes='default,media,knowledge'\" /etc/squirrel/worker.env && grep -qx \"Knowledge__Owner='github:42'\" /etc/squirrel/worker.env"
check "second run keeps the Claude token" lxc "grep -qx \"CLAUDE_CODE_OAUTH_TOKEN='test-claude-token'\" /etc/squirrel/claude.env"
check "env file is still root:squirrel 0640" lxc "[ \"\$(stat -c '%U:%G %a' /etc/squirrel/squirrel.env)\" = 'root:squirrel 640' ]"
check "/health is 200 after the second run" healthy
check "the queue row is still there" health_has '"queue":{"depth":0,"poisoned":1}'
check "the env file allows the release extension by default" lxc "grep -qx \"Auth__ExtensionOrigins='chrome-extension://meggmfccnnkhiioojonkdoehhjmikmfl'\" /etc/squirrel/squirrel.env"
check "cosign and jq are installed for squirrel-update" lxc "command -v cosign && command -v jq"

echo "== squirrel-update from the latest GitHub Release (D55; a fake GitHub API on loopback, nftables allows lo)"
API=http://127.0.0.1:8099
fake=dist/fakegh   # relative: docker.exe on Windows does not know the Git Bash /tmp
rm -rf "$fake"
mkdir -p "$fake/repos/droosma/squirrel/releases/tags" "$fake/dl"
# fake_release <tag> <version of the tarball asset>: the release JSON with the fields squirrel.sh reads. No .sigstore.json.
fake_release() {
    local name; name="$(basename "$(tarball "$2")")"
    printf '{"tag_name":"%s","assets":[{"name":"squirrel-extension-0.0.4.zip","browser_download_url":"%s/dl/none"},{"name":"%s","browser_download_url":"%s/dl/%s"},{"name":"%s.sha256","browser_download_url":"%s/dl/%s.sha256"}]}\n' \
        "$1" "$API" "$name" "$API" "$name" "$name" "$API" "$name"
}
fake_release "v$V4" "$V4" > "$fake/repos/droosma/squirrel/releases/latest"
fake_release "v$V4" "$V4" > "$fake/repos/droosma/squirrel/releases/tags/v$V4"
# A release whose asset is an older, genuine version: squirrel-update must not install it (no downgrade).
fake_release "v0.0.9-test9" "$V1" > "$fake/repos/droosma/squirrel/releases/tags/v0.0.9-test9"
for version in "$V1" "$V4"; do cp "$(tarball "$version")" "$(tarball "$version").sha256" "$fake/dl/"; done
docker cp "$fake/." "$LXC:/srv/fakegh"
rm -rf "$fake"
lxc "apk add -q busybox-extras"
docker exec -d "$LXC" busybox-extras httpd -f -p 127.0.0.1:8099 -h /srv/fakegh
gh_api="SQUIRREL_GITHUB_API=$API"
check "squirrel-update (latest) refuses a release without .sigstore.json" lxc_refused "sigstore.json is missing" "$gh_api squirrel-update"
check "current release is still $V1" current_is "$V1"
# A guest from before D74: no media packages, no cron file, no yt-dlp. squirrel-update must bring them in.
lxc "sed -i 's/^Media__YtDlpPath=/YouTube__YtDlpPath=/' /etc/squirrel/worker.env"
lxc "apk del -q ffmpeg quickjs; rm -rf /etc/periodic/daily/squirrel-ytdlp-update /usr/local/lib/squirrel/ytdlp /usr/local/bin/squirrel-ytdlp-update /usr/local/bin/squirrel-media-selftest"
lxc "$gh_api squirrel-update --skip-provenance" || fail "squirrel-update (latest) exits 0"
check "squirrel-update without --version installs the latest release $V4" current_is "$V4"
check "/health is 200 after the update to the latest release" healthy
check "squirrel-update installs ffmpeg, quickjs, gnupg, the cron file, the links and yt-dlp on an old guest" lxc "apk info -e ffmpeg quickjs gnupg | wc -l | grep -qx 3 && [ -x /etc/periodic/daily/squirrel-ytdlp-update ] && [ -L /usr/local/bin/squirrel-media-selftest ] && /usr/local/lib/squirrel/ytdlp/yt-dlp --version"
check "squirrel-update rewrites the old YouTube__YtDlpPath line to one Media__YtDlpPath line (D84)" lxc "[ \"\$(grep -c ^Media__YtDlpPath= /etc/squirrel/worker.env)\" = 1 ] && ! grep -q ^YouTube__YtDlpPath= /etc/squirrel/worker.env"
latest_again() { local out; if out="$(lxc "$gh_api squirrel-update 2>&1")" && [[ "$out" == *"already the current release"* && "$out" != *Downloading* ]]; then return 0; fi; echo "$out"; return 1; }
check "squirrel-update on the latest release does nothing (no download)" latest_again
check "squirrel-update --version refuses a release that holds another version" \
    lxc_refused "release v0.0.9-test9 holds version $V1" "$gh_api squirrel-update --version v0.0.9-test9 --skip-provenance"
check "squirrel-update --version refuses a tag without a release" lxc_refused "cannot read the GitHub release 'v9.9.9'" "$gh_api squirrel-update --version v9.9.9"
check "current release is still $V4" current_is "$V4"

echo "== Nightly OS update with a changed package (D33)"
# An older logrotate from Alpine 3.21: squirrel-os-upgrade must upgrade it and then
# restart postgresql, squirrel-web and squirrel-worker. "apk add logrotate" removes the version constraint from
# /etc/apk/world and keeps the installed older version.
lxc "apk add -q --repository https://dl-cdn.alpinelinux.org/alpine/v3.21/main 'logrotate<3.22' && apk add -q logrotate"
check "logrotate is older than the 3.25 version before the OS update" lxc "apk version -l '<' logrotate | grep -q '^logrotate-'"
lxc "squirrel-os-upgrade" || fail "squirrel-os-upgrade with a changed package exits 0"
check "logrotate is upgraded" lxc "! apk version -l '<' logrotate | grep -q '^logrotate-'"
check "/health is 200 after the OS update" healthy
check "/health: store, queue, migrations, worker and disk healthy after the OS update" health_has '"checks":{"store":"healthy","queue":"healthy","migrations":"healthy","worker":"healthy","disk":"healthy"}'
os_upgrade_idle() {
    local out
    if out="$(lxc "squirrel-os-upgrade 2>&1")" && [[ "$out" == *"No package changed"* ]]; then return 0; fi
    echo "$out"
    return 1
}
check "a second squirrel-os-upgrade changes no package" os_upgrade_idle

echo "== In-place Alpine upgrade of an old guest (D70)"
# A guest on Alpine 3.23 with postgresql18 and the Claude Code repository line: "squirrel.sh runtime" (run by every
# squirrel-update and install) must move it to 3.25, keep the PostgreSQL major and leave the other repository alone.
OLD=squirrel-old-guest
CLAUDE_LINE="https://downloads.claude.ai/claude-code/apk/stable"
docker rm -f "$OLD" >/dev/null 2>&1 || true
docker run -d --name "$OLD" alpine:3.23 sleep infinity >/dev/null
docker cp deploy/proxmox/install/squirrel.sh "$OLD:/root/"
old() { timeout 600 docker exec "$OLD" sh -c "$*"; }
old "apk add -q bash postgresql18 curl && curl -fsSL -o /etc/apk/keys/claude-code.rsa.pub https://downloads.claude.ai/keys/claude-code.rsa.pub && echo $CLAUDE_LINE >> /etc/apk/repositories"
check "the old guest starts on Alpine 3.23" old "grep -q '^3\.23\.' /etc/alpine-release"
old "bash /root/squirrel.sh runtime" || fail "squirrel.sh runtime on the old guest exits 0"
echo "alpine-release: $(old 'cat /etc/alpine-release')"; old "apk info -e postgresql18 aspnetcore10-runtime; grep alpine /etc/apk/repositories; apk list -I postgresql18"
check "the old guest ends on Alpine 3.25" old "grep -q '^3\.25\.' /etc/alpine-release"
check "the old guest has postgresql18 and the runtime" old "[ \"\$(apk info -e postgresql18 aspnetcore10-runtime | wc -l)\" = 2 ] && ! apk info -e postgresql17 postgresql19 | grep -q ."
check "the Alpine repository lines are v3.25 only" old "grep -q 'alpine/v3.25/main' /etc/apk/repositories && ! grep -qE 'alpine/v3\\.2[34]/' /etc/apk/repositories"
check "the Claude Code repository line is unchanged" old "grep -qx '$CLAUDE_LINE' /etc/apk/repositories"
second_run_is_idle() { local out; if out="$(old "bash /root/squirrel.sh runtime 2>&1")" && [[ "$out" != *"Upgrading Alpine"* ]]; then return 0; fi; echo "$out"; return 1; }
check "a second run changes nothing" second_run_is_idle
docker rm -f "$OLD" >/dev/null 2>&1 || true

echo "== Update from the real v0.11.0 on Alpine 3.23 (#318: the canary guest)"
# v0.11.0 on Alpine 3.23 with PostgreSQL RUNNING during the update. The v0.11.0 squirrel-update calls only `tools` and
# `runtime` of the new script. The update must restart PostgreSQL after the Alpine upgrade (the old postmaster maps the
# deleted ICU data and refuses every new connection), refresh the collations and install the media tools.
CANARY=squirrel-canary V011=0.11.0
V011_FILE="squirrel-$V011-$rid.tar.gz"
docker rm -f "$LXC" squirrel-nginx squirrel-other >/dev/null 2>&1 || true
docker rm -f "$CANARY" >/dev/null 2>&1 || true
docker build -q -t squirrel-lxc-emu-323 --build-arg ALPINE=3.23 -f deploy/test/lxc-emulation.Dockerfile deploy/test >/dev/null
docker run -d --name "$CANARY" --hostname squirrel --network "$NET" --ip 172.31.250.40 --cap-add NET_ADMIN --memory 4g squirrel-lxc-emu-323 >/dev/null
canary() { timeout 900 docker exec "$CANARY" sh -c "$*"; }
canary "ns=\$(sed -n 's/^# ExtServers: \[host(\([0-9.]*\))\].*/\1/p' /etc/resolv.conf) ; cat /etc/resolv.conf; case \"\$ns\" in ''|127.*) ns=1.1.1.1 ;; esac; printf 'nameserver %s\n' \"\$ns\" > /etc/resolv.conf"
tmp011="$(mktemp -d)"
for f in "$V011_FILE" "$V011_FILE.sha256"; do curl -fsSL --retry 5 --retry-delay 5 -o "$tmp011/$f" "https://github.com/droosma/squirrel/releases/download/v$V011/$f"; docker cp "$tmp011/$f" "$CANARY:/root/"; done
rm -rf "$tmp011"
docker cp "$(tarball "$V2")" "$CANARY:/root/"; docker cp "$(tarball "$V2").sha256" "$CANARY:/root/"
canary "cd /root && sha256sum -c $V011_FILE.sha256 && mkdir v011 && tar -xzf $V011_FILE -C v011 deploy VERSION && apk add -q bash && env $install_env bash v011/deploy/proxmox/install/squirrel-install.sh --from /root/$V011_FILE --skip-provenance </dev/null" || fail "v0.11.0 install on 3.23 exits 0"
check "the canary starts on Alpine 3.23 with v$V011" canary "grep -q '^3\.23\.' /etc/alpine-release && [ \"\$(basename \$(readlink /opt/squirrel/current))\" = $V011 ]"
# A guest from before D74 has no media tools (the v0.11.0 update never installed them).
canary "apk del -q ffmpeg quickjs gnupg; rm -rf /etc/periodic/daily/squirrel-ytdlp-update /usr/local/lib/squirrel/ytdlp /usr/local/bin/squirrel-ytdlp-update"
canary_pid() { canary "pgrep -o -f 'postgres -D'"; }
before_pid="$(canary_pid)"
canary "squirrel-update --from /root/$(basename "$(tarball "$V2")") --skip-provenance" || fail "squirrel-update from v$V011 exits 0"
canary "echo 'alpine-release:' \$(cat /etc/alpine-release)"
check "the canary is on Alpine 3.25" canary "grep -q '^3\.25\.' /etc/alpine-release"
check "the canary runs $V2" canary "[ \"\$(basename \$(readlink /opt/squirrel/current))\" = $V2 ]"
check "PostgreSQL was restarted (the postmaster has a new pid)" test "$before_pid" != "$(canary_pid)"
canary_psql() { canary "su -s /bin/sh postgres -c \"psql -d squirrel -Atc '$1' 2>&1\""; }
new_connection() { local out; out="$(canary_psql 'SELECT 1')"; echo "psql SELECT 1 -> $out"; [ "$out" = 1 ]; }
check "a NEW psql connection works" new_connection
collation_state() {
    local out
    out="$(canary_psql "SELECT datname, datcollversion, pg_database_collation_actual_version(oid) FROM pg_database WHERE datallowconn")"; echo "$out"
    [ "$(canary_psql "SELECT count(*) FROM pg_database WHERE datallowconn AND datcollversion IS DISTINCT FROM pg_database_collation_actual_version(oid)")" = 0 ]
}
check "datcollversion equals the OS collation version for all databases" collation_state
no_mismatch_warning() { local out; out="$(canary_psql 'SELECT 1')"; [[ "$out" != *"collation version mismatch"* ]]; }
check "no collation version mismatch warning" no_mismatch_warning
check "ffmpeg, quickjs and gnupg are installed" canary "[ \"\$(apk info -e ffmpeg quickjs gnupg | wc -l)\" = 3 ]"
check "the yt-dlp cron file and yt-dlp are installed" canary "[ -x /etc/periodic/daily/squirrel-ytdlp-update ] && /usr/local/lib/squirrel/ytdlp/yt-dlp --version"
canary_health() { local out; out="$(canary "curl -s http://127.0.0.1:8080/health")"; echo "$out"; [[ "$out" == *'"checks":{"store":"healthy","queue":"healthy","migrations":"healthy","worker":"healthy","disk":"healthy"}'* ]]; }
check "/health is healthy after the update" canary_health
second_runtime_is_idle() { local out; if out="$(canary "bash /usr/local/lib/squirrel/squirrel.sh runtime 2>&1")" && [[ "$out" != *"Upgrading Alpine"* && "$out" != *"restarting postgresql"* && "$out" != *"reindexing"* ]]; then return 0; fi; echo "$out"; return 1; }
check "a second run does nothing for the OS and the collations" second_runtime_is_idle
docker rm -f "$CANARY" >/dev/null 2>&1 || true

echo "== ct/squirrel.sh on the Proxmox host (dry run: no Proxmox here)"
ct_dry() { env SQUIRREL_HOSTNAME="$HOST" SQUIRREL_NGINX_IP="$NGINX_IP" var_backup=no bash deploy/proxmox/ct/squirrel.sh --dry-run "$@" </dev/null 2>&1; }
ct_install() { local out; if out="$(ct_dry --version v0.1.0)" && [[ "$out" == *"squirrel-setup/squirrel-install.sh"* && "$out" == *"/root/squirrel-setup --version v0.1.0"* ]]; then return 0; fi; echo "$out"; return 1; }
ct_update() { local out; if out="$(ct_dry --update 123)" && [[ "$out" == *"sh /root/squirrel-update"* && "$out" != *--version* ]]; then return 0; fi; echo "$out"; return 1; }
check "ct install: the container gets release v0.1.0 itself" ct_install
check "ct --update without --version: squirrel-update gets the latest release" ct_update
check "ct install needs --version" fails ct_dry

echo
if [ "$failures" = 0 ]; then echo "ALL CHECKS PASSED"; else echo "$failures CHECK(S) FAILED"; exit 1; fi
