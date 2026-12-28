# shellcheck shell=bash
# Part "install" of test-install.sh: the provenance check, the install and what it leaves behind, the console, a second
# run of the installer, media, the first login and the nginx address.
# shellcheck source=SCRIPTDIR/common.sh
. deploy/test/install/common.sh
begin_part
start_containers
check "sshd runs before the install (template stand-in)" lxc "pgrep sshd"
check "before the install every terminal asks for a login (control)" asks_a_login

echo "== Provenance check before the install (D55)"
install_env="$(login_env)"
nothing_installed() { lxc "[ ! -e /opt/squirrel ] && [ ! -e /etc/systemd/system/squirrel-web.service ] && ! dpkg-query -W postgresql-16 aspnetcore-runtime-10.0 >/dev/null 2>&1"; }
refused_with() { local out; if out="$(installer "$2")"; then echo "$out"; return 1; fi; [[ "$out" == *"$1"* && "$out" != *"command not found"* ]] || { echo "$out"; return 1; }; }
check "the install refuses a tarball without its .sigstore.json" refused_with "sigstore.json is missing" "--from $(V1_FILE)"
check "nothing is installed after the refusal" nothing_installed
# The tarball and its checksum are good; the bundle is a real GitHub attestation, but of another file from a branch run.
lxc "mkdir -p /root/wrong && cp $(V1_FILE) $(V1_FILE).sha256 /root/wrong/ && cp /root/other-artifact.sigstore.json /root/wrong/$(basename "$(V1_FILE)").sigstore.json"
check "the install refuses a real attestation of another file (cosign)" refused_with "has no valid build provenance" "--from /root/wrong/$(basename "$(V1_FILE)")"
check "nothing is installed after the cosign refusal" nothing_installed
check "cosign is the pinned v2.6.6 (--new-bundle-format)" lxc "cosign version 2>&1 | grep -qE 'GitVersion: +v2\.6\.6'"

install_v1
anonymous_post_is_401() {
    local headers
    headers="$(web "-D - -o /dev/null -X POST -H 'content-type: application/json' -d '{}' http://$LXC_IP:8080/api/captures")"
    [[ "$headers" == "HTTP/1.1 401"* ]] && ! grep -qi '^location:' <<< "$headers"
}
runs_as() { lxc "[ \"\$(stat -c %U /proc/\$(pgrep -f '^/usr/bin/dotnet /opt/squirrel/current/$1/'))\" = $2 ]"; }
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
check "a fresh install creates the database as UTF8 | C.UTF-8 | C.UTF-8 (#429)" [ "$(db_enc)" = 'UTF8|C.UTF-8|C.UTF-8' ]
check "/health is 200 from nginx" healthy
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

echo "== Second install run: config change only, with the kept installer (idempotent)"
connection() { lxc "grep ^Postgres__ConnectionString= /etc/squirrel/squirrel.env"; }
before="$(connection)"
poisoned_job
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

echo "== An install without any SQUIRREL_* login or host name ends with the setup link and key"
docker rm -f "$LXC" >/dev/null
start_lxc
prepare_lxc >/dev/null
install_env=""
install_output="$(installer "--from $(V1_FILE) --skip-provenance")" || fail "the install without a login exits 0"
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

end_part
