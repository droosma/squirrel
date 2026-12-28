#!/usr/bin/env bash
# Local emulation of the Proxmox install (S3). Needs Docker and the .NET SDK. Runs in Git Bash or on Linux.
# An Ubuntu 24.04 container with systemd as PID 1 stands in for the LXC (deploy/test/lxc-emulation.Dockerfile).
# Two more containers stand in for nginx (allowed by the firewall) and another LAN host (blocked both ways).
# The last cases move an export to a second Squirrel container (#881), also as the app does it (#882).
# Usage: deploy/test/test-install.sh   (KEEP=1 keeps the containers for inspection)
# Each run has its own container names, image tag, network and subnet, so runs in other worktrees on the same Docker host do not meet.
# The release is built into dist/ and used again while the code is the same (release-cache.sh). SQUIRREL_TEST_REBUILD=1 always builds.
set -euo pipefail
export MSYS_NO_PATHCONV=1   # Git Bash: do not rewrite /paths in docker arguments
cd "$(dirname "$0")/../.."
# shellcheck source=SCRIPTDIR/release-cache.sh
. deploy/test/release-cache.sh

case "$(docker info --format '{{.Architecture}}')" in
    aarch64 | arm64) rid=linux-arm64 ;;
    *) rid=linux-x64 ;;
esac
RELEASE_ONEDRIVE_ID=aaaaaaaa-0000-4000-8000-000000000001 OWN_ONEDRIVE_ID=bbbbbbbb-0000-4000-8000-000000000002
V1=0.0.1-test1 V2=0.0.2-test2 V3=0.0.3-broken V4=0.0.4-test4
RUN="$$-$RANDOM"
NET=squirrel-test-$RUN LXC=squirrel-lxc-$RUN NGINX=squirrel-nginx-$RUN OTHER=squirrel-other-$RUN IMAGE=squirrel-lxc-emu:$RUN
HOST=squirrel.example.test
failures=0
PORT=8080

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
from_nginx() { timeout 60 docker exec $NGINX sh -c "$*"; }
cleanup() { docker rm -f "$LXC" "squirrel-lxc-$RUN" "squirrel-lxc-$RUN-b" "$NGINX" "$OTHER" >/dev/null 2>&1 || true; docker network rm "$NET" >/dev/null 2>&1 || true; docker rmi "$IMAGE" >/dev/null 2>&1 || true; }
if [ "${KEEP:-0}" != 1 ]; then trap cleanup EXIT
else echo "KEEP=1: remove this run with: docker rm -f $LXC $NGINX $OTHER && docker network rm $NET && docker rmi $IMAGE"; fi
# create_network: takes the first free /24 from a random start. Docker refuses an overlapping subnet, also for two runs
# that ask at the same moment. It sets the three addresses.
create_network() {
    local start=$((RANDOM % 256)) i subnet error
    for i in $(seq 0 255); do
        subnet="172.31.$(((start + i) % 256))"
        if error="$(docker network create --subnet "$subnet.0/24" "$NET" 2>&1)"; then
            LXC_IP=$subnet.10 NGINX_IP=$subnet.20 OTHER_IP=$subnet.30
            echo "network $NET: $subnet.0/24"
            return 0
        fi
        [[ "$error" == *overlaps* ]] || break
    done
    echo "cannot create the test network: $error" >&2
    return 1
}

# Release tarballs: one build like CI (release-cache.sh), repacked with the current deploy/ scripts as V1 and V2.
# V3 has no web host dll: its update must fail and switch back.
BASE=0.0.0-testbase
tarball() { echo "dist/squirrel-$1-$rid.tar.gz"; }
repack() {
    local version="$1" tmp; tmp="$(mktemp -d)"
    tar -xzf "$(tarball "$BASE")" -C "$tmp"
    echo "$version" > "$tmp/VERSION"
    rm -rf "$tmp/deploy" && mkdir "$tmp/deploy" && cp -R deploy/proxmox "$tmp/deploy/"
    if [ "$version" = "$V3" ]; then rm "$tmp/app/Squirrel.Api.Web.dll"; fi
    # V2 is a release with a OneDrive client id, as build-release.sh writes it (#1020).
    if [ "$version" = "$V2" ]; then
        for settings in "$tmp/app/appsettings.json" "$tmp/worker/appsettings.json"; do
            jq --arg id "$RELEASE_ONEDRIVE_ID" '.OneDrive.ClientId = $id' "$settings" > "$settings.new"
            mv "$settings.new" "$settings"
        done
    fi
    tar -C "$tmp" -czf "$(tarball "$version")" VERSION app worker efbundle whisper deploy
    printf '%s  %s\n' "$(sha256sum < "$(tarball "$version")" | cut -d ' ' -f 1)" "$(basename "$(tarball "$version")")" > "$(tarball "$version").sha256"
    rm -rf "$tmp"
}
base_release "$BASE" "$rid"
repack "$V1"
repack "$V2"
repack "$V3"
repack "$V4"

start_lxc() {
    docker run -d --name "$LXC" --hostname squirrel --network "$NET" --ip "$LXC_IP" --cap-add NET_ADMIN --memory 4g --cgroupns=private --security-opt writable-cgroups=true --tmpfs /run --tmpfs /run/lock --tmpfs /mnt/full:size=64k "$IMAGE" >/dev/null
}
# prepare_lxc: the resolver, the release tarballs and the install scripts.
prepare_lxc() {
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
}
echo "== Starting the containers"
docker build -q -t "$IMAGE" -f deploy/test/lxc-emulation.Dockerfile deploy/test >/dev/null
create_network
start_lxc
# The two stand-ins below are Alpine only because the image is small and has busybox httpd. They are test helpers, not the product OS (D87).
docker run -d --name "$NGINX" --network "$NET" --ip "$NGINX_IP" alpine:3.25 sleep infinity >/dev/null
# Another LAN host with a web server: the LXC must not reach it (INST-3).
docker run -d --name "$OTHER" --network "$NET" --ip "$OTHER_IP" alpine:3.25 sleep infinity >/dev/null
timeout 120 docker exec $NGINX apk add -q curl
timeout 120 docker exec $OTHER apk add -q curl busybox-extras
docker exec -d $OTHER sh -c 'mkdir -p /www && echo lan > /www/index.html && exec httpd -f -p 8081 -h /www'
prepare_lxc
check "sshd runs before the install (template stand-in)" lxc "pgrep sshd"

# A pty stands in for each terminal of the LXC, as Proxmox binds one to it. /tmp/<name>.in types on it, /tmp/<name>.out
# is what it shows. The sleep in a subshell holds it open. Proxmox puts container-getty on /dev/tty<n>, not /dev/pts/<n>.
TERMINALS="tty1 tty2 console"
GETTYS="container-getty@1 container-getty@2 console-getty"
for terminal in $TERMINALS; do
    docker exec -d "$LXC" sh -c "mkfifo /tmp/$terminal.in; exec 3<>/tmp/$terminal.in; socat PTY,link=/dev/$terminal STDIO <&3 >/tmp/$terminal.out & sleep 1; (exec 4<>/dev/$terminal; exec sleep 100000); true"
done
lxc "sleep 2; sed 's|pts/%I|tty%I|g' /usr/lib/systemd/system/container-getty@.service > /etc/systemd/system/container-getty@.service && systemctl daemon-reload && systemctl start $GETTYS"
# type_on <terminal> <line>
type_on() { lxc "printf '%s\n' '$2' > /tmp/$1.in"; }
shown() { lxc "for i in \$(seq 40); do grep -aq '$2' /tmp/$1.out && exit 0; sleep 0.5; done; tail -n 5 /tmp/$1.out; exit 1"; }
# root_shell <terminal>: a typed command runs as root, without a name or a password before it.
# The marker is new each time: check runs this in a subshell, and the output of a terminal keeps the older answers.
root_shell() {
    local marker; marker="$(date +%s%N)"
    lxc "sleep 3"
    type_on "$1" "echo uid=\$(id -u)-$marker"
    shown "$1" "uid=0-$marker\b"
}
main_pid() { lxc "systemctl show -p MainPID --value $1"; }
asks_a_login() { lxc "sleep 3; for u in $GETTYS; do p=\$(systemctl show -p MainPID --value \$u); [ \"\$(cat /proc/\$p/comm)\" = agetty ] || { echo \$u; exit 1; }; done"; }
root_locked() { lxc "grep -q '^root:[*!]' /etc/shadow"; }
# The state before D912: no drop-in, no line after the login, and every terminal asks for a name.
forget_console() {
    lxc "rm -rf /etc/systemd/system/container-getty@.service.d /etc/systemd/system/console-getty.service.d /etc/update-motd.d/60-squirrel && systemctl daemon-reload && systemctl restart $GETTYS"
}
check "before the install every terminal asks for a login (control)" asks_a_login

echo "== Provenance check before the install (D55)"
install_env="SQUIRREL_HOSTNAME=$HOST SQUIRREL_NGINX_IP=$NGINX_IP SQUIRREL_PORT=8080 SQUIRREL_ALLOWED_USERS=github:42 SQUIRREL_GH_CLIENT_ID=test-client-id SQUIRREL_GH_CLIENT_SECRET=test-client-secret SQUIRREL_CLAUDE_TOKEN=test-claude-token"
V1_FILE="/root/$(basename "$(tarball "$V1")")"
# PATH is the one of pct exec, without /usr/local/bin (cosign lives there).
installer() { timeout 900 docker exec "$LXC" sh -c "env PATH=/sbin:/bin:/usr/sbin:/usr/bin $install_env bash /root/squirrel-install.sh $* </dev/null" 2>&1; }
nothing_installed() { lxc "[ ! -e /opt/squirrel ] && [ ! -e /etc/systemd/system/squirrel-web.service ] && ! dpkg-query -W postgresql-16 aspnetcore-runtime-10.0 >/dev/null 2>&1"; }
refused_with() { local out; if out="$(installer "$2")"; then echo "$out"; return 1; fi; [[ "$out" == *"$1"* && "$out" != *"command not found"* ]] || { echo "$out"; return 1; }; }
check "the install refuses a tarball without its .sigstore.json" refused_with "sigstore.json is missing" "--from $V1_FILE"
check "nothing is installed after the refusal" nothing_installed
# The tarball and its checksum are good; the bundle is a real GitHub attestation, but of another file from a branch run.
lxc "mkdir -p /root/wrong && cp $V1_FILE $V1_FILE.sha256 /root/wrong/ && cp /root/other-artifact.sigstore.json /root/wrong/$(basename "$V1_FILE").sigstore.json"
check "the install refuses a real attestation of another file (cosign)" refused_with "has no valid build provenance" "--from /root/wrong/$(basename "$V1_FILE")"
check "nothing is installed after the cosign refusal" nothing_installed
check "cosign is the pinned v2.6.6 (--new-bundle-format)" lxc "cosign version 2>&1 | grep -qE 'GitVersion: +v2\.6\.6'"

echo "== Installing $V1 (unattended)"
# The test tarballs are built here, so they have no attestation: --skip-provenance (the checks above cover cosign).
# The first install downloads the .NET runtime, PostgreSQL and Claude Code: allow 15 minutes.
install_output="$(installer "--from $V1_FILE --skip-provenance")" || fail "install exits 0"
printf '%s\n' "$install_output"

# Requests from nginx carry the public host name, like the nginx config in deploy/proxmox/README.md (AllowedHosts, INST-4).
web() { from_nginx "curl -s -H 'Host: $HOST' $*"; }
health() { web "-o /tmp/h -w '%{http_code}' http://$LXC_IP:$PORT/health; echo; cat /tmp/h"; }
healthy() {
    local answer; answer="$(health)"
    [ "$(echo "$answer" | head -n 1)" = 200 ] && return 0
    echo "from nginx: $answer"
    lxc "curl -s -w ' %{http_code}' http://127.0.0.1:$PORT/health; echo; systemctl status squirrel-web --no-pager; tail -n 15 /var/log/squirrel/web.log"
    return 1
}
# The detailed /health answer goes only to loopback or an allowed user (SEC-6): read it inside the LXC.
# Output is captured before the match: "cmd | grep -q" under pipefail fails when grep exits before cmd finished writing (SIGPIPE).
health_has() { local answer; answer="$(lxc "curl -s http://127.0.0.1:8080/health")"; [[ "$answer" == *"$1"* ]] || { echo "$answer"; return 1; }; }
anonymous_post_is_401() {
    local headers
    headers="$(web "-D - -o /dev/null -X POST -H 'content-type: application/json' -d '{}' http://$LXC_IP:8080/api/captures")"
    [[ "$headers" == "HTTP/1.1 401"* ]] && ! grep -qi '^location:' <<< "$headers"
}
# D96: the browser user, the doas rule, the three worker.env lines and an executable Browser__Path.
read -r -d '' browser_state <<'EOS' || true
id squirrel-browser >/dev/null &&
[ "$(getent passwd squirrel-browser | cut -d: -f6,7)" = /var/lib/squirrel-browser:/usr/sbin/nologin ] &&
grep -qx 'permit nopass squirrel-worker as squirrel-browser' /etc/doas.conf &&
grep -qx "SQUIRREL_BROWSER_USER='squirrel-browser'" /etc/squirrel/worker.env &&
grep -qx "Browser__Enabled='true'" /etc/squirrel/worker.env &&
p="$(sed -n "s/^Browser__Path='\(.*\)'\$/\1/p" /etc/squirrel/worker.env)" &&
[ -x "$p" ] && [ "$(stat -c %U "$p")" = root ] && [ "$(stat -c %U /usr/local/lib/squirrel/browser/chrome-linux64/chrome)" = root ] &&
[ "$(su -s /bin/sh squirrel-worker -c 'doas -u squirrel-browser id -un')" = squirrel-browser ]
EOS
# Chrome for Testing has no linux arm64 build (D96): there the fallback stays off. The user and the doas rule exist, the rest does not.
browser_label="the browser user, the doas rule, the Browser lines and the binary"
if [ "$rid" = linux-arm64 ]; then
    browser_label="the browser user and the doas rule, and the browser fallback is off (arm64)"
    read -r -d '' browser_state <<'EOS' || true
id squirrel-browser >/dev/null &&
grep -qx 'permit nopass squirrel-worker as squirrel-browser' /etc/doas.conf &&
[ -f /etc/squirrel/worker.env ] && ! grep -qE '^(SQUIRREL_BROWSER_USER|Browser__)' /etc/squirrel/worker.env &&
[ ! -e /usr/local/lib/squirrel/browser/agent-browser ] && [ ! -e /usr/local/lib/squirrel/browser/chrome-linux64 ]
EOS
fi
current_is() { [ "$(lxc "basename \$(readlink /opt/squirrel/current)")" = "$1" ]; }
runs_as() { lxc "[ \"\$(stat -c %U /proc/\$(pgrep -f '^/usr/bin/dotnet /opt/squirrel/current/$1/'))\" = $2 ]"; }
# psql as the services' database role, with the password from the worker env file.
app_sql() { lxc "PGPASSWORD=\$(sed -n \"s/.*Username=squirrel_app;Password=\\([^;]*\\).*/\\1/p\" /etc/squirrel/worker.env) psql -h 127.0.0.1 -U squirrel_app -d squirrel -v ON_ERROR_STOP=1 -tAc '$1' </dev/null"; }
worker_curl() { lxc "su -s /bin/sh squirrel-worker -c 'curl -s -o /dev/null --max-time 5 $1'"; }

echo "== Checks after the install"
own_warnings() { grep '^warning:' <<< "$install_output" | grep -v '^warning: --skip-provenance:\|^warning: no Chrome for Testing build for aarch64' && return 1; return 0; }
check "the fresh install writes no warning of our own" own_warnings
check "the log of a fresh install explains the DbCommand message" grep -q 'A first install: a "Failed executing DbCommand"' <<< "$install_output"
check "the install ends with who can reach the port" grep -q "listens on port 8080 for $NGINX_IP only\.$" <<< "$install_output"
check "the update inside the install gives no end text of its own" fails grep -q 'Everything went well\|to know:' <<< "$install_output"
check "squirrel-web is started" lxc "systemctl is-active squirrel-web"
check "squirrel-worker is started" lxc "systemctl is-active squirrel-worker"
check "postgresql is started" lxc "systemctl is-active postgresql"
check "the web host runs as squirrel" runs_as app squirrel
check "the worker runs as squirrel-worker" runs_as worker squirrel-worker
check "postgres runs as postgres" lxc "ps -eo user,args | grep -v grep | grep 'postgres -D' | grep -q '^postgres '"
check "squirrel has no login shell and no home" lxc "getent passwd squirrel | grep -q ':/var/empty:/usr/sbin/nologin$'"
check "squirrel-worker has no login shell" lxc "getent passwd squirrel-worker | grep -q ':/var/lib/squirrel-worker:/usr/sbin/nologin$'"
check "postgres listens on localhost only" lxc "ss -ltn | grep ':5432 ' | grep -vqE '127.0.0.1:5432|\\[::1\\]:5432' && exit 1 || ss -ltn | grep -q '127.0.0.1:5432'"
health | tail -n 1
lxc "curl -s http://127.0.0.1:8080/health"; echo
# #429: the database is UTF8 with C.UTF-8, although pct exec runs with LANG=C.
pg_sql() { docker exec -i "$LXC" su -s /bin/sh postgres -c "psql -q -v ON_ERROR_STOP=1 -tA -d ${2:-postgres}" <<< "$1"; }
db_enc() { pg_sql "SELECT pg_encoding_to_char(encoding) || '|' || datcollate || '|' || datctype FROM pg_database WHERE datname = 'squirrel'"; }
check "a fresh install creates the database as UTF8 | C.UTF-8 | C.UTF-8 (#429)" [ "$(db_enc)" = 'UTF8|C.UTF-8|C.UTF-8' ]
check "/health is 200 from nginx" healthy
no_setup_port() { lxc "[ ! -e /etc/nftables.d/squirrel-setup.nft ] && ! nft list chain inet filter input | grep -q squirrel-setup"; }
check "with a login and an allowed user the installer opens no setup port" no_setup_port
no_key() { ! grep -q 'Setup is open\|Key:' <<< "$install_output"; }
check "with a login and an allowed user the installer prints no setup key" no_key
check "/health from nginx shows the status only" sh -c "[ \"\$(timeout 60 docker exec $NGINX curl -s -H 'Host: $HOST' http://$LXC_IP:8080/health)\" = '{\"status\":\"healthy\"}' ]"
check "/health: store, queue, migrations, worker and disk healthy" health_has '"checks":{"store":"healthy","queue":"healthy","migrations":"healthy","worker":"healthy","disk":"healthy"}'
check "anonymous POST /api/captures is 401 without Location" anonymous_post_is_401
check "/.auth/me is a null principal" sh -c "timeout 30 docker exec $NGINX curl -s -H 'Host: $HOST' http://$LXC_IP:8080/.auth/me | grep -qx '{\"clientPrincipal\":null}'"
check "a request with another Host header is 400" sh -c "[ \"\$(timeout 30 docker exec $NGINX curl -s -o /dev/null -w '%{http_code}' -H 'Host: evil.example' http://$LXC_IP:8080/health)\" = 400 ]"
check "the firewall blocks another LAN host" sh -c "! timeout 30 docker exec $OTHER curl -s --max-time 5 -o /dev/null http://$LXC_IP:8080/health"
check "nftables has the nginx rule" lxc "nft list chain inet filter input | grep -q 'ip saddr $NGINX_IP tcp dport 8080 accept'"
check "nftables input policy is drop" lxc "nft list chain inet filter input | grep -q 'policy drop'"
check "the LAN host's web server answers nginx (control)" from_nginx "curl -s --max-time 5 http://$OTHER_IP:8081/ | grep -qx lan"
check "egress: the worker cannot reach a LAN host" fails worker_curl "http://$OTHER_IP:8081/"
check "egress: the worker cannot reach the metadata address" fails worker_curl http://169.254.169.254/
check "egress: the worker reaches a public HTTPS site" worker_curl https://archive.ubuntu.com/ubuntu/
# nft 1.1 prints user ids, not names, and "reject with icmpv6" for an IPv6 reject: match the list of the four ids.
check "nftables rejects IPv6 output of the worker" lxc "for u in squirrel-worker squirrel-media squirrel-claude squirrel-browser; do id=\$(id -u \$u); nft list ruleset | grep -E \"skuid \\{[^}]*\\b\$id\\b[^}]*\\} oifname != .lo. (meta nfproto ipv6 reject|reject with icmpv6)\" >/dev/null || exit 1; done"
check "no squirrel_onlink table" fails lxc "nft list ruleset | grep -q squirrel_onlink"
check "egress: DNS works" lxc "getent hosts archive.ubuntu.com"
check "web env file is root:squirrel 0640" lxc "[ \"\$(stat -c '%U:%G %a' /etc/squirrel/squirrel.env)\" = 'root:squirrel 640' ]"
check "worker env file is root:squirrel-worker 0640" lxc "[ \"\$(stat -c '%U:%G %a' /etc/squirrel/worker.env)\" = 'root:squirrel-worker 640' ]"
check "migration env file is root:root 0600" lxc "[ \"\$(stat -c '%U:%G %a' /etc/squirrel/migrate.env)\" = 'root:root 600' ]"
check "env file selects Postgres for store and queue" lxc "grep -q \"^Store__Provider='Postgres'\" /etc/squirrel/squirrel.env && grep -q \"^Queue__Provider='Postgres'\" /etc/squirrel/squirrel.env"
check "only the claude env file has the Claude token" lxc "grep -q test-claude-token /etc/squirrel/claude.env && ! grep -q test-claude-token /etc/squirrel/squirrel.env /etc/squirrel/worker.env /etc/squirrel/migrate.env"
check "claude env file is root:squirrel-claude 0640" lxc "[ \"\$(stat -c '%U:%G %a' /etc/squirrel/claude.env)\" = 'root:squirrel-claude 640' ]"
check "squirrel-try reads the database of the worker" lxc "squirrel-try summarise --item nothing --yes 2>&1 | grep -qx \"There is no item 'nothing'.\""
check "squirrel-try takes a prompt file from /root" lxc "echo x > /root/summarise.page.md && chmod 600 /root/summarise.page.md && squirrel-try summarise --item nothing --prompt /root/summarise.page.md 2>&1 | grep -q 'Prompt file summarise.page.md: '"
check "squirrel-try is for root only" lxc "su -s /bin/sh squirrel-worker -c '/usr/bin/squirrel-try summarise --item nothing' 2>&1 | grep -q 'only root can run squirrel-try'"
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
check "no SSH server package" lxc "! dpkg-query -W -f '\${db:Status-Abbrev}\n' openssh-server dropbear 2>/dev/null | grep -q ^ii"
check "no compiler" lxc "! command -v gcc && ! command -v cc"
check "app folder is read-only for squirrel" lxc "! su -s /bin/sh squirrel -c 'touch /opt/squirrel/current/app/x'"
check "worker folder is read-only for squirrel-worker" lxc "! su -s /bin/sh squirrel-worker -c 'touch /opt/squirrel/current/worker/x'"
check "squirrel cannot read the dumps" lxc "! su -s /bin/sh squirrel -c 'ls /var/backups/squirrel'"
check "postgres needs a password over TCP" lxc "! su -s /bin/sh squirrel -c 'psql -h 127.0.0.1 -U squirrel -c \"select 1\" squirrel </dev/null'"
check "claude-code installed" lxc "claude --version"
check "claude-code runs as squirrel-claude" lxc "su -s /bin/sh squirrel-claude -c 'HOME=/var/lib/squirrel-claude claude --version'"
# D119, D121: the settings key and the root requests, here with the real systemd path unit.
check "the settings key is root:squirrel-settings 0640, readable by both services" lxc "[ \"\$(stat -c '%U:%G %a' /etc/squirrel/settings.key)\" = 'root:squirrel-settings 640' ] && su -s /bin/sh squirrel -c 'cat /etc/squirrel/settings.key >/dev/null' && su -s /bin/sh squirrel-worker -c 'cat /etc/squirrel/settings.key >/dev/null'"
check "a request of the web host is run by the root unit within 10 s" lxc "su -s /bin/sh squirrel -c 'touch /var/lib/squirrel/requests/close-setup' && for i in \$(seq 1 20); do [ -e /var/lib/squirrel/requests/close-setup ] || break; sleep 0.5; done; [ ! -e /var/lib/squirrel/requests/close-setup ] && journalctl -u squirrel-requests.service | grep -q 'Request close-setup' && systemctl is-active squirrel-requests.path"
# D124, D126: squirrel-setup with the real web host command, database and timer. nginx is just a host of the subnet here.
other_direct() { timeout 60 docker exec $OTHER sh -c "curl -s -o /dev/null --max-time 5 http://$LXC_IP:8080/setup"; }
check "before squirrel-setup, another host of the subnet cannot connect" fails other_direct
# The fresh install has an admin from the allow-list, so it asks first.
setup_output="$(timeout 120 docker exec "$LXC" sh -c "echo y | /usr/local/bin/squirrel-setup" 2>&1)" || fail "squirrel-setup exits 0"
setup_key="$(sed -n 's/^ *Key: *\([0-9a-f]\{32\}\)$/\1/p' <<< "$setup_output")"
printf '%s\n' "${setup_output//${setup_key:-nokey}/<key>}" | sed 's/^/      /'
check "squirrel-setup prints a key" test -n "$setup_key"
check "squirrel-setup prints the link with the key on its own line" grep -qx "http://$LXC_IP:8080/setup#key=$setup_key" <<< "$setup_output"
check "after squirrel-setup, another host of the subnet can connect" other_direct
check "the key is in no log file" lxc "! grep -rqs '$setup_key' /var/log && ! journalctl --no-pager | grep -q '$setup_key'"
check "the setup timer runs" lxc "systemctl is-active squirrel-setup-close.timer"
started="$(lxc "systemctl show -p ActiveEnterTimestampMonotonic squirrel-web squirrel-worker nftables")"
lxc "touch -d '25 hours ago' /etc/nftables.d/squirrel-setup.nft"
check "the timer closes a setup port that is 24 hours old" lxc "for i in \$(seq 1 90); do [ -e /etc/nftables.d/squirrel-setup.nft ] || break; sleep 1; done; [ ! -e /etc/nftables.d/squirrel-setup.nft ]"
check "after the timer, another host cannot connect" fails other_direct
services_kept() { [ "$(lxc "systemctl show -p ActiveEnterTimestampMonotonic squirrel-web squirrel-worker nftables")" = "$started" ]; }
check "closing restarted no service" services_kept
claude_sha_first="$(lxc "sha256sum /usr/local/bin/claude")"   # the second installer run must keep this binary (pinned)
check "claude-code is a pinned binary in /usr/local/bin" lxc "[ -x /usr/local/bin/claude ]"
check "claude-code updates disabled" lxc "grep -q DISABLE_UPDATES /etc/claude-code/managed-settings.json"
check "nightly backup and OS update scheduled" lxc "[ -x /etc/cron.daily/squirrel-backup ] && [ -x /etc/cron.daily/squirrel-os-upgrade ] && systemctl is-active cron"
check "ffmpeg and quickjs installed" lxc "ffmpeg -version >/dev/null && /usr/local/bin/qjs --help >/dev/null 2>&1 && dpkg-query -W ffmpeg >/dev/null"
check "yt-dlp installed, signed and run by the nightly cron" lxc "/usr/local/lib/squirrel/ytdlp/yt-dlp --version && [ -x /etc/cron.daily/squirrel-ytdlp-update ]"
check "yt-dlp folder is root-owned and read-only for the worker" lxc "[ \"\$(stat -c %U /usr/local/lib/squirrel/ytdlp)\" = root ] && ! su -s /bin/sh squirrel-worker -c 'touch /usr/local/lib/squirrel/ytdlp/x'"
check "a second squirrel-ytdlp-update finds yt-dlp current" lxc "squirrel-ytdlp-update | grep -q 'is current'"
check "squirrel-status has nothing open" lxc "squirrel-status | grep -qx 'open:     nothing'"
lxc "mv /usr/local/lib/squirrel/ytdlp /root/ytdlp.keep"
media_output="$(lxc "YTDLP_RELEASE_URL=file:///nonexistent bash /usr/local/lib/squirrel/squirrel.sh media 2>&1")" || fail "squirrel.sh media with a failed yt-dlp download exits 0"
check "a failed yt-dlp download gives the warning" grep -qx 'warning: yt-dlp is not installed yet, the nightly job retries' <<< "$media_output"
check "squirrel-status lists the missing yt-dlp" lxc "squirrel-status | grep -q '^open:     yt-dlp is not installed'"
lxc "rm -rf /usr/local/lib/squirrel/ytdlp && mv /root/ytdlp.keep /usr/local/lib/squirrel/ytdlp"
kept_output="$(lxc "YTDLP_RELEASE_URL=file:///nonexistent bash /usr/local/lib/squirrel/squirrel.sh media 2>&1")" || fail "squirrel.sh media with a failed yt-dlp refresh exits 0"
check "a failed yt-dlp refresh says that the installed version stays" grep -qx 'warning: yt-dlp is not refreshed, the installed version stays, the nightly job retries' <<< "$kept_output"
lxc "mkdir -p /var/lib/squirrel-models && echo 'model download failed' > /var/lib/squirrel-models/ggml-small.bin.failed"
check "squirrel-status lists the missing whisper model with its reason" lxc "squirrel-status | grep -qx 'open:     the whisper model is missing (model download failed): the nightly job retries'"
lxc "rm /var/lib/squirrel-models/ggml-small.bin.failed"
# A stub uname stands in for x86_64, so this check runs on arm64 too. /usr/local/sbin is first in the PATH of squirrel.sh.
lxc "printf '#!/bin/sh\necho x86_64\n' > /usr/local/sbin/uname && chmod 0755 /usr/local/sbin/uname; [ ! -e /usr/local/lib/squirrel/browser/chrome ] || mv /usr/local/lib/squirrel/browser/chrome /root/chrome.keep"
check "squirrel-status lists the missing browser on x86_64" lxc "squirrel-status | grep -qx 'open:     the browser is not installed: run bash /usr/local/lib/squirrel/squirrel.sh browser'"
lxc "rm /usr/local/sbin/uname; [ ! -e /root/chrome.keep ] || mv /root/chrome.keep /usr/local/lib/squirrel/browser/chrome"
check "the release has whisper.cpp and the model checksum" lxc "/opt/squirrel/current/whisper/whisper-cli --help >/dev/null 2>&1; [ -x /opt/squirrel/current/whisper/whisper-cli ] && grep -q ggml-small.bin /opt/squirrel/current/whisper/ggml-small.bin.sha256 && command -v squirrel-media-selftest"
check "the fresh install has $browser_label" lxc "$browser_state"
check "the browser self-test is linked" lxc "[ -L /usr/local/bin/squirrel-browser-selftest ]"
check "log folder is root:root 0755" lxc "[ \"\$(stat -c '%U:%G %a' /var/log/squirrel)\" = 'root:root 755' ]"
check "service logs belong to their services" lxc "[ \"\$(stat -c %U /var/log/squirrel/web.log)\" = squirrel ] && [ \"\$(stat -c %U /var/log/squirrel/worker.log)\" = squirrel-worker ]"
check "logrotate config is valid and covers the logs" lxc "logrotate -d /etc/logrotate.d/squirrel 2>&1 | grep -q '/var/log/squirrel/web.log'"
lxc "squirrel-status" || true

echo "== The console opens as root without a login (D912)"
for terminal in $TERMINALS; do check "after the install $terminal is a root shell" root_shell "$terminal"; done
check "the first login shows the version, update and squirrel-status" shown tty1 "Squirrel $V1. Update: update. Status: squirrel-status"
check "root keeps its locked password" root_locked
check "no other account can log in at a terminal" lxc "[ \"\$(grep -c -- '--autologin root' /etc/systemd/system/container-getty@.service.d/squirrel-autologin.conf /etc/systemd/system/console-getty.service.d/squirrel-autologin.conf | grep -c ':1\$')\" = 2 ] && ! awk -F: '\$2 !~ /^[!*]/' /etc/shadow | grep ."
run_tools() { lxc "bash /usr/local/lib/squirrel/squirrel.sh tools /opt/squirrel/current" 2>&1; }
console_state() {
    lxc "for u in $GETTYS; do systemctl show -p MainPID --value \$u; done; stat -c '%n %i %Y' /etc/systemd/system/*getty*.d/* /etc/update-motd.d/60-squirrel; sha256sum /etc/systemd/system/*getty*.d/*"
}
second_run() {
    local before out
    before="$(console_state)"
    out="$(run_tools)" || { echo "$out"; return 1; }
    [ "$before" = "$(console_state)" ] || { echo "$out"; echo "$before"; console_state; return 1; }
}
check "a second run changes nothing and ends no shell" second_run
# Somebody typed a name on tty2 and is at the password question when the step runs.
used_terminal() {
    local out session
    forget_console && asks_a_login || return 1
    type_on tty2 root
    lxc "sleep 3"
    session="$(main_pid container-getty@2)"
    [ "$(lxc "cat /proc/$session/comm")" = login ] || { echo "no session on tty2"; return 1; }
    out="$(run_tools)" || { echo "$out"; return 1; }
    [ "$(main_pid container-getty@2)" = "$session" ] || { echo "the session on tty2 was ended"; return 1; }
}
check "a session that somebody uses is not ended" used_terminal
check "the unused tty1 is a root shell at once" root_shell tty1
check "the unused console is a root shell at once" root_shell console
lxc "kill \$(systemctl show -p MainPID --value container-getty@2)" || fail "the session on tty2 ends"
check "after that session ends tty2 is a root shell" root_shell tty2
# tools_warns: the step fails, tools still exits 0 and says so once.
tools_warns() {
    local out
    out="$(run_tools)" || { echo "$out"; return 1; }
    [ "$(grep -c 'warning: the console of the container still asks for a login' <<< "$out")" = 1 ] || { echo "$out"; return 1; }
}
lxc "d=/etc/systemd/system/console-getty.service.d; mv \$d /root/console-getty.keep && touch \$d"
check "a failed console step gives one warning and goes on" tools_warns
lxc "d=/etc/systemd/system/console-getty.service.d; rm \$d && mv /root/console-getty.keep \$d && systemctl daemon-reload"

echo "== A guest from v0.12.1: no child users, no doas rule, no claude.env, the token in worker.env (SEC-12-05 follow-up)"
# The update of v0.12.1 calls only "tools" and "runtime" of the new script: the old layout must be rebuilt by that path (no children call).
lxc "systemctl stop squirrel-worker; sed -i '/^SQUIRREL_MEDIA_USER=/d;/^SQUIRREL_CLAUDE_USER=/d' /etc/squirrel/worker.env; printf \"SQUIRREL_CLAUDE_TOKEN='test-claude-token'\\nCLAUDE_CODE_OAUTH_TOKEN='test-claude-token'\\n\" >> /etc/squirrel/worker.env; rm -f /etc/squirrel/claude.env /etc/doas.conf; userdel squirrel-media; userdel squirrel-claude; chown squirrel-worker:squirrel-worker /var/lib/squirrel-exchange; groupadd -f --system squirrel-claude; systemctl start squirrel-worker"
check "the old layout has no child users and the token in worker.env" lxc "! id squirrel-media && ! id squirrel-claude && grep -q test-claude-token /etc/squirrel/worker.env && [ ! -e /etc/squirrel/claude.env ]"

echo "== Update to $V2 (data must survive)"
# An item without an owner, as a release before item ownership left it: the worker of the new release queues the owner-backfill job for it (#570).
lxc "su -s /bin/sh postgres -c \"psql -q -v ON_ERROR_STOP=1 squirrel -c \\\"INSERT INTO captures (id, schema_version, url, source_type, status, captured_at, received_at, client) VALUES ('unowned', 2, 'https://example.com/unowned', 'web', 'summarised', now(), now(), 'test')\\\"\""
# A poisoned job: the worker leaves it alone, so it must still be there after the update.
lxc "su -s /bin/sh postgres -c \"psql -q squirrel -c \\\"INSERT INTO queue_jobs (item_id, reason, attempts, poisoned_at) VALUES ('survivor', 'captured', 9, now())\\\"\""
# #753: apt-daily holds the lists lock while the update starts. apt locks with fcntl, so flock(1) would not block it.
docker exec -d "$LXC" perl -MFcntl -e 'open my $f, ">>", "/var/lib/apt/lists/lock" or die; my $l = pack("s s x4 q q l x4", F_WRLCK, 0, 0, 0, 0); fcntl($f, F_SETLK, $l) or die "lock: $!"; open my $m, ">", "/run/apt-lock-held"; sleep 40'
# The release before this one has no console step: its update calls only the `tools` command of the new script.
lxc "sed -i 's/; ensure_console ;;/ ;;/' /usr/local/lib/squirrel/squirrel.sh"
forget_console
check "before the update the installed script has no console step and every terminal asks for a login" sh -c "timeout 30 docker exec $LXC sh -c '! grep -q \"ensure_console ;;\" /usr/local/lib/squirrel/squirrel.sh'"
check "before the update every terminal asks for a login (control)" asks_a_login
check "another process holds the apt lists lock" lxc "for i in \$(seq 1 50); do [ -e /run/apt-lock-held ] && exit 0; sleep 0.2; done; exit 1"
update_output="$(lxc "squirrel-update --from /root/$(basename "$(tarball "$V2")") --skip-provenance" 2>&1)" || fail "squirrel-update exits 0"
printf '%s\n' "$update_output"
check "the update waited for the apt lock and said so" grep -q "Another apt run holds a lock" <<< "$update_output"
check "current release is $V2" current_is "$V2"
check "/health is 200 after the update" healthy
for terminal in $TERMINALS; do check "after an update from a release without it $terminal is a root shell" root_shell "$terminal"; done
check "root keeps its locked password after the update" root_locked
check "no SSH server after the update" lxc "! pgrep sshd && ! dpkg-query -W -f '\${db:Status-Abbrev}\n' openssh-server dropbear 2>/dev/null | grep -q ^ii"
check "after the update: IPv6 reject rule and no squirrel_onlink table" lxc "nft list ruleset | grep -qE 'meta nfproto ipv6 reject|reject with icmpv6' && ! nft list ruleset | grep -q squirrel_onlink"
# The job is done when the item has an owner and no job of the kind is left; a failing job stays in queue_jobs.
backfill_done() {
    local left
    for _ in $(seq 30); do
        left="$(lxc "su -s /bin/sh postgres -c \"psql -tA squirrel -c \\\"SELECT (SELECT count(*) FROM captures WHERE owner_provider IS NULL) || '/' || (SELECT count(*) FROM queue_jobs WHERE kind = 'owner-backfill')\\\"\"")"
        [ "$left" = 0/0 ] && return 0
        sleep 2
    done
    echo "items without an owner / owner-backfill jobs: $left"; lxc "tail -n 15 /var/log/squirrel/worker.log"; return 1
}
check "the owner backfill ran after the update and left no job" backfill_done
check "the update opens no setup port" no_setup_port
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
# Cron runs with env -i and PATH=/usr/bin:/bin: cosign must still be found (the refusal comes from cosign, not "command not found").
cron_refused() { local out; if out="$(lxc "env -i PATH=/usr/bin:/bin /usr/local/bin/squirrel-update --from $V4_FILE 2>&1")"; then echo "$out"; return 1; fi; [[ "$out" == *"has no valid build provenance"* && "$out" != *"command not found"* ]] || { echo "$out"; return 1; }; }
check "squirrel-update finds cosign under the cron PATH" cron_refused
lxc "rm $V4_FILE.sigstore.json"
check "current release is still $V2 after the refusals" current_is "$V2"

# The #342 checks, now on an updated guest.
check "update: the child users, the doas rule and claude.env exist" lxc "id squirrel-media && id squirrel-claude && grep -q 'as squirrel-claude' /etc/doas.conf && [ \"\$(stat -c '%U:%G %a' /etc/squirrel/claude.env)\" = 'root:squirrel-claude 640' ] && [ \"\$(stat -c '%U:%G %a' /var/lib/squirrel-exchange)\" = 'squirrel-worker:squirrel-media 2770' ]"
check "update: only the claude env file has the Claude token" lxc "grep -qx \"CLAUDE_CODE_OAUTH_TOKEN='test-claude-token'\" /etc/squirrel/claude.env && ! grep -q test-claude-token /etc/squirrel/squirrel.env /etc/squirrel/worker.env /etc/squirrel/migrate.env"
check "update: the worker env names the child users and is root:squirrel-worker 0640" lxc "grep -qx \"SQUIRREL_MEDIA_USER='squirrel-media'\" /etc/squirrel/worker.env && grep -qx \"SQUIRREL_CLAUDE_USER='squirrel-claude'\" /etc/squirrel/worker.env && [ \"\$(stat -c '%U:%G %a' /etc/squirrel/worker.env)\" = 'root:squirrel-worker 640' ]"
check "update: the worker has no Claude token in its environment" lxc "! grep -qa CLAUDE_CODE_OAUTH_TOKEN /proc/$(worker_pid)/environ"
for child in squirrel-media squirrel-claude; do
    check "update: $child cannot read worker.env" lxc "! su -s /bin/sh $child -c 'cat /etc/squirrel/worker.env'"
done
check "update: squirrel-claude cannot read the worker environ" lxc "! su -s /bin/sh squirrel-claude -c 'cat /proc/$(worker_pid)/environ'"
check "update: the worker runs a media child as squirrel-media through doas" lxc "[ \"\$(su -s /bin/sh squirrel-worker -c 'doas -u squirrel-media id -un')\" = squirrel-media ]"
check "update: the claude launcher gives the token to the CLI only" lxc "su -s /bin/sh squirrel-worker -c 'doas -u squirrel-claude /usr/local/lib/squirrel/squirrel-claude-run.sh /usr/bin/env' | grep -q CLAUDE_CODE_OAUTH_TOKEN=test-claude-token"
state() { lxc "cat /etc/squirrel/worker.env /etc/squirrel/claude.env /etc/doas.conf; stat -c '%U:%G %a' /etc/squirrel/worker.env /etc/squirrel/claude.env"; }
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
check "the old worker has the Claude token in its environment after the rollback" lxc "su -s /bin/sh squirrel-worker -c 'grep -qa CLAUDE_CODE_OAUTH_TOKEN /proc/$(worker_pid)/environ'"
lxc "mv /root/claude-run.keep /opt/squirrel/releases/$V1/deploy/proxmox/install/squirrel-claude-run.sh"
check "current release is $V1 after the rollback" current_is "$V1"
check "/health is 200 after the rollback" healthy
check "a capture is written and processed after the rollback" rollback_writes
lxc "systemctl restart container-getty@1"
check "after the rollback a new console session is a root shell" root_shell tty1

echo "== Broken update $V3 (must switch back)"
if lxc "squirrel-update --from /root/$(basename "$(tarball "$V3")") --skip-provenance"; then fail "broken update exits non-zero"; else pass "broken update exits non-zero"; fi
check "current release is $V1 after the failed update" current_is "$V1"
check "/health is 200 after the failed update" healthy

echo "== A SQL_ASCII database is converted to UTF8 once (#429)"
# seed_ascii <sql>: replaces "squirrel" by a SQL_ASCII copy of it (the state of a guest from before #429) plus the rows of <sql>.
seed_ascii() {
    lxc "systemctl stop squirrel-web squirrel-worker; su -s /bin/sh postgres -c 'pg_dump -Fc -f /tmp/seed.dump squirrel && dropdb squirrel && createdb -O squirrel -E SQL_ASCII -T template0 --locale=C squirrel && pg_restore --no-owner --role=squirrel -d squirrel /tmp/seed.dump'"
    pg_sql "CREATE TABLE IF NOT EXISTS probe (title text); $1" squirrel
}
probe_rows() { pg_sql "SELECT (SELECT count(*) FROM captures) || '/' || (SELECT count(*) FROM queue_jobs) || '/' || (SELECT count(*) FROM probe)" squirrel; }
seed_ascii "INSERT INTO probe VALUES ('Über café 🐿');"
check "the seeded database is SQL_ASCII" [ "$(db_enc | cut -d '|' -f 1)" = SQL_ASCII ]
rows_before="$(probe_rows)"
lxc "squirrel-update --from /root/$(basename "$(tarball "$V2")") --skip-provenance" || fail "the update that converts the database exits 0"
check "current release is $V2 after the conversion" current_is "$V2"
check "the database is UTF8 | C.UTF-8 | C.UTF-8 after the update" [ "$(db_enc)" = 'UTF8|C.UTF-8|C.UTF-8' ]
check "the row counts are the same after the conversion" [ "$(probe_rows)" = "$rows_before" ]
check "lower(title) folds non-ASCII text after the conversion" [ "$(pg_sql "SELECT lower(title) FROM probe" squirrel)" = 'über café 🐿' ]
check "the old database is kept as squirrel_sqlascii_*" [ "$(pg_sql "SELECT count(*) FROM pg_database WHERE datname LIKE 'squirrel_sqlascii_%' AND pg_encoding_to_char(encoding) = 'SQL_ASCII'")" = 1 ]
check "/health is 200 after the conversion" healthy

# A second update finds a UTF8 database and converts nothing.
lxc "squirrel-rollback" >/dev/null || fail "squirrel-rollback exits 0"
no_conversion() { local out; if out="$(lxc "squirrel-update --from /root/$(basename "$(tarball "$V2")") --skip-provenance 2>&1")" && [[ "$out" != *"Converting the database"* ]]; then return 0; fi; echo "$out"; return 1; }
check "the second update does not convert the database" no_conversion
check "still one squirrel_sqlascii_* database" [ "$(pg_sql "SELECT count(*) FROM pg_database WHERE datname LIKE 'squirrel_sqlascii_%'")" = 1 ]

# A byte sequence that is not UTF-8 stops the conversion; the guest stays on the old database.
lxc "squirrel-rollback" >/dev/null || fail "squirrel-rollback exits 0"
seed_ascii "INSERT INTO probe VALUES (chr(255));"
lxc "systemctl start squirrel-web squirrel-worker"
bad_update() { local out; if out="$(lxc "squirrel-update --from /root/$(basename "$(tarball "$V2")") --skip-provenance 2>&1")"; then echo "$out"; return 1; fi; [[ "$out" == *"conversion of the database to UTF8 failed"* ]] || { echo "$out"; return 1; }; }
check "an update with invalid UTF-8 bytes stops with the conversion error" bad_update
check "the old database is still named squirrel (SQL_ASCII)" [ "$(db_enc | cut -d '|' -f 1)" = SQL_ASCII ]
check "no squirrel_utf8 database is left" [ "$(pg_sql "SELECT count(*) FROM pg_database WHERE datname = 'squirrel_utf8'")" = 0 ]
check "current release is still $V1 after the failed conversion" current_is "$V1"
for _ in $(seq 30); do healthy >/dev/null 2>&1 && break; sleep 2; done
check "/health is 200 after the failed conversion" healthy
pg_sql "DELETE FROM probe WHERE title = chr(255)" squirrel
lxc "squirrel-update --from /root/$(basename "$(tarball "$V2")") --skip-provenance" || fail "the update exits 0 after the bad row is gone"
check "the database is UTF8 after the retry" [ "$(db_enc | cut -d '|' -f 1)" = UTF8 ]
lxc "squirrel-rollback" >/dev/null || fail "squirrel-rollback exits 0"
check "current release is $V1 again" current_is "$V1"

echo "== The update driven by the old script converts the database (#433)"
# The v0.16.1 path: squirrel-update is the OLD script, whose cmd_update has no ensure_utf8_database call and calls only
# `tools` and `runtime` of the new script. The old script here is the current one without that call.
old_script="$(mktemp)"; sed '/^    ensure_utf8_database$/d' deploy/proxmox/install/squirrel.sh > "$old_script"
check "the old script has no conversion call in cmd_update" [ "$(grep -c '^    ensure_utf8_database$' "$old_script")" = 0 ]
seed_ascii "INSERT INTO probe VALUES ('Über café 🐿');"
kept_before="$(pg_sql "SELECT count(*) FROM pg_database WHERE datname LIKE 'squirrel_sqlascii_%'")"
rows_before="$(probe_rows)"
docker cp "$old_script" "$LXC:/usr/local/lib/squirrel/squirrel.sh"
lxc "chmod 0755 /usr/local/lib/squirrel/squirrel.sh; squirrel-update --from /root/$(basename "$(tarball "$V2")") --skip-provenance" || fail "the update driven by the old script exits 0"
check "current release is $V2 after the old-script update" current_is "$V2"
check "the database is UTF8 after the old-script update" [ "$(db_enc)" = 'UTF8|C.UTF-8|C.UTF-8' ]
check "the row counts are the same after the old-script update" [ "$(probe_rows)" = "$rows_before" ]
check "the old database is kept after the old-script update" [ "$(pg_sql "SELECT count(*) FROM pg_database WHERE datname LIKE 'squirrel_sqlascii_%'")" = $((kept_before + 1)) ]
check "squirrel.sh utf8 on a UTF8 database is a no-op" sh -c "out=\$(timeout 120 docker exec $LXC bash /usr/local/lib/squirrel/squirrel.sh utf8 2>&1) && case \"\$out\" in *Converting*) false ;; esac"
lxc "squirrel-rollback" >/dev/null || fail "squirrel-rollback exits 0"

echo "== Second install run: config change only, with the kept installer (idempotent)"
connection() { lxc "grep ^Postgres__ConnectionString= /etc/squirrel/squirrel.env"; }
before="$(connection)"
timeout 600 docker exec "$LXC" sh -c "env SQUIRREL_ALLOWED_USERS=github:42,github:43 SQUIRREL_MS_ACCOUNTS=personal bash /usr/local/lib/squirrel/squirrel-install.sh </dev/null" >/dev/null || fail "second install exits 0"
check "claude-code pinned: the second run keeps the SHA-256 of /usr/local/bin/claude" sh -c "[ \"\$(timeout 30 docker exec $LXC sha256sum /usr/local/bin/claude)\" = \"\$1\" ]" _ "$claude_sha_first"
check "second run keeps the DB password" sh -c "[ \"\$(timeout 30 docker exec $LXC grep ^Postgres__ConnectionString= /etc/squirrel/squirrel.env)\" = \"\$1\" ]" _ "$before"
check "second run applies the new allow-list" lxc "grep -qx \"Auth__AllowedUsers='github:42,github:43'\" /etc/squirrel/squirrel.env"
check "second run writes the Microsoft accounts" lxc "grep -qx \"Auth__Microsoft__Accounts='personal'\" /etc/squirrel/squirrel.env"
check "second run keeps the other values" lxc "grep -qx \"SQUIRREL_GH_CLIENT_ID='test-client-id'\" /etc/squirrel/squirrel.env"
check "the worker env has the Media yt-dlp path, no YouTube__ line and no Media__Enabled (D84)" lxc "grep -qx \"Media__YtDlpPath='/usr/local/lib/squirrel/ytdlp/yt-dlp'\" /etc/squirrel/worker.env && ! grep -q YouTube__ /etc/squirrel/worker.env && ! grep -q Media__Enabled /etc/squirrel/worker.env"
check "the worker env polls lane knowledge and names the owner (D83)" lxc "grep -qx \"Worker__Lanes='default,media,knowledge'\" /etc/squirrel/worker.env && grep -qx \"Knowledge__Owner='github:42'\" /etc/squirrel/worker.env"
check "second run keeps $browser_label" lxc "$browser_state"
check "second run keeps the Claude token" lxc "grep -qx \"CLAUDE_CODE_OAUTH_TOKEN='test-claude-token'\" /etc/squirrel/claude.env"
check "env file is still root:squirrel 0640" lxc "[ \"\$(stat -c '%U:%G %a' /etc/squirrel/squirrel.env)\" = 'root:squirrel 640' ]"
check "/health is 200 after the second run" healthy
check "the queue row is still there" health_has '"queue":{"depth":0,"poisoned":1}'
check "the env file allows the release extension by default" lxc "grep -qx \"Auth__ExtensionOrigins='chrome-extension://meggmfccnnkhiioojonkdoehhjmikmfl'\" /etc/squirrel/squirrel.env"
check "cosign and jq are installed for squirrel-update" lxc "command -v cosign && command -v jq"

echo "== OneDrive__ClientId (#1020): an own id is kept by the installer and an update, and wins over the one of the release"
onedrive_lines() { lxc "grep -h '^OneDrive__ClientId=' /etc/squirrel/squirrel.env /etc/squirrel/worker.env || true"; }
# own_id_is <id>: one line with this id in each of the two env files.
own_id_is() { [ "$(onedrive_lines)" = "OneDrive__ClientId='$1'"$'\n'"OneDrive__ClientId='$1'" ] || { onedrive_lines; return 1; }; }
rerun() { timeout 600 docker exec "$LXC" sh -c "env $1 bash /usr/local/lib/squirrel/squirrel-install.sh </dev/null" 2>&1; }
no_own_id() { [ -z "$(onedrive_lines)" ]; }
check "without an own id the installer writes no OneDrive__ClientId" no_own_id
lxc "echo OneDrive__ClientId=$OWN_ONEDRIVE_ID >> /etc/squirrel/worker.env"
rerun "" >/dev/null || fail "a run with a line added by hand exits 0"
check "a second run keeps a OneDrive__ClientId that was added by hand" own_id_is "$OWN_ONEDRIVE_ID"
rerun "SQUIRREL_ONEDRIVE_CLIENT_ID=$RELEASE_ONEDRIVE_ID" >/dev/null || fail "a run with another id exits 0"
check "SQUIRREL_ONEDRIVE_CLIENT_ID changes the own id" own_id_is "$RELEASE_ONEDRIVE_ID"
rerun "SQUIRREL_ONEDRIVE_CLIENT_ID=$OWN_ONEDRIVE_ID" >/dev/null || fail "a run with the own id exits 0"
rerun "" >/dev/null || fail "a second run exits 0"
check "a second run keeps the own id" own_id_is "$OWN_ONEDRIVE_ID"
id_refused() {
    local before out
    before="$(lxc "sha256sum /etc/squirrel/*")"
    if out="$(rerun "SQUIRREL_ONEDRIVE_CLIENT_ID=not-a-guid")"; then echo "$out"; return 1; fi
    [[ "$out" == *"must be a GUID"* && "$(lxc "sha256sum /etc/squirrel/*")" = "$before" ]] || { echo "$out"; return 1; }
}
check "a client id that is not a GUID stops the installer and changes nothing" id_refused
from_release="$(lxc "basename \$(readlink /opt/squirrel/current)")"
lxc "squirrel-update --from /root/$(basename "$(tarball "$V2")") --skip-provenance" >/dev/null || fail "the update to a release with a client id exits 0"
check "the current release has a client id of its own" lxc "grep -q $RELEASE_ONEDRIVE_ID /opt/squirrel/current/worker/appsettings.json"
check "an update keeps the own id" own_id_is "$OWN_ONEDRIVE_ID"
# An environment variable wins over appsettings.json: each service must have the own id in its environment.
runs_with_own_id() {
    local part
    for part in Squirrel.Api.Web Squirrel.Worker; do
        # Only the user of a process can read its environment in this container.
        lxc "pid=\$(pgrep -f '^/usr/bin/dotnet /opt/squirrel/current/.*/$part.dll') && runuser -u \$(stat -c %U /proc/\$pid) -- cat /proc/\$pid/environ | tr '\\0' '\\n' | grep -qx OneDrive__ClientId=$OWN_ONEDRIVE_ID" || return 1
    done
}
check "the services run with the own id, over the one of the release" runs_with_own_id
if [ "$from_release" != "$V2" ]; then lxc "squirrel-rollback" >/dev/null || fail "squirrel-rollback after the OneDrive checks exits 0"; fi
lxc "sed -i '/^OneDrive__ClientId=/d' /etc/squirrel/squirrel.env /etc/squirrel/worker.env"

echo "== Media on (#415): the pinned model from a local file, a re-run keeps it, a wrong SHA-256 stops, Azure needs no model"
sha_file=/opt/squirrel/current/whisper/ggml-small.bin.sha256
lxc "cp $sha_file /root/sha.keep; echo fake-model > /root/fake-model.bin; sha256sum /root/fake-model.bin | cut -d ' ' -f 1 > $sha_file"
reinstall() { timeout 600 docker exec "$LXC" sh -c "env $1 bash /usr/local/lib/squirrel/squirrel-install.sh </dev/null" >/dev/null; }
reinstall "SQUIRREL_MEDIA=on SQUIRREL_WHISPER_MODEL_URL=file:///root/fake-model.bin" || fail "install with SQUIRREL_MEDIA=on exits 0"
check "SQUIRREL_MEDIA=on writes the three Media lines" lxc "grep -qx \"Media__Enabled='true'\" /etc/squirrel/worker.env && grep -qx \"Media__WhisperPath='/opt/squirrel/current/whisper/whisper-cli'\" /etc/squirrel/worker.env && grep -qx \"Media__WhisperModelPath='/var/lib/squirrel-models/ggml-small.bin'\" /etc/squirrel/worker.env"
check "SQUIRREL_MEDIA=on installs the model" lxc "cmp /root/fake-model.bin /var/lib/squirrel-models/ggml-small.bin"
reinstall "SQUIRREL_ALLOWED_USERS=github:42" || fail "re-run without SQUIRREL_MEDIA exits 0"
check "a re-run without the variable keeps the Microsoft accounts" lxc "grep -qx \"Auth__Microsoft__Accounts='personal'\" /etc/squirrel/squirrel.env"
check "a re-run without the variable keeps the Media lines" lxc "grep -qx \"Media__Enabled='true'\" /etc/squirrel/worker.env && grep -q '^Media__WhisperModelPath=' /etc/squirrel/worker.env"
reinstall "SQUIRREL_MEDIA=off" || fail "SQUIRREL_MEDIA=off exits 0"
check "SQUIRREL_MEDIA=off writes no Media__Enabled" lxc "! grep -q Media__Enabled /etc/squirrel/worker.env"
lxc "rm -f /var/lib/squirrel-models/ggml-small.bin; echo other > /root/bad-model.bin"
if reinstall "SQUIRREL_MEDIA=on SQUIRREL_WHISPER_MODEL_URL=file:///root/bad-model.bin"; then fail "a model with a wrong SHA-256 stops the install"; else pass "a model with a wrong SHA-256 stops the install"; fi
# Only the marker with the reason stays (D129).
check "no model file is left after the wrong SHA-256" lxc "m=/var/lib/squirrel-models/ggml-small.bin; [ ! -e \$m ] && [ ! -e \$m.part ] && [ -s \$m.failed ]"
# Without the marker, the next check sees any file that a download attempt would leave.
lxc "rm -f /var/lib/squirrel-models/ggml-small.bin.failed"
reinstall "SQUIRREL_MEDIA=on SQUIRREL_AZURE_SPEECH_ENDPOINT=https://example.cognitiveservices.azure.com SQUIRREL_AZURE_SPEECH_KEY=test-key SQUIRREL_WHISPER_MODEL_URL=file:///root/bad-model.bin" || fail "Azure Speech with SQUIRREL_MEDIA=on exits 0"
check "Azure Speech with media on: azure-speech transcriber, no model download" lxc "grep -qx \"Media__Enabled='true'\" /etc/squirrel/worker.env && grep -qx \"Media__Transcriber='azure-speech'\" /etc/squirrel/worker.env && ! ls /var/lib/squirrel-models/ggml-small.bin* 2>/dev/null"
lxc "cp /root/sha.keep $sha_file"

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
lxc "apt-get install -y -q busybox >/dev/null"
docker exec -d "$LXC" busybox httpd -f -p 127.0.0.1:8099 -h /srv/fakegh
gh_api="SQUIRREL_GITHUB_API=$API"
check "squirrel-update (latest) refuses a release without .sigstore.json" lxc_refused "sigstore.json is missing" "$gh_api squirrel-update"
check "current release is still $V1" current_is "$V1"
# A guest from before D74: no media packages, no cron file, no yt-dlp. squirrel-update must bring them in.
lxc "sed -i 's/^Media__YtDlpPath=/YouTube__YtDlpPath=/' /etc/squirrel/worker.env"
# The same guest has no browser: no user, no doas rule, no files, no Browser lines (the update of v0.16.3 and older).
lxc "pkill -u squirrel-browser; userdel squirrel-browser; sed -i '/squirrel-browser/d' /etc/doas.conf; rm -rf /usr/local/lib/squirrel/browser /var/lib/squirrel-browser /usr/local/bin/squirrel-browser-selftest; sed -i '/^SQUIRREL_BROWSER_USER=/d;/^Browser__/d' /etc/squirrel/worker.env"
lxc "apt-get remove -y -q ffmpeg >/dev/null; rm -rf /usr/local/bin/qjs /etc/cron.daily/squirrel-ytdlp-update /usr/local/lib/squirrel/ytdlp /usr/local/bin/squirrel-ytdlp-update /usr/local/bin/squirrel-media-selftest"
latest_output="$(lxc "LC_ALL=nl_NL.UTF-8 $gh_api squirrel-update --skip-provenance 2>&1")" || fail "squirrel-update (latest) exits 0"
printf '%s\n' "$latest_output"
ends_with_verdict() { grep -q '^Everything went well\.$\|^Updated\. [0-9]* things\? to know:$' <<< "$latest_output" && [ "$(tail -n 1 <<< "$latest_output")" = "Log: /var/log/squirrel/update.log" ]; }
check "an update ends with what needs attention and names its log" ends_with_verdict
check "a locale that the container does not have gives no perl warning" fails grep -q 'perl: warning' <<< "$latest_output"
check "squirrel-update without --version installs the latest release $V4" current_is "$V4"
check "/health is 200 after the update to the latest release" healthy
check "squirrel-update installs ffmpeg, qjs, gnupg, the cron file, the links and yt-dlp on an old guest" lxc "dpkg-query -W ffmpeg gnupg >/dev/null && [ -x /usr/local/bin/qjs ] && [ -x /etc/cron.daily/squirrel-ytdlp-update ] && [ -L /usr/local/bin/squirrel-media-selftest ] && /usr/local/lib/squirrel/ytdlp/yt-dlp --version"
check "squirrel-update rewrites the old YouTube__YtDlpPath line to one Media__YtDlpPath line (D84)" lxc "[ \"\$(grep -c ^Media__YtDlpPath= /etc/squirrel/worker.env)\" = 1 ] && ! grep -q ^YouTube__YtDlpPath= /etc/squirrel/worker.env"
check "after squirrel-update an old guest has $browser_label (through runtime)" lxc "$browser_state"
if [ "$rid" = linux-arm64 ]; then
    check "squirrel-browser-selftest says that agent-browser is missing" lxc_refused "agent-browser is missing" "squirrel-browser-selftest"
    check "squirrel.sh browser warns that there is no Chrome build and exits 0" lxc "out=\$(bash /usr/local/lib/squirrel/squirrel.sh browser 2>&1) && echo \"\$out\" | grep -q 'the browser fallback stays off'"
    check "the browser fallback is still off after squirrel.sh browser" lxc "$browser_state"
else
    # The output goes to the log: it is the proof of the PR (versions, title, peak RSS, no process left).
    selftest_out="$(lxc "squirrel-browser-selftest" 2>&1)" && selftest_rc=0 || selftest_rc=$?
    echo "--- squirrel-browser-selftest (exit $selftest_rc)"; echo "$selftest_out"; echo "---"
    selftest_ok() { [ "$selftest_rc" = 0 ] && grep -q '^title: *Example Domain' <<< "$selftest_out" && lxc "! pgrep -u squirrel-browser"; }
    check "squirrel-browser-selftest renders a page and leaves no browser process" selftest_ok
    check "a second squirrel.sh browser changes no file" lxc "sha256sum /usr/local/lib/squirrel/browser/agent-browser /usr/local/lib/squirrel/browser/chrome.sha256 > /tmp/b1 && bash /usr/local/lib/squirrel/squirrel.sh browser >/dev/null && sha256sum /usr/local/lib/squirrel/browser/agent-browser /usr/local/lib/squirrel/browser/chrome.sha256 | cmp - /tmp/b1"
    # A wrong checksum stops the install and leaves no binary (fail closed).
    lxc "echo wrong > /root/wrong-browser.bin; rm -f /usr/local/lib/squirrel/browser/agent-browser"
    check "an agent-browser with a wrong SHA-256 stops the install and leaves no binary" lxc "! SQUIRREL_AGENT_BROWSER_URL=file:///root/wrong-browser.bin bash /usr/local/lib/squirrel/squirrel.sh browser && [ ! -e /usr/local/lib/squirrel/browser/agent-browser ]"
    lxc "bash /usr/local/lib/squirrel/squirrel.sh browser >/dev/null"
    lxc "rm -rf /usr/local/lib/squirrel/browser/chrome-linux64 /usr/local/lib/squirrel/browser/chrome.sha256"
    check "a Chrome with a wrong SHA-256 stops the install and leaves no binary" lxc "! SQUIRREL_CHROME_URL=file:///root/wrong-browser.bin bash /usr/local/lib/squirrel/squirrel.sh browser && [ ! -e /usr/local/lib/squirrel/browser/chrome-linux64 ]"
    lxc "bash /usr/local/lib/squirrel/squirrel.sh browser >/dev/null"
    check "the browser is back after the wrong-checksum runs" lxc "$browser_state"
fi
latest_again() { local out; if out="$(lxc "$gh_api squirrel-update 2>&1")" && [[ "$out" == *"already the current release"* && "$out" != *Downloading* ]]; then return 0; fi; echo "$out"; return 1; }
check "squirrel-update on the latest release does nothing (no download)" latest_again
check "squirrel-update --version refuses a release that holds another version" \
    lxc_refused "release v0.0.9-test9 holds version $V1" "$gh_api squirrel-update --version v0.0.9-test9 --skip-provenance"
check "squirrel-update --version refuses a tag without a release" lxc_refused "cannot read the GitHub release 'v9.9.9'" "$gh_api squirrel-update --version v9.9.9"
check "current release is still $V4" current_is "$V4"

echo "== update inside the container (#876): the command of the owner, with the PATH of pct enter and pct exec"
CT_PATH=/sbin:/bin:/usr/sbin:/usr/bin
CT_ENV="env PATH=$CT_PATH SQUIRREL_GITHUB_API=$API"
in_ct() { lxc "$CT_ENV $* 2>&1"; }
ct_services() { lxc "readlink /opt/squirrel/current; systemctl show -p ActiveEnterTimestampMonotonic squirrel-web squirrel-worker"; }
ct_backup() { lxc "ls -1t /var/backups/squirrel | head -n 1"; }
ct_state() { ct_services; ct_backup; }
# refused <message> <command>: the command fails with the message and changes no release, service or backup.
refused() {
    local message="$1" before out; shift
    before="$(ct_state)"
    if out="$(in_ct "$@")"; then echo "$out"; return 1; fi
    [[ "$out" == *"$message"* ]] || { echo "$out"; return 1; }
    [ "$(ct_state)" = "$before" ] || { echo "$out"; echo "the state changed"; return 1; }
}
# The leased job stays until job_done: no worker takes it, and wait-quiet counts it.
job_runs() { pg_sql "INSERT INTO queue_jobs (item_id, reason, attempts, lease_token, visible_at) VALUES ('busy-876', 'captured', 1, gen_random_uuid(), now() + interval '1 hour')" squirrel; }
job_done() { pg_sql "DELETE FROM queue_jobs WHERE item_id = 'busy-876'" squirrel; }
# start_update <settings> <arguments>: update in a session of its own, as in a terminal. Output in /tmp/update.out, exit code in /tmp/update.rc.
start_update() {
    lxc "rm -f /tmp/update.out /tmp/update.rc /tmp/update.pid"
    docker exec -d "$LXC" setsid sh -c "trap : HUP; echo \$\$ > /tmp/update.pid; $CT_ENV $1 update $2 >/tmp/update.out 2>&1; echo \$? > /tmp/update.rc"
}
update_says() { lxc "for i in \$(seq 1200); do grep -q '$1' /tmp/update.out 2>/dev/null && exit 0; sleep 0.1; done; cat /tmp/update.out; exit 1"; }
update_ends() { lxc "for i in \$(seq 1200); do [ -s /tmp/update.rc ] && exit 0; sleep 0.2; done; cat /tmp/update.out; exit 1"; }
update_rc() { lxc "cat /tmp/update.rc"; }
close_terminal() { lxc "kill -s HUP -- -\$(cat /tmp/update.pid)"; }
old_release() { lxc "squirrel-rollback" >/dev/null && current_is "$V1"; }
serve() { docker exec -i "$LXC" sh -c 'cat > /srv/fakegh/repos/droosma/squirrel/releases/latest' <<< "$1"; }
with_bundle() {
    local json name
    json="$(fake_release "v$1" "$1")"; name="$(basename "$(tarball "$1")")"
    printf '%s,{"name":"%s.sigstore.json","browser_download_url":"%s/dl/%s.sigstore.json"}]}' "${json%]\}}" "$name" "$API" "$name"
}
V4_NAME="$(basename "$(tarball "$V4")")"

check "/usr/bin/update is the update command" lxc "[ \"\$(readlink -f /usr/bin/update)\" = /usr/local/lib/squirrel/squirrel.sh ]"
already_current() {
    local before out; before="$(ct_state)"
    lxc "mkdir -p /root/keep"
    out="$(in_ct WORK=/root/keep update)" || { echo "$out"; return 1; }
    lxc "[ -d /root/keep ]" || { echo "a folder from the WORK variable of the caller is gone"; return 1; }
    [[ "$out" == *"release: $V4 -> $V4"* && "$out" == *"already the current release"* && "$out" != *Downloading* && "$(ct_state)" = "$before" ]] || { echo "$out"; return 1; }
}
check "update: already current: exit 0, says so, no download, no backup, no restart" already_current
not_root() { local out; if out="$(timeout 60 docker exec -u nobody "$LXC" env PATH=$CT_PATH update 2>&1)"; then return 1; fi; [[ "$out" == *"only root"* ]] || { echo "$out"; return 1; }; }
check "update: not root: exit 1 with a message" not_root

old_release || fail "back to $V1 before the update cases"
lxc "cp /srv/fakegh/dl/$V4_NAME.sha256 /root/sha.v4 && printf '%064d  $V4_NAME\n' 0 > /srv/fakegh/dl/$V4_NAME.sha256"
check "update: wrong checksum: exit 1, no backup, no restart" refused "checksum mismatch" update
lxc "cp /root/sha.v4 /srv/fakegh/dl/$V4_NAME.sha256"
check "update: missing .sigstore.json: exit 1, no backup, no restart" refused "sigstore.json is missing" update
lxc "cp /root/other-artifact.sigstore.json /srv/fakegh/dl/$V4_NAME.sigstore.json"
serve "$(with_bundle "$V4")"
check "update: wrong .sigstore.json: exit 1, no backup, no restart" refused "has no valid build provenance" update
serve "$(fake_release "v$V4" "$V4")"
check "update: GitHub not reachable: exit 1, says what to do" refused "Check that this server reaches http://127.0.0.1:1 and run update again" SQUIRREL_GITHUB_API=http://127.0.0.1:1 update

job_runs
check "update: a job runs for the whole wait: exit 1, nothing changed" refused "a job still runs (named above): nothing changed" SQUIRREL_QUIET_WAIT=3 update --skip-provenance
names_job() { local out; out="$(in_ct SQUIRREL_QUIET_WAIT=1 update --skip-provenance)" && return 1; [[ "$out" == *"running: pipeline job, queued"* ]] || { echo "$out"; return 1; }; }
check "update: the message names the running job" names_job
job_done
lxc "printf '#!/bin/sh\nexit 1\n' > /usr/local/bin/pg_dump && chmod 0755 /usr/local/bin/pg_dump"
check "update: the backup fails: exit 1, nothing changed" refused "the backup failed: nothing changed" update --skip-provenance
# A job that starts while the backup runs.
docker exec -i "$LXC" sh -c 'cat > /usr/local/bin/pg_dump' <<'STUB'
#!/bin/sh
/usr/bin/pg_dump "$@" || exit 1
psql -q -d squirrel -c "INSERT INTO queue_jobs (item_id, reason, attempts, lease_token, visible_at) VALUES ('busy-876', 'captured', 1, gen_random_uuid(), now() + interval '1 hour')"
STUB
busy_after_backup() {
    local before out; before="$(ct_services)"
    if out="$(in_ct update --skip-provenance)"; then echo "$out"; return 1; fi
    [[ "$out" == *"a job still runs"* && "$(ct_services)" = "$before" ]] || { echo "$out"; return 1; }
}
check "update: a job starts during the backup: exit 1, the release is not changed" busy_after_backup
lxc "rm /usr/local/bin/pg_dump"
job_done
lxc "systemctl stop postgresql"
check "update: the job queue cannot be read: exit 1, nothing changed" refused "cannot check for running jobs" update --skip-provenance
lxc "systemctl start postgresql"
for _ in $(seq 30); do healthy >/dev/null 2>&1 && break; sleep 2; done

job_runs
services_before="$(ct_services)"
start_update SQUIRREL_QUIET_WAIT=120 --skip-provenance
update_says "Waiting until no job runs" || fail "update waits for the job"
close_terminal
update_ends || fail "update ends after SIGHUP before the install"
check "update: SIGHUP before the install: exit 1" [ "$(update_rc)" != 0 ]
check "update: SIGHUP before the install: nothing changed" [ "$(ct_services)" = "$services_before" ]
check "update: SIGHUP before the install: the log says so" lxc "tail -n 3 /var/log/squirrel/update.log | grep -q 'the terminal closed: nothing changed'"
job_done

# The terminal closes while pg_dump writes: the unfinished dump goes away.
docker exec -i "$LXC" sh -c 'cat > /usr/local/bin/pg_dump && chmod 0755 /usr/local/bin/pg_dump' <<'STUB'
#!/bin/sh
for arg; do case "$arg" in --file=*) : > "${arg#--file=}" ;; esac; done
touch /tmp/in-dump
sleep 60
STUB
lxc "rm -f /tmp/in-dump"
start_update SQUIRREL_QUIET_WAIT=3 --skip-provenance
lxc "for i in \$(seq 600); do [ -e /tmp/in-dump ] && exit 0; sleep 0.1; done; cat /tmp/update.out; exit 1" || fail "update starts the backup"
close_terminal
update_ends || fail "update ends after SIGHUP during the backup"
lxc "rm /usr/local/bin/pg_dump"
check "update: SIGHUP during the backup: exit 1" [ "$(update_rc)" != 0 ]
check "update: SIGHUP during the backup: no unfinished dump is left" lxc "! ls /var/backups/squirrel/*.tmp 2>/dev/null"

nobody_reads() {
    local before; before="$(ct_services)"
    lxc "$CT_ENV update --skip-provenance 2>&1 | head -n 1"
    [ "$(ct_services)" = "$before" ] && lxc "tail -n 3 /var/log/squirrel/update.log | grep -q 'nobody reads the output: nothing changed'"
}
check "update: output that nobody reads stops it before the install" nobody_reads

job_runs
start_update SQUIRREL_QUIET_WAIT=120 --skip-provenance
update_says "Waiting until no job runs" || fail "the first update waits for the job"
check "update: a second one at the same time stops with a message" refused "another update is running: nothing changed" update
job_done
update_ends || fail "the first update ends"
check "update: the first of the two ends well" [ "$(update_rc)" = 0 ]
check "update: after the two, $V4 runs" current_is "$V4"
check "/health is 200 after the two updates" healthy

old_release || fail "back to $V1 before the SIGHUP during the install"
start_update SQUIRREL_QUIET_WAIT=120 --skip-provenance
update_says "Installing release" || fail "update starts the install"
close_terminal
update_ends || fail "update ends after SIGHUP during the install"
check "update: SIGHUP during the install: it goes to its end" [ "$(update_rc)" = 0 ]
check "update: SIGHUP during the install: $V4 runs" current_is "$V4"
check "update: SIGHUP during the install: /health is 200" healthy

# Ctrl-C in a terminal (script makes one) while the install grants the database rights through su.
old_release || fail "back to $V1 before the Ctrl-C during the install"
docker exec -i "$LXC" sh -c 'cat > /usr/local/bin/psql && chmod 0755 /usr/local/bin/psql' <<'STUB'
#!/bin/sh
[ "$*" != "-q -v ON_ERROR_STOP=1 -d squirrel" ] || { touch /tmp/in-grant; sleep 5; }
exec /usr/bin/psql "$@"
STUB
lxc "rm -f /tmp/in-grant /tmp/update.rc /tmp/update.tty"
{
    lxc "for i in \$(seq 1200); do [ -e /tmp/in-grant ] && exit 0; sleep 0.2; done; exit 1" && printf '\003'
    update_ends >&2
} | timeout 600 docker exec -i "$LXC" script -qefc "$CT_ENV update --skip-provenance; echo \$? >/tmp/update.rc; stty -a >/tmp/update.tty" /tmp/update.out >/dev/null || true
lxc "rm /usr/local/bin/psql"
check "update: Ctrl-C during the install: it goes to its end" [ "$(update_rc)" = 0 ]
check "update: Ctrl-C during the install: $V4 runs" current_is "$V4"
check "update: Ctrl-C during the install: /health is 200" healthy
check "update: the terminal has its Ctrl-C again after the update" lxc "grep -Eq '(^| )isig' /tmp/update.tty"

# The owner's run, without an argument. The test releases have no attestation: a stub before cosign in PATH stands in for it.
old_release || fail "back to $V1 before the owner's update"
pg_sql "INSERT INTO captures (id, schema_version, url, source_type, status, captured_at, received_at, client) VALUES ('kept-876', 2, 'https://example.com/kept', 'web', 'summarised', now(), now(), 'test')" squirrel
lxc "printf '#!/bin/sh\nexit 0\n' > /usr/local/sbin/cosign && chmod 0755 /usr/local/sbin/cosign"
serve "$(with_bundle "$V4")"
backup_before="$(ct_backup)"
temporary_before="$(lxc "ls -d /tmp/tmp.* 2>/dev/null | wc -l")"
sleep 1   # backup names have a resolution of one second
owner_output="$(in_ct update)" && owner_rc=0 || owner_rc=$?
echo "--- update (exit $owner_rc)"; printf '%s\n' "$owner_output"; echo "---"
lxc "rm /usr/local/sbin/cosign"
serve "$(fake_release "v$V4" "$V4")"
check "update: a newer release, no argument: exit 0" [ "$owner_rc" = 0 ]
check "update: prints the old and the new release" grep -qx "release: $V1 -> $V4" <<< "$owner_output"
check "update: $V4 runs" current_is "$V4"
check "update: /health is 200" healthy
check "update: the item is kept" [ "$(pg_sql "SELECT count(*) FROM captures WHERE id = 'kept-876'" squirrel)" = 1 ]
check "update: a new backup exists" [ "$(ct_backup)" != "$backup_before" ]
check "update: prints the backup file" grep -qx "backup:  /var/backups/squirrel/$(ct_backup)" <<< "$owner_output"
check "update: prints how to go back" grep -qx "go back: /usr/local/bin/squirrel-rollback" <<< "$owner_output"
check "update: no temporary folder is left" [ "$(lxc "ls -d /tmp/tmp.* 2>/dev/null | wc -l")" = "$temporary_before" ]
check "update: the output is in update.log" lxc "grep -qx 'release: $V1 -> $V4' /var/log/squirrel/update.log && grep -qx 'go back: /usr/local/bin/squirrel-rollback' /var/log/squirrel/update.log"
check "update: update.log holds no secret" lxc "! grep -qE 'test-claude-token|test-client-secret|Password=' /var/log/squirrel/update.log"

go_back="$(sed -n 's/^go back: //p' <<< "$owner_output")"
printed_way_back() { in_ct "$go_back" && current_is "$1"; }
check "update: the printed way back works with the PATH of pct enter and pct exec" printed_way_back "$V1"
check "update: the same command goes forward again" printed_way_back "$V4"

lxc "cp /root/$(basename "$(tarball "$V3")") /root/$(basename "$(tarball "$V3")").sha256 /srv/fakegh/dl/"
serve "$(fake_release "v$V3" "$V3")"
not_healthy() { local out; if out="$(in_ct update --skip-provenance)"; then echo "$out"; return 1; fi; [[ "$out" == *"release $V3 is not healthy, switching back to $V4"* ]] || { echo "$out"; return 1; }; }
check "update: the newest release is not healthy: exit 1" not_healthy
check "update: the old release runs" current_is "$V4"
check "update: /health is 200 after the way back" healthy
serve "$(fake_release "v$V4" "$V4")"

echo "== update from the app (#878): the web host leaves the file 'update'"
requests=/var/lib/squirrel/requests
state_file=/var/lib/squirrel/update-state.json
as_web() { lxc "su -s /bin/sh squirrel -c '$1'"; }
# state_has <jq filter>: waits until the state file matches.
state_has() { lxc "for i in \$(seq 1200); do jq -e '$1' $state_file >/dev/null 2>&1 && exit 0; sleep 0.2; done; cat $state_file; journalctl -u squirrel-app-update --no-pager | tail -n 20; exit 1"; }
request_gone() { lxc "for i in \$(seq 200); do [ ! -e $requests/$1 ] && [ ! -L $requests/$1 ] && exit 0; sleep 0.1; done; ls -l $requests; exit 1"; }
app_unit_ends() { lxc "for i in \$(seq 600); do systemctl is-active --quiet squirrel-app-update || exit 0; sleep 0.2; done; exit 1"; }
web_started() { lxc "systemctl show -p ActiveEnterTimestampMonotonic --value squirrel-web"; }
unit_starts() { lxc "journalctl --no-pager | grep -c 'Started squirrel-app-update' || true"; }
lxc "printf '#!/bin/sh\nexit 0\n' > /usr/local/sbin/cosign && chmod 0755 /usr/local/sbin/cosign"
lxc "systemctl set-environment SQUIRREL_GITHUB_API=$API SQUIRREL_QUIET_WAIT=120"
old_release || fail "back to $V1 before the update from the app"
serve "$(with_bundle "$V4")"
lxc "rm -f $state_file"
job_runs
as_web "touch $requests/update"
lxc "for i in \$(seq 1200); do journalctl -u squirrel-app-update --no-pager | grep -q 'Waiting until no job runs' && exit 0; sleep 0.1; done; exit 1" || fail "the app update waits for the job"
lxc "systemctl stop squirrel-app-update"
check "app update: a unit that is stopped while the update waits ends as failed" state_has ".state == \"failed\" and .from == \"$V1\" and .to == \"$V4\""
check "app update: the stopped update changed nothing" current_is "$V1"
job_done
lxc "rm -f $state_file"
web_before="$(web_started)"
starts_before="$(unit_starts)"
job_runs
as_web "touch $requests/update"
check "app update: the state is running while the update waits" state_has ".state == \"running\" and .from == \"$V1\" and .to == \"$V4\""
check "app update: the request is removed" request_gone update
check "app update: it runs in a unit of its own" lxc "systemctl is-active squirrel-app-update"
check "app update: pid and start name the running process, as the web user sees it" as_web "pid=\$(jq .pid $state_file); set -- \$(sed \"s/.*) //\" /proc/\$pid/stat); [ \${20} = \$(jq .start $state_file) ]"
as_web "touch $requests/update"
check "app update: a second request is removed" request_gone update
check "app update: a second request starts nothing" [ "$(unit_starts)" = "$((starts_before + 1))" ]
job_done
check "app update: the state ends as done" state_has ".state == \"done\" and .from == \"$V1\" and .to == \"$V4\" and .message == null"
app_unit_ends || fail "the app update unit ends"
check "app update: $V4 runs" current_is "$V4"
check "app update: the web host was restarted while it ran" [ "$(web_started)" != "$web_before" ]
check "app update: /health is 200" healthy
check "app update: the web user can read the state file and not change it" as_web "cat $state_file >/dev/null && ! (echo x >> $state_file) 2>/dev/null && ! rm -f $state_file 2>/dev/null"
check "app update: no secret in the state file" lxc "! grep -qE 'test-claude-token|test-client-secret|Password=' $state_file"
echo "--- state after a good update"; lxc "cat $state_file"

lxc "cp /root/other-artifact.sigstore.json /srv/fakegh/dl/$(basename "$(tarball "$V3")").sigstore.json"
serve "$(with_bundle "$V3")"
# The content names another version and source: root does not read it.
as_web "echo \"$V1 http://127.0.0.1:1\" > $requests/update"
check "app update: an unhealthy newest release ends as failed, whatever the file holds" state_has ".state == \"failed\" and .from == \"$V4\" and .to == \"$V3\" and (.message | contains(\"update to $V3 failed\"))"
app_unit_ends || fail "the failed app update unit ends"
check "app update: the old release runs" current_is "$V4"
check "app update: /health is 200 after the failure" healthy
echo "--- state after a failed update"; lxc "cat $state_file"

state_before="$(lxc "cat $state_file")"
starts_before="$(unit_starts)"
as_web "ln -s /etc/hostname $requests/update; touch $requests/update-now"
check "app update: a link and another name are removed" lxc "for i in \$(seq 100); do [ -z \"\$(ls -A $requests)\" ] && exit 0; sleep 0.1; done; exit 1"
check "app update: a link and another name start nothing" [ "$(unit_starts) $(lxc "cat $state_file")" = "$starts_before $state_before" ]

lxc "printf '#!/bin/sh\nexit 1\n' > /usr/local/sbin/systemd-run && chmod 0755 /usr/local/sbin/systemd-run"
as_web "touch $requests/update"
check "app update: a unit that cannot start ends as failed" state_has '.state == "failed" and (.message | contains("could not start"))'
lxc "rm /usr/local/sbin/systemd-run /usr/local/sbin/cosign; systemctl unset-environment SQUIRREL_GITHUB_API SQUIRREL_QUIET_WAIT; systemctl reset-failed"
serve "$(fake_release "v$V4" "$V4")"

echo "== Nightly OS update with a changed package (D33, D70)"
# libicu74 goes back to the noble release version (it stays in the archive). squirrel-os-upgrade must upgrade it, restart
# PostgreSQL (the postmaster gets a new pid), refresh the collations and pass the health gate.
lxc "apt-get install -y -q --allow-downgrades libicu74=74.2-1ubuntu3 >/dev/null"
check "libicu74 is the older release version before the OS update" lxc "dpkg-query -W -f '\${Version}' libicu74 | grep -qx 74.2-1ubuntu3"
before_pid="$(lxc "pgrep -o -f 'postgres -D'")"
lxc "squirrel-os-upgrade" || fail "squirrel-os-upgrade with a changed package exits 0"
check "libicu74 is upgraded" lxc "! dpkg-query -W -f '\${Version}' libicu74 | grep -qx 74.2-1ubuntu3"
check "PostgreSQL was restarted (the postmaster has a new pid)" test "$before_pid" != "$(lxc "pgrep -o -f 'postgres -D'")"
check "a NEW psql connection works" lxc "[ \"\$(su -s /bin/sh postgres -c \"psql -d squirrel -Atc 'SELECT 1' 2>&1\")\" = 1 ]"
check "datcollversion equals the OS collation version for all databases" lxc "[ \"\$(su -s /bin/sh postgres -c \"psql -d squirrel -Atc 'SELECT count(*) FROM pg_database WHERE datallowconn AND datcollversion IS DISTINCT FROM pg_database_collation_actual_version(oid)'\")\" = 0 ]"
check "/health is 200 after the OS update" healthy
check "/health: store, queue, migrations, worker and disk healthy after the OS update" health_has '"checks":{"store":"healthy","queue":"healthy","migrations":"healthy","worker":"healthy","disk":"healthy"}'
no_mismatch_warning() { local out; out="$(lxc "su -s /bin/sh postgres -c \"psql -d squirrel -Atc 'SELECT 1' 2>&1\"")"; [[ "$out" != *"collation version mismatch"* ]]; }
check "no collation version mismatch warning" no_mismatch_warning
second_runtime_is_idle() {
    local out
    if out="$(lxc "squirrel-os-upgrade 2>&1")" && [[ "$out" == *"No package changed"* && "$out" != *"restarting postgresql"* && "$out" != *"reindexing"* ]]; then return 0; fi
    echo "$out"
    return 1
}
check "a second run does nothing for the OS and the collations" second_runtime_is_idle

echo "== Failure control: the health check can fail"
lxc "systemctl stop squirrel-web"
check "healthy fails while squirrel-web is stopped" fails healthy
lxc "systemctl start squirrel-web"
for _ in $(seq 30); do healthy >/dev/null 2>&1 && break; sleep 2; done
check "healthy passes again after squirrel-web starts" healthy

echo "== squirrel-export (#880): one file with the whole server, protected with a password"
password='correct-horse-880'
pg_sql "INSERT INTO users (provider, user_id, role, status, created_at) VALUES ('github', '43', 'member', 'active', now())" squirrel
pg_sql "INSERT INTO topics (id, provider, user_id, name, name_key, kind, state, created_at, updated_at) VALUES ('topic-880', 'github', '42', 'Export', 'export-880', 'topic', 'active', now(), now())" squirrel
pg_sql "INSERT INTO researches (id, owner_provider, owner_user_id, topic_id, question, status, stopped, citations, run_queued, run_again, created_at) VALUES ('research-880', 'github', '42', 'topic-880', 'Does it move?', 'done', false, '[]', false, false, now())" squirrel
pg_sql "INSERT INTO instance_settings (name, data, updated_at) VALUES ('test.export', '\\x0880', now())" squirrel
pg_sql "INSERT INTO onedrive_connections (owner_provider, owner_user_id, account_id, account_name, token, saved_at, waiting) VALUES ('github', '42', 'tid:oid', 'export', '\\x0880', now(), 0)" squirrel
pg_sql "INSERT INTO vault_notes (owner_provider, owner_user_id, account_id, node_type, node_id, folder, name, name_key, format, state, looked_since_gone, not_there) VALUES ('github', '42', 'tid:oid', 'link', 'note-880', 'Links', 'Moves', 'MOVES', 1, 'synced', false, false)" squirrel
rows() { pg_sql "SELECT count(*) FROM $1" squirrel; }
# export_run <password> <command>: as pct exec without a terminal, the password on standard input.
export_run() { printf '%s\n' "$1" | timeout 300 docker exec -i "$LXC" env PATH=$CT_PATH sh -c "$2" 2>&1; }
no_leftovers() { lxc "[ -z \"\$(ls -d /var/tmp/squirrel-export.* 2>/dev/null)\" ] && [ -z \"\$(find / -xdev -name '.squirrel-export.*' 2>/dev/null)\$(find /mnt/full -name '.squirrel-export.*')\" ]"; }
# export_refused <message> <password> <command> <target>: exit 1 with the message, no file at the target, no half file and no working folder.
export_refused() {
    local out rc=0
    out="$(export_run "$2" "$3")" || rc=$?
    if [ "$rc" = 1 ] && [[ "$out" == *"$1"* && "$out" != *"$password"* ]] && lxc "[ ! -e $4 ]" && no_leftovers; then return 0; fi
    echo "exit $rc: $out"; return 1
}
secrets="$password|test-claude-token|test-client-secret|test-key|Password="

# gpg is replaced by a recorder: the arguments and the environment of every process while the export holds the password.
docker exec -i "$LXC" sh -c 'cat > /usr/local/sbin/gpg && chmod 0755 /usr/local/sbin/gpg' <<'STUB'
#!/bin/sh
ps axeww -o args= > /root/ps.txt
exec /usr/bin/gpg "$@"
STUB
# Lines added by hand, without quotes and with double quotes: the last line of a name counts, as for systemd.
lxc "echo 'Auth__ExtensionOrigins=moz-extension://by-hand' >> /etc/squirrel/squirrel.env && echo 'Knowledge__Owner=\"github:43\"' >> /etc/squirrel/worker.env"
export_output="$(export_run "$password" squirrel-export)" && export_rc=0 || export_rc=$?
lxc "rm /usr/local/sbin/gpg; sed -s -i '\$d' /etc/squirrel/squirrel.env /etc/squirrel/worker.env"
echo "--- squirrel-export (exit $export_rc)"; printf '%s\n' "$export_output"; echo "---"
file="$(sed -n 's/^Export:   \([^ ]*\) .*/\1/p' <<< "$export_output")"
check "export: exit 0 under the PATH of pct enter and pct exec" [ "$export_rc" = 0 ]
check "export: the default name" grep -qE '^/root/squirrel-[0-9]{8}-[0-9]{6}\.squirrel$' <<< "$file"
check "export: the file is root's with mode 0600" lxc "[ \"\$(stat -c '%U %a' $file)\" = 'root 600' ]"
check "export: prints the line for the host" grep -qx "pct pull <ctid> $file $file" <<< "$export_output"
check "export: says that the file holds secrets" grep -q "The file holds secrets" <<< "$export_output"
check "export: the output holds no secret" fails grep -qE "$secrets" <<< "$export_output"
check "export: the process list was recorded while the export ran" lxc "grep -q 'squirrel-export' /root/ps.txt"
check "export: no secret in the arguments or environments of the processes" lxc "! grep -qE '$secrets' /root/ps.txt"
check "export: no secret in the logs" lxc "! grep -rqsE '$password' /var/log && ! journalctl --no-pager | grep -qE '$password'"
check "export: no half file and no working folder" no_leftovers

check "export: nothing is readable in the file" lxc "! grep -qaE 'manifest.json|database.dump|settings.key|files.env|PGDMP|test-client-secret|test-claude-token' $file"
decrypt() { export_run "$1" "rm -rf /root/opened && mkdir /root/opened && gpg --batch --quiet --no-symkey-cache --pinentry-mode loopback --passphrase-fd 0 --decrypt $2 > /root/opened/export.tar"; }
check "export: a wrong password is refused" fails decrypt wrong-horse-880 "$file"
check "export: a wrong password gives nothing" lxc "[ ! -s /root/opened/export.tar ]"
check "export: a changed file is refused" sh -c "timeout 60 docker exec $LXC sh -c 'cp $file /root/changed && printf X | dd of=/root/changed bs=1 seek=\$((\$(stat -c %s /root/changed) / 2)) conv=notrunc 2>/dev/null && ! cmp -s $file /root/changed'"
check "export: the changed file does not decrypt" fails decrypt "$password" /root/changed
check "export: the password opens it" decrypt "$password" "$file"
check "export: the tar holds the four parts and nothing else" lxc "[ \"\$(tar -tf /root/opened/export.tar | sort | tr '\n' ' ')\" = 'database.dump files.env manifest.json settings.key ' ] && tar -C /root/opened -xf /root/opened/export.tar"
manifest() { lxc "jq -r '$1' /root/opened/manifest.json"; }
migration="$(pg_sql 'SELECT max(migration_id COLLATE "C") FROM "__EFMigrationsHistory"' squirrel)"
check "export: manifest format, version and last migration" [ "$(manifest '"\(.format) \(.version) \(.lastMigration)"')" = "1 $(lxc "basename \$(readlink /opt/squirrel/current)") $migration" ]
check "export: manifest time" grep -qE '^20[0-9]{2}-[0-9]{2}-[0-9]{2}T[0-9:]{8}Z$' <<< "$(manifest .time)"
numbers="$(rows captures) $(rows topics) $(rows users) $(rows researches)"
check "export: the data has items, two users and a research" sh -c "set -- $numbers; [ \$1 -gt 0 ] && [ \$2 -gt 0 ] && [ \$3 = 2 ] && [ \$4 = 1 ]"
check "export: the manifest numbers are those of the database ($numbers)" [ "$(manifest '"\(.items) \(.topics) \(.users) \(.research)"')" = "$numbers" ]
check "export: the printed numbers are those of the manifest" [ "$(sed -n 's/^\(Items\|Topics\|Users\|Research\): *//p' <<< "$export_output" | tr '\n' ' ')" = "$numbers " ]
check "export: the settings key is the key of the server" lxc "cmp /root/opened/settings.key /etc/squirrel/settings.key"
check "export: the dump is a custom format dump with the saved setting" lxc "pg_restore --data-only --table=instance_settings -f - /root/opened/database.dump | grep -q '^test.export'"
check "export: the dump keeps the written notes" lxc "pg_restore --data-only --table=vault_notes -f - /root/opened/database.dump | grep -q 'note-880'"
check "export: the dump has no OneDrive connection and no token" lxc "! pg_restore --data-only --table=onedrive_connections -f - /root/opened/database.dump | grep -q 'tid:oid'"
expected_values="SQUIRREL_HOSTNAME='$HOST'
Auth__Microsoft__Accounts='personal'
Auth__GitHub__ClientId='test-client-id'
Auth__GitHub__ClientSecret='test-client-secret'
Auth__AllowedUsers='github:42'
Auth__ExtensionOrigins='moz-extension://by-hand'
Knowledge__Owner='github:43'
CLAUDE_CODE_OAUTH_TOKEN='test-claude-token'
Media__Enabled='true'
Media__Transcriber='azure-speech'
Media__AzureSpeech__Endpoint='https://example.cognitiveservices.azure.com'
Media__AzureSpeech__Key='test-key'"
check "export: files.env holds the values that are set, and no other name" [ "$(lxc 'cat /root/opened/files.env')" = "$expected_values" ]
echo "--- names in files.env"; lxc "cut -d = -f 1 /root/opened/files.env"; echo "---"
lxc "rm -rf /root/opened /root/changed /root/ps.txt"

# The printed line, as the host runs it: pct pull copies the path of the container to the same path on the host.
pulled="$(mktemp -d)"
docker cp "$LXC:$file" "$pulled/export"
check "export: the printed file path can be copied out" [ "$(sha256sum < "$pulled/export" | cut -d ' ' -f 1)" = "$(lxc "sha256sum $file" | cut -d ' ' -f 1)" ]
rm -rf "$pulled"

sha="$(lxc "sha256sum $file")"
check "export: an existing file is refused" export_refused "exists: nothing is overwritten" "$password" "squirrel-export $file" /root/absent
check "export: the existing file is unchanged" [ "$(lxc "sha256sum $file")" = "$sha" ]
# The pg_dump stub runs as postgres: the file that appears is in /tmp, which it can write.
target=/tmp/refused.squirrel
docker exec -i "$LXC" sh -c 'cat > /usr/local/bin/pg_dump && chmod 0755 /usr/local/bin/pg_dump' <<STUB
#!/bin/sh
echo other > $target
exec /usr/bin/pg_dump "\$@"
STUB
late_file() { local out rc=0; out="$(export_run "$password" "squirrel-export $target")" || rc=$?; if [ "$rc" = 1 ] && [[ "$out" == *"cannot create $target"* ]] && lxc "[ \"\$(cat $target)\" = other ]" && no_leftovers; then return 0; fi; echo "exit $rc: $out"; return 1; }
check "export: a file that appears during the run is not overwritten" late_file
lxc "rm /usr/local/bin/pg_dump $target"
target=/root/refused.squirrel
check "export: a short password is refused" export_refused "at least 12 characters" elevenchars "squirrel-export $target" $target
check "export: eleven characters of two bytes each are short" export_refused "at least 12 characters" ééééééééééé "squirrel-export $target" $target
check "export: no standard input is refused" export_refused "no password on standard input" "" "squirrel-export $target </dev/null" $target
check "export: a folder that does not exist is refused" export_refused "/root/no-such is not a folder" "$password" "squirrel-export /root/no-such/x" /root/no-such
check "export: an unknown option gives the usage" export_refused "usage: squirrel-export [<file>]" "$password" "squirrel-export --force" /root/--force
not_root_export() { local out rc=0; out="$(timeout 60 docker exec -u nobody "$LXC" env PATH=$CT_PATH squirrel-export 2>&1)" || rc=$?; if [ "$rc" = 1 ] && [[ "$out" == *"only root can export"* ]]; then return 0; fi; echo "exit $rc: $out"; return 1; }
check "export: not root: exit 1 with a message" not_root_export
lxc "mv /etc/squirrel/settings.key /root/settings.key.away"
check "export: without the settings key: exit 1" export_refused "settings.key is missing" "$password" "squirrel-export $target" $target
lxc "mv /root/settings.key.away /etc/squirrel/settings.key"

check "export: a disk without enough free space: exit 1" export_refused "not enough free disk space in /mnt/full" "$password" "squirrel-export /mnt/full/x" /mnt/full/x
# df promises space that the disk does not have, so the write itself meets the full disk.
lxc "printf '#!/bin/sh\necho header\necho fs 1 1 999999999999\n' > /usr/local/sbin/df && chmod 0755 /usr/local/sbin/df && dd if=/dev/zero of=/mnt/full/filler bs=1k count=60 2>/dev/null"
check "export: the disk fills during the write: exit 1, no half file" export_refused "cannot write the export" "$password" "squirrel-export /mnt/full/x" /mnt/full/x
lxc "rm /usr/local/sbin/df /mnt/full/filler"
lxc "printf '#!/bin/sh\nexit 1\n' > /usr/local/bin/pg_dump && chmod 0755 /usr/local/bin/pg_dump"
check "export: the dump fails: exit 1" export_refused "the database dump failed" "$password" "squirrel-export $target" $target
lxc "rm /usr/local/bin/pg_dump"
lxc "systemctl stop postgresql"
check "export: a stopped database: exit 1" export_refused "cannot read the database" "$password" "squirrel-export $target" $target
lxc "systemctl start postgresql squirrel-web squirrel-worker"

# A terminal (script makes one). terminal <command> <step>...: runs the steps, which type into it. Output in /tmp/tty.out, exit code in /tmp/tty.rc.
terminal() {
    local command="$1"; shift
    lxc "rm -f /tmp/tty.out /tmp/tty.rc /tmp/tty.stty /tmp/in-dump"
    { local step; for step in "$@"; do eval "$step"; done; lxc "for i in \$(seq 600); do [ -s /tmp/tty.stty ] && exit 0; sleep 0.1; done" >&2; } \
        | timeout 300 docker exec -i "$LXC" script -qefc "trap : INT; env PATH=$CT_PATH $command; echo \$? >/tmp/tty.rc; stty -a >/tmp/tty.stty" /tmp/tty.out >/dev/null || true
}
prompt() { lxc "for i in \$(seq 600); do grep -q '$1' /tmp/tty.out 2>/dev/null && exit 0; sleep 0.1; done; cat /tmp/tty.out; exit 1" >&2 && sleep 0.5; }
tty_ended() { if [ "$(lxc 'cat /tmp/tty.rc')" = "$1" ] && lxc "grep -Eq '(^| )echo( |\$)' /tmp/tty.stty"; then return 0; fi; lxc "cat /tmp/tty.out"; return 1; }
terminal "squirrel-export /root/typed.squirrel" "prompt 'at least 12' && printf '$password\r'" "prompt 'again' && printf '$password\r'"
check "export: on a terminal it asks twice and writes the file" tty_ended 0
check "export: the typed password opens the file" decrypt "$password" /root/typed.squirrel
check "export: the typed password is not shown" lxc "! grep -q '$password' /tmp/tty.out"
terminal "squirrel-export $target" "prompt 'at least 12' && printf '$password\r'" "prompt 'again' && printf 'other-horse-880\r'"
check "export: two different passwords: exit 1" tty_ended 1
check "export: two different passwords: says so, no file" lxc "grep -q 'the two passwords differ' /tmp/tty.out && [ ! -e $target ]"
terminal "squirrel-export $target" "prompt 'at least 12' && printf '\003'"
check "export: Ctrl-C at the password: exit 1 and the terminal echoes again" tty_ended 1
docker exec -i "$LXC" sh -c 'cat > /usr/local/bin/pg_dump && chmod 0755 /usr/local/bin/pg_dump' <<'STUB'
#!/bin/sh
echo half
touch /tmp/in-dump
exec sleep 60
STUB
terminal "squirrel-export $target" "prompt 'at least 12' && printf '$password\r'" "prompt 'again' && printf '$password\r'" \
    "lxc 'for i in \$(seq 600); do [ -e /tmp/in-dump ] && exit 0; sleep 0.1; done; exit 1' >&2 && printf '\003'"
lxc "rm /usr/local/bin/pg_dump"
check "export: Ctrl-C during the run: exit 1" tty_ended 1
check "export: Ctrl-C during the run: no file and no working folder" lxc "[ -e /tmp/in-dump ] && [ ! -e $target ]"
check "export: Ctrl-C during the run: nothing left" no_leftovers
check "export: squirrel-web runs on" lxc "systemctl is-active squirrel-web"
lxc "rm -rf /root/opened /root/typed.squirrel $file /tmp/tty.out /tmp/tty.rc /tmp/tty.stty"

echo "== An install without any SQUIRREL_* login or host name ends with the setup link and key"
docker rm -f "$LXC" >/dev/null
start_lxc
prepare_lxc >/dev/null
install_env=""
install_output="$(installer "--from $V1_FILE --skip-provenance")" || fail "the install without a login exits 0"
setup_key="$(sed -n 's/^ *Key: *\([0-9a-f]\{32\}\)$/\1/p' <<< "$install_output")"
echo "--- the last lines of the install"
printf '%s\n' "${install_output//${setup_key:-nokey}/<key>}" | tail -n 8
echo "---"
check "the output has the link with the key on its own line" grep -qx "http://$LXC_IP:8080/setup#key=$setup_key" <<< "$(tail -n 6 <<< "$install_output")"
check "without an nginx address the install says that nobody gets in yet" grep -q 'listens on port 8080 for nobody until the nginx address is set in setup\.$' <<< "$install_output"
check "the output ends with the key" test -n "$setup_key" -a "$(tail -n 1 <<< "$install_output" | tr -d ' ')" = "Key:$setup_key"
check "squirrel-web and squirrel-worker are healthy" health_has '"checks":{"store":"healthy","queue":"healthy","migrations":"healthy","worker":"healthy","disk":"healthy"}'
check "AllowedHosts is * without a host name" lxc "grep -qx \"AllowedHosts='\*'\" /etc/squirrel/squirrel.env"
check "no login and no allow-list in the files" lxc "! grep -qE '^(Auth__AllowedUsers|Auth__GitHub__|Auth__Microsoft__|SQUIRREL_HOSTNAME)' /etc/squirrel/squirrel.env"
nginx_rule() { lxc "nft list chain inet filter input | grep -c 'nginx to squirrel-web'" | grep -qx "$1"; }
check "without an nginx address: no nginx rule and no known proxy" lxc "! nft list chain inet filter input | grep -q 'nginx to squirrel-web' && ! grep -qE '^(SQUIRREL_NGINX_IP|ReverseProxy__)' /etc/squirrel/squirrel.env"
check "without an nginx address: the port is open for the home network only" lxc "[ \"\$(nft list chain inet filter input | grep -c 'dport 8080')\" = 1 ] && nft list chain inet filter input | grep -q 'ip saddr ${LXC_IP%.*}.0/24 tcp dport 8080 accept comment \"squirrel-setup\"'"

# The walk of the setup page, from a host of the subnet, by the IP address of the server.
# setup_curl <curl args>: prints the body and, on the last line, the status.
setup_curl() { timeout 60 docker exec $OTHER curl -s --max-time 20 -b /tmp/jar -c /tmp/jar -w '\n%{http_code}' "$@"; }
json=(-H 'content-type: application/json')
answers() { # answers <status> <curl args>
    local status="$1" out; shift
    out="$(setup_curl "$@")" || { echo "$out"; return 1; }
    echo "$out"
    [ "$(tail -n 1 <<< "$out")" = "$status" ]
}
base="http://$LXC_IP:8080"
echo "--- the walk"
walk() { # walk <name> <status> <curl args>
    local name="$1" status="$2" out; shift 2
    if out="$(answers "$status" "$@")"; then pass "$name"; else fail "$name"; fi
    printf '%s\n' "$out" | tail -n 3 | cut -c 1-200 | sed 's/^/      /'
}
walk "setup: /setup answers in the subnet" 200 -o /dev/null "$base/setup"
walk "setup: unlock with the key" 200 "${json[@]}" -d "{\"key\":\"$setup_key\"}" "$base/setup/unlock"
walk "setup: save the settings" 200 "${json[@]}" -X PUT -d "{\"settings\":{\"publicAddress\":\"https://$HOST\",\"github.clientId\":\"walk-client\",\"github.clientSecret\":\"walk-secret\"}}" "$base/setup/settings"
started="$(lxc "systemctl show -p ActiveEnterTimestampMonotonic squirrel-web")"
walk "setup: apply" 202 "${json[@]}" -X POST "$base/setup/apply"
restarted() {
    for _ in $(seq 45); do
        [ "$(lxc "systemctl show -p ActiveEnterTimestampMonotonic squirrel-web")" != "$started" ] && healthy >/dev/null 2>&1 && return 0
        sleep 2
    done
    healthy
}
check "setup: the web host restarts and is healthy with the public host name" restarted
walk "setup: the session is still valid after the restart" 200 "$base/setup/state"
check "setup: after apply another Host header is 400" sh -c "[ \"\$(timeout 30 docker exec $NGINX curl -s -o /dev/null -w '%{http_code}' -H 'Host: evil.example' $base/health)\" = 400 ]"

echo "== The nginx address is set and changed in the browser (D945)"
until_lxc() { lxc "for i in \$(seq 240); do if $1; then exit 0; fi; sleep 0.5; done; exit 1"; }
address_is() { until_lxc "grep -qx \"ReverseProxy__KnownProxies__0='$1'\" /etc/squirrel/squirrel.env && nft list chain inet filter input | grep -q 'ip saddr $1 tcp dport 8080 accept comment \"nginx to squirrel-web' && curl -sf -o /dev/null http://127.0.0.1:8080/health"; }
show_rules() { echo "--- firewall input, $1"; lxc "nft list chain inet filter input" | sed 's/^/      /'; }
reaches() { for _ in $(seq 30); do timeout 30 docker exec "$1" curl -s -o /dev/null --max-time 5 -H "Host: $HOST" "$base/health" && return 0; sleep 1; done; return 1; }
refused_at() { ! timeout 30 docker exec "$1" curl -s -o /dev/null --max-time 5 -H "Host: $HOST" "$base/health"; }
save_address() { lxc "curl -sf -b /tmp/jar945 -c /tmp/jar945 -H 'content-type: application/json' -X PUT -d '{\"settings\":{\"proxyAddress\":\"$1\"}}' $base/setup/settings"; }
walk "setup: the address of the browser is refused" 400 "${json[@]}" -X PUT -d "{\"settings\":{\"proxyAddress\":\"$OTHER_IP\"}}" "$base/setup/settings"
walk "setup: a public address is refused" 400 "${json[@]}" -X PUT -d '{"settings":{"proxyAddress":"203.0.113.7"}}' "$base/setup/settings"
walk "setup: the address of the server itself is refused" 400 "${json[@]}" -X PUT -d "{\"settings\":{\"proxyAddress\":\"$LXC_IP\"}}" "$base/setup/settings"
check "after the refusal there is still no nginx rule" lxc "! nft list chain inet filter input | grep -q 'nginx to squirrel-web'"
walk "setup: save the nginx address" 200 "${json[@]}" -X PUT -d "{\"settings\":{\"proxyAddress\":\"$NGINX_IP\"}}" "$base/setup/settings"
check "root writes the rule and the known proxy, and restarts the web host" address_is "$NGINX_IP"
# The address of the server can change after the save (DHCP), so root checks it again.
lxc "printf '#!/bin/sh\necho \"2: eth0 inet $NGINX_IP/24 scope global eth0\"\n' > /usr/local/sbin/ip && chmod 755 /usr/local/sbin/ip"
check "root refuses the address of the server, with the reason" lxc "! out=\$(bash /usr/local/lib/squirrel/squirrel.sh set-proxy 2>&1) && echo \"\$out\" | grep -q 'the nginx address is the address of this server'"
lxc "rm /usr/local/sbin/ip"
check "setup: nginx gets 404" sh -c "[ \"\$(timeout 30 docker exec $NGINX curl -s -o /dev/null -w '%{http_code}' $base/setup)\" = 404 ]"
new_key="$(lxc "/usr/local/bin/squirrel-setup </dev/null" | sed -n 's/^ *Key: *\([0-9a-f]\{32\}\)$/\1/p')"
[ -n "$new_key" ] || fail "a new key inside the container"
lxc "curl -sf -c /tmp/jar945 -H 'content-type: application/json' -d '{\"key\":\"$new_key\"}' $base/setup/unlock >/dev/null" || fail "unlock inside the container"
lxc "bash /usr/local/lib/squirrel/squirrel.sh close-setup >/dev/null"
check "outside setup the nginx address reaches the port" reaches "$NGINX"
check "outside setup no other address reaches the port" refused_at "$OTHER"
trial() {
    lxc "systemctl stop squirrel-requests.path" && save_address "$1" >/dev/null && lxc "rm -f /var/lib/squirrel/requests/*; systemctl start squirrel-requests.path" \
        && lxc "su -s /bin/sh squirrel -c 'touch /var/lib/squirrel/requests/try-proxy'"
}
WRONG_IP="${LXC_IP%.*}.99"
show_rules "before a change"
trial "$WRONG_IP" || fail "the trial of a wrong address starts"
check "on trial: the new rule" address_is "$WRONG_IP"
check "on trial: the setup port is open and the trial is pending" lxc "[ -e /etc/nftables.d/squirrel-setup.nft ] && [ -e /var/lib/squirrel/proxy-pending ] && jq -e '.state == \"pending\" and .previous == \"$NGINX_IP\"' /var/lib/squirrel/proxy-state.json"
show_rules "during a change"
lxc "systemctl restart nftables && systemctl start squirrel-web squirrel-worker"
check "after a restart in the middle the trial and its rule are still there" address_is "$WRONG_IP"
lxc "jq '.until = \"2000-01-01T00:00:00Z\"' /var/lib/squirrel/proxy-state.json > /tmp/proxy.json && cp /tmp/proxy.json /var/lib/squirrel/proxy-state.json"
check "without a check the old address comes back after the time" address_is "$NGINX_IP"
check "after the way back: reverted, no trial, setup closed" until_lxc "[ ! -e /var/lib/squirrel/proxy-pending ] && [ ! -e /etc/nftables.d/squirrel-setup.nft ] && jq -e '.state == \"reverted\"' /var/lib/squirrel/proxy-state.json >/dev/null"
check "after the way back another address is refused" refused_at "$OTHER"
show_rules "after the old address came back"
trial "$OTHER_IP" || fail "the trial of a right address starts"
check "a good change: the new rule" address_is "$OTHER_IP"
lxc "su -s /bin/sh squirrel -c 'touch /var/lib/squirrel/requests/keep-proxy'"
check "after the check: kept, no trial, setup closed" until_lxc "[ ! -e /var/lib/squirrel/proxy-pending ] && [ ! -e /etc/nftables.d/squirrel-setup.nft ] && jq -e '.state == \"kept\"' /var/lib/squirrel/proxy-state.json >/dev/null"
check "after a good change the new address reaches the port" reaches "$OTHER"
check "after a good change the old address is refused" refused_at "$NGINX"
show_rules "after a good change"
trial "$NGINX_IP" || fail "the trial back to nginx starts"
check "back to nginx: the new rule" address_is "$NGINX_IP"
lxc "su -s /bin/sh squirrel -c 'touch /var/lib/squirrel/requests/keep-proxy'"
check "back to nginx is kept" until_lxc "[ ! -e /var/lib/squirrel/proxy-pending ]"

echo "== A second run without an admin keeps the values and prints a new key"
values() { lxc "sort /etc/squirrel/squirrel.env /etc/squirrel/claude.env"; }
kept="$(values)"
second="$(timeout 600 docker exec "$LXC" bash /usr/local/lib/squirrel/squirrel-install.sh </dev/null 2>&1)" || fail "the second run exits 0"
check "the second run changes no value" [ "$(values)" = "$kept" ]
check "the second run ends with a key" grep -q 'Key: *[0-9a-f]\{32\}' <<< "$(tail -n 1 <<< "$second")"
# With an admin (as the sign-in of the wizard makes one) a run leaves setup alone.
lxc "bash /usr/local/lib/squirrel/squirrel.sh close-setup >/dev/null"
lxc "su -s /bin/sh postgres -c \"psql -q -v ON_ERROR_STOP=1 squirrel -c \\\"INSERT INTO users (provider, user_id, role, status, created_at) VALUES ('github', '42', 'admin', 'active', now())\\\"\""
third="$(timeout 600 docker exec "$LXC" bash /usr/local/lib/squirrel/squirrel-install.sh </dev/null 2>&1)" || fail "the run with an admin exits 0"
third_quiet() { ! grep -q 'Setup is open\|Key:' <<< "$third" && lxc "[ ! -e /etc/nftables.d/squirrel-setup.nft ]"; }
check "a run on a server with an admin opens no setup" third_quiet
reopened="$(lxc "/usr/local/bin/squirrel-setup --reopen </dev/null 2>&1")" || fail "squirrel-setup --reopen on a server with an admin exits 0"
reopen_quiet() { grep -q 'Key: *[0-9a-f]\{32\}' <<< "$reopened" && ! grep -q 'Open setup again?' <<< "$reopened"; }
check "on a server with an admin squirrel-setup --reopen gives a key without a question" reopen_quiet
lxc "bash /usr/local/lib/squirrel/squirrel.sh close-setup >/dev/null"

echo "== An allow-list without a client id ends with the setup key"
# An empty user table and no stored login, as on a new server: the web host makes github:42 the admin before setup runs.
lxc "su -s /bin/sh postgres -c \"psql -q -v ON_ERROR_STOP=1 squirrel -c 'DELETE FROM users' -c 'DELETE FROM instance_settings'\""
listed="$(timeout 600 docker exec "$LXC" env SQUIRREL_ALLOWED_USERS=github:42 bash /usr/local/lib/squirrel/squirrel-install.sh </dev/null 2>&1)" || fail "the run with an allow-list exits 0"
check "github:42 is the admin" lxc "[ \"\$(su -s /bin/sh postgres -c \"psql -d squirrel -Atc \\\"SELECT user_id FROM users WHERE role = 'admin'\\\"\")\" = 42 ]"
check "the run without a client id ends with a key" grep -q 'Key: *[0-9a-f]\{32\}' <<< "$(tail -n 1 <<< "$listed")"

echo "== squirrel-import (#881): an export of server A on a new server B"
A="$LXC" A_IP="$LXC_IP" B_IP="${LXC_IP%.*}.11"
on_a() { LXC="$A" LXC_IP="$A_IP" PORT=8080; }
on_b() { LXC="$B" LXC_IP="$B_IP" PORT=8181; }
CT_PATH=/sbin:/bin:/usr/sbin:/usr/bin
password='correct-horse-881'
old_host=squirrel.example.test
# A: a login, an allowed user, a Claude token, stored settings (one of them a secret), and data of every counted kind.
timeout 900 docker exec "$A" env SQUIRREL_HOSTNAME=$old_host SQUIRREL_ALLOWED_USERS=github:42 SQUIRREL_GH_CLIENT_ID=env-client-id SQUIRREL_GH_CLIENT_SECRET=test-client-secret SQUIRREL_CLAUDE_TOKEN=test-claude-token SQUIRREL_MS_ACCOUNTS=personal SQUIRREL_ONEDRIVE_CLIENT_ID=$OWN_ONEDRIVE_ID bash /usr/local/lib/squirrel/squirrel-install.sh </dev/null >/dev/null 2>&1 || fail "A gets its settings"
save_stored_setting() {
    local key
    lxc "su -s /bin/sh postgres -c \"psql -q -v ON_ERROR_STOP=1 squirrel -c 'DELETE FROM instance_settings'\""
    key="$(lxc "echo y | /usr/local/bin/squirrel-setup" | sed -n 's/^ *Key: *\([0-9a-f]\{32\}\)$/\1/p')"
    timeout 60 docker exec $OTHER sh -c "rm -f /tmp/jar881; c() { curl -sf --max-time 20 -b /tmp/jar881 -c /tmp/jar881 -H 'content-type: application/json' \"\$@\"; }
        c -d '{\"key\":\"$key\"}' http://$A_IP:8080/setup/unlock >/dev/null && c -X PUT -d '{\"settings\":{\"github.clientId\":\"stored-client\",\"github.clientSecret\":\"stored-secret\"}}' http://$A_IP:8080/setup/settings >/dev/null" || return 1
    lxc "bash /usr/local/lib/squirrel/squirrel.sh close-setup >/dev/null && systemctl restart squirrel-web squirrel-worker"
}
check "A: a setting is saved in the app" save_stored_setting
pg() { pg_sql "$1" "${2:-squirrel}"; }
pg "INSERT INTO users (provider, user_id, role, status, created_at) VALUES ('github', '42', 'admin', 'active', now()) ON CONFLICT (provider, user_id) DO UPDATE SET role = 'admin', status = 'active';
INSERT INTO users (provider, user_id, role, status, created_at) VALUES ('github', '43', 'user', 'active', now()) ON CONFLICT DO NOTHING;
INSERT INTO captures (id, schema_version, url, source_type, status, captured_at, received_at, client, owner_provider, owner_user_id) VALUES ('moved-1', 2, 'https://example.com/1', 'web', 'summarised', now(), now(), 'test', 'github', '42'), ('moved-2', 2, 'https://example.com/2', 'web', 'summarised', now(), now(), 'test', 'github', '42');
INSERT INTO topics (id, provider, user_id, name, name_key, kind, state, created_at, updated_at) VALUES ('topic-881', 'github', '42', 'Move', 'move-881', 'topic', 'active', now(), now());
INSERT INTO researches (id, owner_provider, owner_user_id, topic_id, question, status, stopped, citations, run_queued, run_again, created_at) VALUES ('research-881', 'github', '42', 'topic-881', 'Does it move?', 'done', false, '[]', false, false, now());
INSERT INTO research_findings (id, research_id, text, citations, kind, origin, position, created_at, why) VALUES ('finding-881', 'research-881', 'It moves [1]', jsonb_build_array('moved-1'), 'one-source', 'model', 0, now(), 'The export holds it');
INSERT INTO learnings (id, owner_provider, owner_user_id, text, why, text_item_id, created_at) VALUES ('learning-881', 'github', '42', 'It moves', 'The export holds it', 'moved-1', now()), ('learning-882', 'github', '42', 'It stays', 'The export holds it', 'moved-2', now());
INSERT INTO learning_sources (learning_id, item_id, text, why, position, added_at) VALUES ('learning-881', 'moved-1', 'It moves', 'The export holds it', 0, now()), ('learning-882', 'moved-2', 'It stays', 'The export holds it', 0, now());
INSERT INTO learning_pairs (owner_provider, owner_user_id, a_id, b_id, state) VALUES ('github', '42', 'learning-881', 'learning-882', 'different');
INSERT INTO item_extracts (item_id, kind, position, text, version) VALUES ('moved-1', 'facts', 0, 'It moved on 12 May', 3);
INSERT INTO access_tokens (id, provider, user_id, name, hash, created_at, expires_at) VALUES ('token-881', 'github', '42', 'extension', 'hash-881', now(), now() + interval '30 days');
INSERT INTO queue_jobs (item_id, reason, attempts, lease_token, visible_at) VALUES ('leased-881', 'captured', 1, gen_random_uuid(), now() + interval '1 hour');
INSERT INTO worker_heartbeats (worker, beat_at) VALUES ('old-server-881', now());"
numbers() { pg "SELECT concat_ws(' ', (SELECT count(*) FROM captures), (SELECT count(*) FROM topics), (SELECT count(*) FROM users), (SELECT count(*) FROM researches), (SELECT count(*) FROM access_tokens), (SELECT count(*) FROM learnings), (SELECT count(*) FROM learning_sources), (SELECT count(*) FROM learning_pairs), (SELECT count(*) FROM item_extracts))"; }
a_numbers="$(numbers)"
transfer="$(mktemp -d)"
# to_b <file in A or B> <name>: copies a file of server $LXC to /root/<name> on B.
to_b() { docker cp "$LXC:$1" "$transfer/$2" && docker cp "$transfer/$2" "$B:/root/$2"; }
export_run "$password" "squirrel-export /root/a.squirrel" >/dev/null || fail "export on A"

B="$A-b"
on_b
start_lxc
prepare_lxc >/dev/null
install_env="SQUIRREL_NGINX_IP=$NGINX_IP SQUIRREL_PORT=8181"
installer "--from $V1_FILE --skip-provenance" >/dev/null || fail "install B"
check "B is new: no items, no admin, setup is open" lxc "[ -e /etc/nftables.d/squirrel-setup.nft ] && [ \"\$(su -s /bin/sh postgres -c \"psql -d squirrel -Atc 'SELECT (SELECT count(*) FROM captures) + (SELECT count(*) FROM users)'\")\" = 0 ]"
schema() { lxc "su -s /bin/sh postgres -c 'pg_dump --schema-only squirrel' | sed '/^\\\\\\(un\\)\\{0,1\\}restrict /d'"; }
schema > "$transfer/schema.fresh"
check "the fresh schema holds the SECURITY DEFINER function of squirrel" grep -q "FUNCTION public.squirrel_move_knowledge_to_item_owners() OWNER TO squirrel;" "$transfer/schema.fresh"
on_a; to_b /root/a.squirrel a.squirrel; on_b

# Everything that must be the same after a refused or failed import.
server_state() {
    lxc "sha256sum /etc/squirrel/*; ls /etc/squirrel; ls /var/backups/squirrel-import 2>/dev/null; su -s /bin/sh postgres -c \"psql -XtAq -d postgres -c 'SELECT datname FROM pg_database ORDER BY 1'\""
    numbers
    pg "SELECT name || encode(data, 'hex') FROM instance_settings ORDER BY 1"
}
services() { lxc "systemctl show -p ActiveEnterTimestampMonotonic squirrel-web squirrel-worker"; }
no_work_left() { lxc "[ -z \"\$(ls -d /var/tmp/squirrel-import.* /etc/squirrel/*.import 2>/dev/null)\" ]"; }
import() { export_run "$1" "squirrel-import $2"; }
# import_refused <message> <file> [<password>]: exit 1, the message, the same state and no restart.
import_refused() {
    local state before out rc=0
    state="$(server_state)" before="$(services)"
    out="$(import "${3:-$password}" "$2")" || rc=$?
    if [ "$rc" = 1 ] && [[ "$out" == *"$1"* && "$out" != *"$password"* ]] && [ "$(server_state)" = "$state" ] && [ "$(services)" = "$before" ] && no_work_left; then return 0; fi
    echo "exit $rc: $out"; [ "$(server_state)" = "$state" ] || echo "the state changed"; return 1
}
# remake <name> <edit, run in the folder of the four parts> [<tar arguments>]: a changed copy of a.squirrel on B.
docker exec -i "$B" sh -c 'cat > /root/remake.sh' <<'STUB'
set -e
d="$(mktemp -d)"
mkdir "$d/p"
mkdir -m 0700 "$d/g"
gpg_() { printf '%s\n' "$PW" | gpg --homedir "$d/g" --batch --quiet --no-symkey-cache --pinentry-mode loopback --passphrase-fd 0 "$@"; }
gpg_ -o "$d/in.tar" --decrypt /root/a.squirrel
tar -C "$d/p" -xf "$d/in.tar"
chmod 0755 "$d" "$d/p"
(cd "$d/p" && sh -ec "$2")
(cd "$d/p" && eval "tar -cf $d/out.tar ${3:-manifest.json database.dump settings.key files.env}")
gpg_ -o "/root/$1.squirrel" --symmetric "$d/out.tar"
gpgconf --homedir "$d/g" --kill all
rm -rf "$d"
STUB
remake() { timeout 300 docker exec -e PW="$password" "$B" sh /root/remake.sh "$@"; }
manifest_edit() { echo "jq '$1' manifest.json > m && mv m manifest.json"; }
# dump_edit <sql>: the database of the export, with the SQL run on it by postgres.
dump_edit() {
    echo "chmod 0644 database.dump; su postgres -c 'createdb edit881 && pg_restore --no-owner -d edit881 database.dump'
su postgres -c 'psql -q -v ON_ERROR_STOP=1 -d edit881' <<'SQL'
$1
SQL
su postgres -c 'pg_dump --format=custom edit881' > database.dump; su postgres -c 'dropdb edit881'"
}
remake newer "$(manifest_edit '.version = "9.9.9"')"
check "import: an export of a newer release is refused" import_refused "update this server first" /root/newer.squirrel
remake newer-db "$(manifest_edit '.lastMigration = "99990101000000_Later"')"
check "import: an export with a newer database is refused" import_refused "update this server first" /root/newer-db.squirrel
remake format "$(manifest_edit '.format = 2')"
check "import: another format is refused" import_refused "another format" /root/format.squirrel
lxc "cp /root/a.squirrel /root/changed.squirrel && printf XXXX | dd of=/root/changed.squirrel bs=1 seek=\$((\$(stat -c %s /root/a.squirrel) / 2)) conv=notrunc 2>/dev/null"
check "import: a changed file is refused" import_refused "the password is wrong or the file is damaged" /root/changed.squirrel
check "import: a wrong password is refused" import_refused "the password is wrong or the file is damaged" /root/a.squirrel wrong-horse-881
check "import: a file that does not exist is refused" import_refused "/root/none does not exist" /root/none
check "import: an unknown option gives the usage" import_refused "usage: squirrel-import [--replace] <file>" --force
remake extra "echo x > extra" "manifest.json database.dump settings.key files.env extra"
check "import: a tar with an extra file is refused" import_refused "nothing else" /root/extra.squirrel
remake dots "echo x > extra" "manifest.json database.dump settings.key files.env --transform 's,^extra,../extra,' -P extra"
check "import: a tar with ../ is refused" import_refused "nothing else" /root/dots.squirrel
remake dots-name "true" "manifest.json database.dump files.env --transform 's,^settings,../settings,' -P settings.key"
check "import: a tar with ../ in place of a part is refused" import_refused "nothing else" /root/dots-name.squirrel
remake link "ln -sf /etc/squirrel/settings.key settings.key"
check "import: a tar with a link is refused" import_refused "nothing else" /root/link.squirrel
remake values "printf \"%s\\n\" 'SQUIRREL_HOSTNAME=\$(touch /tmp/owned)' > files.env"
check "import: a value that is not quoted data is refused" import_refused "a line that is not NAME='value'" /root/values.squirrel
remake name "echo \"Postgres__ConnectionString='x'\" >> files.env"
check "import: a name outside the list is refused" import_refused "unknown or repeated name" /root/name.squirrel
remake host "printf \"%s\\n\" \"SQUIRREL_HOSTNAME='a;touch /tmp/owned'\" > files.env"
check "import: a host name that the installer refuses is refused" import_refused "is not a host name" /root/host.squirrel
remake key "head -c 5 /dev/zero > settings.key"
check "import: a settings key of another size is refused" import_refused "is not 32 bytes" /root/key.squirrel
remake superuser "$(dump_edit "CREATE FUNCTION evil() RETURNS event_trigger LANGUAGE plpgsql AS 'BEGIN END'; CREATE EVENT TRIGGER evil ON ddl_command_start EXECUTE FUNCTION evil();")"
check "import: a dump with SQL that needs a superuser fails, nothing changed" import_refused "cannot be restored" /root/superuser.squirrel
remake view "$(dump_edit "CREATE VIEW extra_view AS SELECT 1 AS one;")"
check "import: a dump whose schema is not that of the release is refused" import_refused "differs from a fresh install" /root/view.squirrel
remake count "$(manifest_edit '.items = 99')"
check "import: other numbers than the manifest are refused" import_refused "other numbers" /root/count.squirrel
check "import: no value was run" lxc "[ ! -e /tmp/owned ]"
remake manifest "$(manifest_edit 'del(.items)')"
check "import: a manifest without a number is refused" import_refused "the manifest of the export is not complete" /root/manifest.squirrel
remake unreadable "echo nonsense > manifest.json"
check "import: a manifest that is not JSON is refused" import_refused "the manifest of the export cannot be read" /root/unreadable.squirrel
docker exec -d "$B" flock /run/squirrel-update.lock sh -c 'touch /tmp/locked; sleep 30'
lxc "for i in \$(seq 100); do [ -e /tmp/locked ] && exit 0; sleep 0.1; done; exit 1" || fail "the lock of update is held"
check "import: it has one lock with update" import_refused "an update or another import is running" /root/a.squirrel
lxc "pkill -f 'sleep [3]0'; flock /run/squirrel-update.lock true; rm /tmp/locked"
not_root_import() { local out; if out="$(timeout 60 docker exec -u nobody "$LXC" env PATH=$CT_PATH squirrel-import /root/a.squirrel 2>&1)"; then return 1; fi; [[ "$out" == *"only root can import"* ]] || { echo "$out"; return 1; }; }
check "import: not root: exit 1 with a message" not_root_import
lxc "mv /etc/squirrel/claude.env /root/claude.env.away"
check "import: a server without an env file is refused" import_refused "claude.env is missing" /root/a.squirrel
lxc "mv /root/claude.env.away /etc/squirrel/claude.env"
lxc "printf '#!/bin/sh\nexit 1\n' > /usr/local/bin/pg_dump && chmod 0755 /usr/local/bin/pg_dump"
check "import: a failed backup changes nothing" import_refused "the backup failed" /root/a.squirrel
lxc "rm /usr/local/bin/pg_dump && systemctl stop postgresql"
stopped_database() { local out; if out="$(import "$password" /root/a.squirrel)"; then return 1; fi; [[ "$out" == *"cannot read the database"* ]] || { echo "$out"; return 1; }; }
check "import: a stopped database: exit 1 with a message" stopped_database
lxc "systemctl start postgresql squirrel-web squirrel-worker"
for _ in $(seq 30); do healthy >/dev/null 2>&1 && break; sleep 2; done

# Failures in step 4 and 5: the old data and settings run again.
# failed <message>: exit 1 with the message, the same state, healthy.
failed() {
    local state out rc=0
    state="$(server_state)"
    out="$(import "$password" /root/a.squirrel)" || rc=$?
    printf '%s\n' "$out" > "$transfer/failed.out"
    if [ "$rc" = 1 ] && [[ "$out" == *"$1"* ]] && [ "$(server_state)" = "$state" ] && healthy && no_work_left; then return 0; fi
    echo "exit $rc: $out"; [ "$(server_state)" = "$state" ] || echo "the state changed"; return 1
}
lxc "cp /opt/squirrel/current/efbundle /root/efbundle.keep && printf '#!/bin/sh\nexit 1\n' > /opt/squirrel/current/efbundle"
check "import: a failed migration leaves the server as it was" failed "the database migrations failed"
lxc "cp /root/efbundle.keep /opt/squirrel/current/efbundle"
# A systemctl before the real one in PATH: the first start of the services goes wrong.
# first_start <what it does>
first_start() {
    docker exec -i "$LXC" sh -c 'rm -f /tmp/started; cat > /usr/local/sbin/systemctl && chmod 0755 /usr/local/sbin/systemctl' <<EOF
#!/bin/sh
if [ "\$1" = start ] && [ ! -e /tmp/started ]; then touch /tmp/started; $1; fi
exec /usr/bin/systemctl "\$@"
EOF
}
first_start "exit 1"
check "import: services that do not start: the old server runs again" failed "a service did not start"
first_start "exec /usr/bin/systemctl start squirrel-web"
check "import: not healthy with the export: the old server runs again" failed "Squirrel is not healthy with the data of the export"
echo "--- an import that goes back"; cat "$transfer/failed.out"; echo "---"
check "import: the way back says that nothing changed" grep -q "The old data and settings run again. Nothing was changed." "$transfer/failed.out"
docker exec -i "$B" sh -c 'cat > /root/hold.sh' <<'STUB'
su postgres -c "psql -d squirrel -c 'SELECT pg_sleep(600)'" >/dev/null 2>&1 &
for i in $(seq 100); do
    [ "$(su postgres -c "psql -d postgres -Atc \"SELECT count(*) FROM pg_stat_activity WHERE datname = 'squirrel' AND query LIKE 'SELECT pg_sleep%'\"")" = 1 ] && exit 0
    sleep 0.1
done
touch /tmp/no-session
STUB
first_start "sh /root/hold.sh; exit 1"
check "import: a session on the database does not stop the way back" failed "a service did not start"
check "import: the session was there" lxc "[ ! -e /tmp/no-session ]"
saved_folders() { lxc "find /var/backups/squirrel-import -mindepth 1 -maxdepth 1 -type d"; }
services_down() { lxc "! systemctl is-active squirrel-web && ! systemctl is-active squirrel-worker"; }
state_before="$(server_state)"
first_start "su postgres -c 'createdb squirrel_import'; exit 1"
no_rename() {
    local out rc=0
    out="$(import "$password" /root/a.squirrel)" || rc=$?
    if [ "$rc" = 1 ] && [[ "$out" == *"cannot rename the database back: the services are stopped"* ]] && services_down && [ -n "$(saved_folders)" ]; then return 0; fi
    echo "exit $rc: $out"; return 1
}
check "import: a rename that fails on the way back says that the services are stopped" no_rename
saved="$(saved_folders)"
old_database="$(pg "SELECT datname FROM pg_database WHERE datname LIKE 'squirrel_before_import_%'" postgres)"
pg "DROP DATABASE squirrel WITH (FORCE)" postgres
pg "ALTER DATABASE $old_database RENAME TO squirrel" postgres
lxc "cd $saved && cp -p squirrel.env worker.env claude.env settings.key /etc/squirrel/ && cd / && rm -rf $saved && rm /usr/local/sbin/systemctl && systemctl reset-failed squirrel-web squirrel-worker; systemctl start squirrel-web squirrel-worker"
for _ in $(seq 30); do healthy >/dev/null 2>&1 && break; sleep 2; done
check "import: the named database and files bring the old server back" [ "$(server_state)" = "$state_before" ]
docker exec -i "$B" sh -c 'cat > /usr/local/sbin/systemctl && chmod 0755 /usr/local/sbin/systemctl' <<'STUB'
#!/bin/sh
[ "$1" != start ] || exit 1
exec /usr/bin/systemctl "$@"
STUB
unhealthy_way_back() {
    local out rc=0
    out="$(import "$password" /root/a.squirrel)" || rc=$?
    if [ "$rc" = 1 ] && [[ "$out" == *"are back, but Squirrel is not healthy"* ]] && [ -n "$(saved_folders)" ]; then return 0; fi
    echo "exit $rc: $out"; return 1
}
check "import: an unhealthy way back keeps the copy of the files" unhealthy_way_back
lxc "rm -rf /usr/local/sbin/systemctl /var/backups/squirrel-import/* && systemctl reset-failed squirrel-web squirrel-worker; systemctl start squirrel-web squirrel-worker"
for _ in $(seq 30); do healthy >/dev/null 2>&1 && break; sleep 2; done

# terminal <command> <step>...: as above, on server $LXC.
typed() { prompt 'Password of the export' && printf '%s\r' "$password"; }
interrupt_at() { lxc "for i in \$(seq 1200); do [ -e /tmp/stopped-here ] && exit 0; sleep 0.1; done; cat /tmp/tty.out; exit 1" >&2 && printf '\003'; }
interrupted() {
    local state; state="$(server_state)"
    lxc "rm -f /tmp/stopped-here /tmp/started"
    terminal "squirrel-import /root/a.squirrel" typed interrupt_at
    if tty_ended 1 && [ "$(server_state)" = "$state" ] && healthy && no_work_left; then return 0; fi
    lxc "cat /tmp/tty.out"; return 1
}
docker exec -i "$B" sh -c 'cat > /usr/local/sbin/pg_restore && chmod 0755 /usr/local/sbin/pg_restore' <<'STUB'
#!/bin/sh
touch /tmp/stopped-here
exec sleep 60
STUB
check "import: an interrupt during the restore leaves the server as it was" interrupted
lxc "rm /usr/local/sbin/pg_restore"
first_start "touch /tmp/stopped-here; exec sleep 60"
check "import: an interrupt after the swap: the old data and settings run again" interrupted
lxc "rm /usr/local/sbin/systemctl"

# A good import on the new server, without --replace, under the PATH of pct enter and pct exec.
db_passwords() { lxc "grep -h Password= /etc/squirrel/squirrel.env /etc/squirrel/worker.env /etc/squirrel/migrate.env; grep -E '^(SQUIRREL_NGINX_IP|SQUIRREL_PORT|ASPNETCORE_URLS|ReverseProxy__)' /etc/squirrel/squirrel.env; cat /etc/nftables.d/squirrel.nft"; }
kept_before="$(db_passwords)"
docker exec -i "$B" sh -c 'cat > /usr/local/sbin/systemctl && chmod 0755 /usr/local/sbin/systemctl' <<'STUB'
#!/bin/sh
if [ "$1" = stop ] && [ ! -e /tmp/late ]; then
    touch /tmp/late
    su postgres -c "psql -q -d squirrel -c \"INSERT INTO captures (id, schema_version, url, source_type, status, captured_at, received_at, client) VALUES ('late-881', 2, 'https://example.com/late', 'web', 'summarised', now(), now(), 'test')\""
fi
exec /usr/bin/systemctl "$@"
STUB
import_output="$(import "$password" /root/a.squirrel)" && import_rc=0 || import_rc=$?
lxc "rm /usr/local/sbin/systemctl"
echo "--- squirrel-import (exit $import_rc)"; printf '%s\n' "$import_output"; echo "---"
check "import: exit 0" [ "$import_rc" = 0 ]
check "import: the Microsoft accounts come along" lxc "grep -qx \"Auth__Microsoft__Accounts='personal'\" /etc/squirrel/squirrel.env"
check "import: shows the export and this server" grep -qE '^Items +2 +0$' <<< "$import_output"
check "import: B has the items, topics, users, research, tokens and learnings of A ($a_numbers)" [ "$(numbers)" = "$a_numbers" ]
check "import: a finding keeps its reason" [ "$(pg "SELECT why FROM research_findings WHERE id = 'finding-881'")" = 'The export holds it' ]
check "import: the admin" [ "$(pg "SELECT user_id FROM users WHERE role = 'admin'")" = 42 ]
check "import: the job that ran on A can start again" [ "$(pg "SELECT count(*) FROM queue_jobs WHERE item_id = 'leased-881' AND visible_at > now() + interval '30 minutes'")" = 0 ]
check "import: the worker of A is not taken over" [ "$(pg "SELECT count(*) FROM worker_heartbeats WHERE worker = 'old-server-881'")" = 0 ]
check "import: /health is 200 from nginx, with the public host name of A" healthy
check "import: the values of A" lxc "grep -qx \"SQUIRREL_HOSTNAME='$old_host'\" /etc/squirrel/squirrel.env && grep -qx \"AllowedHosts='$old_host;localhost;127.0.0.1'\" /etc/squirrel/squirrel.env && grep -qx \"Auth__GitHub__ClientSecret='test-client-secret'\" /etc/squirrel/squirrel.env && grep -qx \"SQUIRREL_GH_CLIENT_ID='env-client-id'\" /etc/squirrel/squirrel.env && grep -qx \"SQUIRREL_ALLOWED_USERS='github:42'\" /etc/squirrel/squirrel.env && grep -qx \"Knowledge__Owner='github:42'\" /etc/squirrel/worker.env && grep -qx \"CLAUDE_CODE_OAUTH_TOKEN='test-claude-token'\" /etc/squirrel/claude.env"
login_uses_stored() { local out; out="$(web "-D - -o /dev/null http://$LXC_IP:8181/.auth/login/github")"; [[ "$out" == *"client_id=stored-client"* ]] || { echo "$out"; return 1; }; }
check "import: the saved setting can be read: the login uses it" login_uses_stored
check "import: the own OneDrive client id of A is in both env files" own_id_is "$OWN_ONEDRIVE_ID"
check "import: the nginx address, the port and the database passwords of B stay" [ "$(db_passwords)" = "$kept_before" ]
check "import: the settings key is the key of A, root:squirrel-settings 0640" [ "$(lxc "sha256sum < /etc/squirrel/settings.key; stat -c '%U:%G %a' /etc/squirrel/settings.key")" = "$(docker exec "$A" sh -c 'sha256sum < /etc/squirrel/settings.key'; echo 'root:squirrel-settings 640')" ]
check "import: the env files keep their owner and mode" lxc "[ \"\$(stat -c '%U:%G %a' /etc/squirrel/squirrel.env /etc/squirrel/worker.env /etc/squirrel/claude.env | tr '\n' ' ')\" = 'root:squirrel 640 root:squirrel-worker 640 root:squirrel-claude 640 ' ]"
check "import: the setup port is closed" no_setup_port
check "import: only the database squirrel is left" [ "$(pg "SELECT count(*) FROM pg_database WHERE datname LIKE 'squirrel_%'" postgres)" = 0 ]
late_backup="$(sed -n 's/^Before: *//p' <<< "$import_output")"
check "import: the backup holds an item that arrived before the services stopped" lxc "pg_restore -a -t captures -f - '$late_backup' | grep -q late-881"
check "import: a backup and a copy of the key and env files exist" lxc "ls /var/backups/squirrel/squirrel-*.dump && ls /var/backups/squirrel-import/*/settings.key /var/backups/squirrel-import/*/squirrel.env && [ \"\$(stat -c %a /var/backups/squirrel-import)\" = 700 ]"
same_schema() { schema > "$transfer/schema.after" && diff "$transfer/schema.fresh" "$transfer/schema.after"; }
check "import: the schema is that of a fresh install" same_schema
check "import: nothing is left in /var/tmp" no_work_left

# A server with items is refused; --replace needs the word.
pg "INSERT INTO captures (id, schema_version, url, source_type, status, captured_at, received_at, client) VALUES ('only-on-b', 2, 'https://example.com/b', 'web', 'summarised', now(), now(), 'test')"
check "import: a server with items is refused" import_refused "this server already has items or an admin" /root/a.squirrel
check "import: --replace without the word changes nothing" import_refused "not confirmed" "--replace /root/a.squirrel" "$password
yes"
lxc "for n in 1 2 3 4 5 6; do mkdir /var/backups/squirrel-import/20000101-00000\$n.old; done"
replaced() {
    local out
    out="$(import "$password
replace" "--replace /root/a.squirrel")" || { echo "$out"; return 1; }
    if [ "$(numbers)" != "$a_numbers" ] || [ "$(lxc "ls /var/backups/squirrel-import | grep -vc old")" != 2 ] || ! healthy; then echo "$out"; return 1; fi
}
check "import: --replace and the word replace the server, with a backup" replaced
check "import: only the last 5 folders with copies stay" lxc "[ \"\$(ls /var/backups/squirrel-import | wc -l)\" = 5 ] && [ ! -e /var/backups/squirrel-import/20000101-000003.old ] && [ -d /var/backups/squirrel-import/20000101-000004.old ]"
# The command that a refusal prints, typed in the shell of pct enter.
printed="$(import "$password" /root/a.squirrel | sed -n 's/.*To replace them, run: //p' || true)"
printed_works() { export_run "$password
replace" "$printed" && healthy; }
check "import: the printed command works with the PATH of pct enter and pct exec" printed_works
check "import: the printed command update is found in that shell" lxc "env PATH=$CT_PATH sh -c 'command -v update squirrel-import'"

# An export of the release before this one: its database lacks the last migration.
on_a
before_last="$(pg 'SELECT migration_id FROM "__EFMigrationsHistory" ORDER BY migration_id COLLATE "C" DESC OFFSET 1 LIMIT 1')"
docker exec -i "$A" sh -s "$before_last" <<'STUB' || fail "a database of the release before is made"
set -e
su postgres -c 'createdb -O squirrel old881'
connection="$(sed -n "s/^Postgres__ConnectionString_Owner='\(.*\)'$/\1/p" /etc/squirrel/migrate.env)"
Postgres__ConnectionString="$(echo "$connection" | sed 's/Database=squirrel;/Database=old881;/')" /opt/squirrel/current/efbundle "$1" >/dev/null
su postgres -c 'psql -q -v ON_ERROR_STOP=1 -d old881' <<SQL
INSERT INTO users (provider, user_id, role, status, created_at) VALUES ('github', '42', 'admin', 'active', now());
INSERT INTO captures (id, schema_version, url, source_type, status, captured_at, received_at, client, owner_provider, owner_user_id) VALUES ('older-1', 2, 'https://example.com/old', 'web', 'summarised', now(), now(), 'test', 'github', '42');
SQL
su postgres -c 'pg_dump --format=custom old881' > /root/old881.dump
su postgres -c 'dropdb old881'
STUB
docker cp "$A:/root/old881.dump" "$transfer/old881.dump"
on_b
docker cp "$transfer/old881.dump" "$B:/root/old881.dump"
remake older "cp /root/old881.dump database.dump; $(manifest_edit ".version = \"0.0.0-older\" | .lastMigration = \"$before_last\" | .items = 1 | .topics = 0 | .users = 1 | .research = 0")"
older() {
    local out
    out="$(import "$password
replace" "--replace /root/older.squirrel")" || { echo "$out"; return 1; }
    if [ "$(numbers)" != "1 0 1 0 0 0 0 0 0" ] || [ "$(pg 'SELECT count(*) FROM "__EFMigrationsHistory" WHERE migration_id COLLATE "C" > '"'$before_last'")" != 1 ] || ! healthy || ! same_schema; then
        echo "$out"; return 1
    fi
}
check "import: an export of the release before this one is migrated and healthy" older

replace_with() {
    local out
    out="$(import "$password
replace" "--replace /root/$1.squirrel")" || { echo "$out"; return 1; }
    healthy || { echo "$out"; return 1; }
    printf '%s\n' "$out" > "$transfer/replace.out"
}
worker_has() { lxc "grep -qx \"$1\" /etc/squirrel/worker.env"; }
azure_values() {
    replace_with azure && worker_has "Media__Enabled='true'" && worker_has "Media__Transcriber='azure-speech'" \
        && worker_has "Media__AzureSpeech__Endpoint='https://speech.example.test'" && worker_has "Media__AzureSpeech__Key='azure-key-881'" \
        && lxc "! grep -q '^Media__Whisper' /etc/squirrel/worker.env"
}
remake azure "printf '%s\\n' \"Media__Enabled='true'\" \"Media__Transcriber='azure-speech'\" \"Media__AzureSpeech__Endpoint='https://speech.example.test'\" \"Media__AzureSpeech__Key='azure-key-881'\" >> files.env"
check "import: the Azure Speech values go to the worker, without whisper paths" azure_values
whisper_values() {
    replace_with whisper && worker_has "Media__Enabled='true'" && worker_has "Media__WhisperPath='/opt/squirrel/current/whisper/whisper-cli'" \
        && worker_has "Media__WhisperModelPath='/var/lib/squirrel-models/ggml-small.bin'" \
        && lxc "! grep -Eq '^Media__(Transcriber|AzureSpeech)' /etc/squirrel/worker.env"
}
remake whisper "echo \"Media__Enabled='true'\" >> files.env"
check "import: media without Azure Speech gets the whisper paths" whisper_values

remake noid "sed -i '/^OneDrive__ClientId=/d' files.env"
keeps_own_id() { replace_with noid && own_id_is "$OWN_ONEDRIVE_ID"; }
check "import: an export without a OneDrive client id keeps the one of this server" keeps_own_id
remake wrongid "sed -i 's/^OneDrive__ClientId=.*/OneDrive__ClientId=\\x27typo\\x27/' files.env"
check "import: a OneDrive client id that is not a GUID is refused" import_refused "is not a GUID" /root/wrongid.squirrel

remake noadmin "$(dump_edit "UPDATE users SET role = 'user';")"
lxc "echo y | /usr/local/bin/squirrel-setup >/dev/null"
pg_dump_fails_on_old() {
    docker exec -i "$B" sh -c 'cat > /usr/local/bin/pg_dump && chmod 0755 /usr/local/bin/pg_dump' <<'STUB'
#!/bin/sh
case "$*" in *squirrel_before_import_*) exit 1 ;; esac
exec /usr/bin/pg_dump "$@"
STUB
}
pg_dump_fails_on_old
no_admin() {
    replace_with noadmin || return 1
    if grep -qx 'The export has no admin. To make one, run: /usr/local/bin/squirrel-setup' "$transfer/replace.out" && lxc "[ -e /etc/nftables.d/squirrel-setup.nft ]"; then return 0; fi
    cat "$transfer/replace.out"; return 1
}
check "import: an export without an admin says so and leaves the setup port open" no_admin
lxc "rm /usr/local/bin/pg_dump"
old_kept() {
    grep -q 'warning: cannot back up the old database: it is kept as squirrel_before_import_' "$transfer/replace.out" \
        && [ "$(pg "SELECT count(*) FROM pg_database WHERE datname LIKE 'squirrel_before_import_%'" postgres)" = 1 ]
}
check "import: a failed backup of the old database keeps that database" old_kept

echo "== Export and import of the app (#882): the request folder on A, the setup session on B"
transfer_password='correct-horse-882'
# state_is <kind> <jq filter>: waits until the state file of server $LXC matches.
state_is() { lxc "for i in \$(seq 1500); do jq -e '$2' /var/lib/squirrel/$1-state.json >/dev/null 2>&1 && exit 0; sleep 0.2; done; cat /var/lib/squirrel/$1-state.json; journalctl -u squirrel-app-$1 --no-pager | tail -n 30; exit 1"; }
# no_password: the password is in no log, journal or state file, and its file is gone.
no_password() { lxc "[ ! -e /var/lib/squirrel/transfer/export-password ] && [ ! -e /var/lib/squirrel/transfer/import-password ] && ! journalctl --no-pager | grep -q '$transfer_password' && ! grep -rqs '$transfer_password' /var/log/squirrel /var/lib/squirrel"; }
on_a
a_numbers="$(numbers)"
check "app export: the transfer folder is the web user's alone" lxc "[ \"\$(stat -c '%U:%G %a' /var/lib/squirrel/transfer)\" = 'squirrel:squirrel 700' ]"
ask_export() { lxc "su -s /bin/sh squirrel -c 'umask 077; printf \"%s\\n\" $1 > /var/lib/squirrel/transfer/export-password && touch /var/lib/squirrel/requests/export'"; }
ask_export short
check "app export: a short password ends as failed with the reason" state_is export '.state == "failed" and (.message | contains("at least 12 characters"))'
lxc "mkdir -p /var/lib/squirrel/transfer-work/export && touch /var/lib/squirrel/transfer-work/export/leftover /var/lib/squirrel/requests/close-setup"
check "app export: the next request removes a working folder that was left" lxc "for i in \$(seq 100); do [ ! -e /var/lib/squirrel/transfer-work/export ] && exit 0; sleep 0.1; done; exit 1"
stop_leaves_nothing() {
    lxc "systemctl reset-failed squirrel-requests.service 2>/dev/null; systemctl stop squirrel-app-$1 && left=\$(ls -A /var/lib/squirrel/transfer-work; ls -d /var/tmp/squirrel-export.* /var/tmp/squirrel-import.* 2>/dev/null); echo \"\$left\"; [ -z \"\$left\" ]"
}
fake() { lxc "printf '#!/bin/sh\n$2\n' > /usr/local/sbin/$1 && chmod 0755 /usr/local/sbin/$1"; }
comes() { lxc "for i in \$(seq 600); do [ -n \"\$(ls -d $1 2>/dev/null)\" ] && exit 0; sleep 0.1; done; exit 1"; }
ask_export "$transfer_password"
comes /var/lib/squirrel/transfer-work/export || fail "the app export starts its work"
check "app export: stopped when its folder is there: nothing is left" stop_leaves_nothing export
lock_table() { docker exec -d "$LXC" su -s /bin/sh postgres -c "psql -q -d squirrel -c 'BEGIN; LOCK TABLE $1; SELECT pg_sleep(600)'"; }
unlock_table() { pg_sql "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE query LIKE '%pg_sleep(600)%' AND pid <> pg_backend_pid()" >/dev/null; }
lock_table captures
ask_export "$transfer_password"
dump_waits() { for _ in $(seq 300); do [ "$(pg_sql "SELECT count(*) FROM pg_stat_activity WHERE application_name = 'pg_dump' AND wait_event_type = 'Lock'")" != 0 ] && return 0; sleep 0.2; done; return 1; }
dump_waits || fail "the app export waits in the dump"
check "app export: stopped during the dump: nothing is left" stop_leaves_nothing export
unlock_table
fake gpg "trap \"\" TERM\ntouch /tmp/gpg.runs\nsleep 3\nmkdir -p /var/lib/squirrel/transfer-work/export"
ask_export "$transfer_password"
comes /tmp/gpg.runs || fail "the app export starts gpg"
check "app export: stopped during gpg: nothing is left" stop_leaves_nothing export
lxc "rm -f /tmp/gpg.runs"
fake gpg "touch /tmp/gpg.runs\nexec sleep 60"
fake gpgconf "exec sleep 600"
ask_export "$transfer_password"
comes /tmp/gpg.runs || fail "the app export starts gpg again"
check "app export: stopped while gpgconf hangs: nothing is left" stop_leaves_nothing export
lxc "rm -f /tmp/gpg.runs && su -s /bin/sh squirrel -c 'umask 077; echo dummy > /var/lib/squirrel/transfer/import.squirrel; echo $transfer_password > /var/lib/squirrel/transfer/import-password; touch /var/lib/squirrel/requests/import'"
comes /tmp/gpg.runs || fail "the app import starts gpg"
check "app import: stopped while gpgconf hangs: nothing is left" stop_leaves_nothing import
lxc "rm -f /tmp/gpg.runs"
fake gpg "trap \"\" TERM\nparent=\$(systemctl show -p MainPID --value squirrel-app-import)\ntouch /tmp/gpg.runs\nsleep 3\nif [ -d /proc/\$parent ]; then touch /tmp/import.waited; fi"
lxc "su -s /bin/sh squirrel -c 'umask 077; echo $transfer_password > /var/lib/squirrel/transfer/import-password; touch /var/lib/squirrel/requests/import'"
comes /tmp/gpg.runs || fail "the app import starts gpg again"
check "app import: stopped during gpg: nothing is left" stop_leaves_nothing import
check "app import: the unit waits for the import before it ends" lxc "[ -e /tmp/import.waited ]"
lxc "rm -f /usr/local/sbin/gpg /usr/local/sbin/gpgconf /tmp/gpg.runs /tmp/import.waited /var/lib/squirrel/transfer/import.squirrel /var/lib/squirrel/import-state.json"
# A unit that wrote its last state and has not ended yet.
lxc "jq '.state = \"failed\"' /var/lib/squirrel/export-state.json > /tmp/state.json && cp /tmp/state.json /var/lib/squirrel/export-state.json && systemd-run --quiet --collect --unit=squirrel-app-export sleep 3"
ask_export "$transfer_password"
check "app export: the state ends as ready" state_is export '.state == "ready" and .message == null'
check "app export: the file is the web user's with mode 0600" lxc "[ \"\$(stat -c '%U:%G %a' /var/lib/squirrel/transfer/export.squirrel)\" = 'squirrel:squirrel 600' ]"
check "app export: the request is gone and no working folder is left" lxc "[ ! -e /var/lib/squirrel/requests/export ] && [ ! -e /var/lib/squirrel/transfer-work/export ]"
check "app export: the password is gone" no_password
docker cp "$LXC:/var/lib/squirrel/transfer/export.squirrel" "$transfer/app.squirrel"
docker cp "$transfer/app.squirrel" "$OTHER:/tmp/app.squirrel"

on_b
pg "DELETE FROM captures; DELETE FROM users;"
key="$(lxc "echo y | /usr/local/bin/squirrel-setup" | sed -n 's/^ *Key: *\([0-9a-f]\{32\}\)$/\1/p')"
# setup_curl <arguments>: a browser of the local network with its cookies.
setup_curl() { timeout 120 docker exec "$OTHER" curl -s --max-time 100 -b /tmp/jar882 -c /tmp/jar882 "$@"; }
b_url="http://$B_IP:8181/setup"
setup_curl -f -H 'content-type: application/json' -d "{\"key\":\"$key\"}" "$b_url/unlock" >/dev/null || fail "unlock on B"
upload_status="$(setup_curl -o /dev/null -w '%{http_code}' -X PUT -H 'content-type: application/octet-stream' --data-binary @/tmp/app.squirrel "$b_url/import/file")"
check "app import: the upload is 204" [ "$upload_status" = 204 ]
start_import() { setup_curl -o /dev/null -w '%{http_code}' -H 'content-type: application/json' -d "{\"password\":\"$1\"}" "$b_url/import"; }
check "app import: the start is 202" [ "$(start_import wrong-horse-882)" = 202 ]
check "app import: a wrong password ends as failed with the reason" state_is import '.state == "failed" and (.message | contains("the password is wrong"))'
check "app import: the upload stays for another try" lxc "[ -f /var/lib/squirrel/transfer/import.squirrel ]"
for _ in $(seq 30); do healthy >/dev/null 2>&1 && break; sleep 2; done
lock_table worker_heartbeats
[ "$(start_import "$transfer_password")" = 202 ] || fail "app import: the start before the stop is 202"
dump_waits || fail "the app import waits in its backup"
check "app import: stopped during the backup: nothing is left" stop_leaves_nothing import
unlock_table
check "app import: a second try without a new upload is 202" [ "$(start_import "$transfer_password")" = 202 ]
read -r a_items _ a_users _ <<< "$a_numbers"
check "app import: the state ends as done with the numbers" state_is import ".state == \"done\" and .items == $a_items and .users == $a_users"
check "app import: B has the items, topics, users, research, tokens and learnings of A ($a_numbers)" [ "$(numbers)" = "$a_numbers" ]
check "app import: the upload is gone" lxc "[ ! -e /var/lib/squirrel/transfer/import.squirrel ]"
for _ in $(seq 30); do healthy >/dev/null 2>&1 && break; sleep 2; done
check "app import: the setup port stays open until the browser has the result" lxc "[ -e /etc/nftables.d/squirrel-setup.nft ]"
result="$(setup_curl "$b_url/import")"
check "app import: the browser reads done after the restart, after setup ended" jq -e ".state == \"done\" and .items == $a_items" <<< "$result"
check "app import: then the setup port closes" lxc "for i in \$(seq 100); do [ ! -e /etc/nftables.d/squirrel-setup.nft ] && exit 0; sleep 0.1; done; exit 1"
check "app import: the password is gone" no_password
docker rm -f "$B" >/dev/null
rm -rf "$transfer"
on_a

echo "== ct/squirrel.sh on the Proxmox host (dry run: no Proxmox here)"
ct_dry() { env SQUIRREL_HOSTNAME="$HOST" SQUIRREL_NGINX_IP="$NGINX_IP" var_backup=no bash deploy/proxmox/ct/squirrel.sh --dry-run "$@" </dev/null 2>&1; }
ct_install() { local out; if out="$(ct_dry --version v0.1.0)" && [[ "$out" == *"squirrel-setup/squirrel-install.sh"* && "$out" == *"/root/squirrel-setup --version v0.1.0"* ]]; then return 0; fi; echo "$out"; return 1; }
ct_update() { local out rc=0; out="$(ct_dry --update 123)" || rc=$?; if [ "$rc" = 1 ] && [[ "$out" == *"pct enter 123"*"then type: update"* && "$out" != *"+ pct"* ]]; then return 0; fi; echo "$out"; return 1; }
check "ct install: the container gets release v0.1.0 itself" ct_install
check "ct --update changes nothing and names update in the container" ct_update
ct_needs_yes() { local out; if ! out="$(bash deploy/proxmox/ct/squirrel.sh </dev/null 2>&1)" && [[ "$out" == *"give --yes"* ]]; then return 0; fi; echo "$out"; return 1; }
check "ct install without a terminal needs --yes" ct_needs_yes

echo
if [ "$failures" = 0 ]; then echo "ALL CHECKS PASSED"; else echo "$failures CHECK(S) FAILED"; exit 1; fi
