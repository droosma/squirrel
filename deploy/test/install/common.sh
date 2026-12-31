# shellcheck shell=bash
# What the parts of test-install.sh share. Each part sources it, with the repository root as the working folder.
# shellcheck source=SCRIPTDIR/../release-cache.sh
. deploy/test/release-cache.sh

case "$(docker info --format '{{.Architecture}}')" in
    aarch64 | arm64) rid=linux-arm64 ;;
    *) rid=linux-x64 ;;
esac
RELEASE_ONEDRIVE_ID=aaaaaaaa-0000-4000-8000-000000000001 OWN_ONEDRIVE_ID=bbbbbbbb-0000-4000-8000-000000000002
# V3 and V4 are served as the newest release, so their names are plain versions.
V1=0.0.1-test1 V2=0.0.2-test2 V3=0.0.3 V4=0.0.4
export OWN_ONEDRIVE_ID
RUN="$$-$RANDOM"
NET=squirrel-test-$RUN LXC=squirrel-lxc-$RUN NGINX=squirrel-nginx-$RUN OTHER=squirrel-other-$RUN IMAGE=squirrel-lxc-emu:$RUN
HOST=squirrel.example.test
checks=0 failures=0 finished=0 started_at=$SECONDS
PORT=8080

pass() { echo "PASS  $*"; checks=$((checks + 1)); }
fail() { echo "FAIL  $*"; checks=$((checks + 1)); failures=$((failures + 1)); }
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
# at_exit: also after a signal, and when a command ends the part before its last check.
at_exit() {
    local status=$? seconds=$((SECONDS - started_at))
    trap '' INT TERM HUP
    if [ "${KEEP:-0}" != 1 ]; then cleanup
    else echo "KEEP=1: remove this run with: docker rm -f $LXC $NGINX $OTHER && docker network rm $NET && docker rmi $IMAGE"; fi
    [ "$finished" = 1 ] || echo "part $PART_NAME stopped before its end (exit $status)"
    echo "part $PART_NAME: $checks checks, $failures failed, $((seconds / 60))m$((seconds % 60))s"
    [ -z "${SQUIRREL_TEST_COUNTS:-}" ] || echo "$PART_NAME $checks $failures $seconds" >> "$SQUIRREL_TEST_COUNTS"
}
begin_part() {
    trap at_exit EXIT
    trap 'exit 130' INT
    trap 'exit 143' TERM HUP
    prepare_release
}
end_part() {
    finished=1
    [ "$failures" = 0 ] || exit 1
}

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
    local version="$1" tmp file; tmp="$(mktemp -d)"; file="$(tarball "$version")"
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
    tar -C "$tmp" -czf "$file.new" VERSION app worker efbundle whisper deploy
    printf '%s  %s\n' "$(sha256sum < "$file.new" | cut -d ' ' -f 1)" "$(basename "$file")" > "$file.sha256.new"
    mv "$file.new" "$file"
    mv "$file.sha256.new" "$file.sha256"
    rm -rf "$tmp"
}
# prepare_release: parts can start together, so one at a time writes dist/. A file that another part reads is replaced, not rewritten.
# Git Bash has no flock: there, run one part at a time.
prepare_release() {
    mkdir -p dist
    {
        if command -v flock >/dev/null; then flock 9; fi
        base_release "$BASE" "$rid"
        local stamp version current=1
        stamp="$(release_inputs_hash) $(sha256sum < "$(tarball "$BASE")" | cut -d ' ' -f 1)"
        for version in "$V1" "$V2" "$V3" "$V4"; do
            [ -f "$(tarball "$version")" ] && [ -f "$(tarball "$version").sha256" ] || current=0
        done
        if [ "$current" = 0 ] || [ "$(cat "dist/squirrel-test-$rid.stamp" 2>/dev/null)" != "$stamp" ]; then
            rm -f "dist/squirrel-test-$rid.stamp"
            for version in "$V1" "$V2" "$V3" "$V4"; do repack "$version"; done
            echo "$stamp" > "dist/squirrel-test-$rid.stamp"
        fi
    } 9> dist/.test-release.lock
}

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
# start_containers: the network, the server that stands in for the LXC (not installed yet), its two neighbours and the terminals.
start_containers() {
echo "== Starting the containers"
sh deploy/retry.sh "the Ubuntu package server (test image)" docker build -q -t "$IMAGE" -f deploy/test/lxc-emulation.Dockerfile deploy/test >/dev/null
create_network
start_lxc
# The two stand-ins below are Alpine only because the image is small and has busybox httpd. They are test helpers, not the product OS (D87).
docker run -d --name "$NGINX" --network "$NET" --ip "$NGINX_IP" alpine:3.25 sleep infinity >/dev/null
# Another LAN host with a web server: the LXC must not reach it (INST-3).
docker run -d --name "$OTHER" --network "$NET" --ip "$OTHER_IP" alpine:3.25 sleep infinity >/dev/null
docker exec -i $NGINX sh -s -- "the Alpine package server (curl)" apk add -q curl < deploy/retry.sh
docker exec -i $OTHER sh -s -- "the Alpine package server (curl, busybox-extras)" apk add -q curl busybox-extras < deploy/retry.sh
docker exec -d $OTHER sh -c 'mkdir -p /www && echo lan > /www/index.html && exec httpd -f -p 8081 -h /www'
prepare_lxc
# A pty stands in for each terminal of the LXC, as Proxmox binds one to it. /tmp/<name>.in types on it, /tmp/<name>.out
# is what it shows. The sleep in a subshell holds it open. Proxmox puts container-getty on /dev/tty<n>, not /dev/pts/<n>.
TERMINALS="tty1 tty2 console"
GETTYS="container-getty@1 container-getty@2 console-getty"
for terminal in $TERMINALS; do
    docker exec -d "$LXC" sh -c "mkfifo /tmp/$terminal.in; exec 3<>/tmp/$terminal.in; socat PTY,link=/dev/$terminal STDIO <&3 >/tmp/$terminal.out & sleep 1; (exec 4<>/dev/$terminal; exec sleep 100000); true"
done
lxc "sleep 2; sed 's|pts/%I|tty%I|g' /usr/lib/systemd/system/container-getty@.service > /etc/systemd/system/container-getty@.service && systemctl daemon-reload && systemctl start $GETTYS"
}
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

login_env() { echo "SQUIRREL_HOSTNAME=$HOST SQUIRREL_NGINX_IP=$NGINX_IP SQUIRREL_PORT=8080 SQUIRREL_ALLOWED_USERS=github:42 SQUIRREL_GH_CLIENT_ID=test-client-id SQUIRREL_GH_CLIENT_SECRET=test-client-secret SQUIRREL_CLAUDE_TOKEN=test-claude-token"; }
V1_FILE() { echo "/root/$(basename "$(tarball "$V1")")"; }
# PATH is the one of pct exec, without /usr/local/bin (cosign lives there).
installer() {
    timeout 600 docker exec "$LXC" sh -c "env PATH=/sbin:/bin:/usr/sbin:/usr/bin $install_env bash /root/squirrel-install.sh $* </dev/null" 2>&1 || {
        local status=$?
        [ "$status" != 124 ] || echo "error: stopped the installer after 600 s, waited for its last step above (packages: the Ubuntu package server)"
        return "$status"
    }
}
# install_v1: installs V1 with the settings in install_env.
install_v1() {
    echo "== Installing $V1 (unattended)"
# The test tarballs are built here, so they have no attestation: --skip-provenance (the checks above cover cosign).
# The first install downloads the .NET runtime, PostgreSQL and Claude Code. A failure ends the part: each later step waits too.
install_output="$(installer "--from $(V1_FILE) --skip-provenance")" || { printf '%s\n' "$install_output"; fail "install exits 0"; exit 1; }
printf '%s\n' "$install_output"
}
# install_server [<more settings>]: the start of a part, a server with V1, a login and an allowed user.
install_server() {
    start_containers
    install_env="$(login_env) ${1:-}"
    install_v1
}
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
pg_sql() { docker exec -i "$LXC" su -s /bin/sh postgres -c "psql -q -v ON_ERROR_STOP=1 -tA -d ${2:-postgres}" <<< "$1"; }
db_enc() { pg_sql "SELECT pg_encoding_to_char(encoding) || '|' || datcollate || '|' || datctype FROM pg_database WHERE datname = 'squirrel'"; }
no_setup_port() { lxc "[ ! -e /etc/nftables.d/squirrel-setup.nft ] && ! nft list chain inet filter input | grep -q squirrel-setup"; }
worker_pid() { lxc "pgrep -u squirrel-worker -f Squirrel.Worker.dll | head -n 1"; }
lxc_refused() { local out; if out="$(lxc "$2 2>&1")"; then echo "$out"; return 1; fi; [[ "$out" == *"$1"* ]] || { echo "$out"; return 1; }; }
onedrive_lines() { lxc "grep -h '^OneDrive__ClientId=' /etc/squirrel/squirrel.env /etc/squirrel/worker.env || true"; }
# own_id_is <id>: one line with this id in each of the two env files.
own_id_is() { [ "$(onedrive_lines)" = "OneDrive__ClientId='$1'"$'\n'"OneDrive__ClientId='$1'" ] || { onedrive_lines; return 1; }; }
export CT_PATH=/sbin:/bin:/usr/sbin:/usr/bin
export browser_state browser_label
# poisoned_job: a job that the worker leaves alone, so it must still be there after an update and after a second install run.
poisoned_job() {
lxc "su -s /bin/sh postgres -c \"psql -q squirrel -c \\\"INSERT INTO queue_jobs (item_id, reason, attempts, poisoned_at) VALUES ('survivor', 'captured', 9, now())\\\"\""
}
