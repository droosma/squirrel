# shellcheck shell=bash
# Part "update" of test-install.sh: update, rollback, a broken update, old databases, the latest release, update in the
# container and from the app, the nightly OS update and the failure control.
# shellcheck source=SCRIPTDIR/common.sh
. deploy/test/install/common.sh
begin_part
install_server ""
echo "== A guest from v0.12.1: no child users, no doas rule, no claude.env, the token in worker.env (SEC-12-05 follow-up)"
# The update of v0.12.1 calls only "tools" and "runtime" of the new script: the old layout must be rebuilt by that path (no children call).
lxc "systemctl stop squirrel-worker; sed -i '/^SQUIRREL_MEDIA_USER=/d;/^SQUIRREL_CLAUDE_USER=/d' /etc/squirrel/worker.env; printf \"SQUIRREL_CLAUDE_TOKEN='test-claude-token'\\nCLAUDE_CODE_OAUTH_TOKEN='test-claude-token'\\n\" >> /etc/squirrel/worker.env; rm -f /etc/squirrel/claude.env /etc/doas.conf; userdel squirrel-media; userdel squirrel-claude; chown squirrel-worker:squirrel-worker /var/lib/squirrel-exchange; groupadd -f --system squirrel-claude; systemctl start squirrel-worker"
check "the old layout has no child users and the token in worker.env" lxc "! id squirrel-media && ! id squirrel-claude && grep -q test-claude-token /etc/squirrel/worker.env && [ ! -e /etc/squirrel/claude.env ]"

echo "== Update to $V2 (data must survive)"
# An item without an owner, as a release before item ownership left it: the worker of the new release queues the owner-backfill job for it (#570).
lxc "su -s /bin/sh postgres -c \"psql -q -v ON_ERROR_STOP=1 squirrel -c \\\"INSERT INTO captures (id, schema_version, url, source_type, status, captured_at, received_at, client) VALUES ('unowned', 2, 'https://example.com/unowned', 'web', 'summarised', now(), now(), 'test')\\\"\""
poisoned_job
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

echo "== --help and an unknown argument change nothing (#1238)"
# There is a previous release ($V1), so a rollback that runs would show here.
server_state() { lxc "readlink /opt/squirrel/current; cat /opt/squirrel/previous; sha256sum /var/lib/squirrel/update-state.json; ls -l --time-style=full-iso /var/backups/squirrel; systemctl show -p MainPID -p ActiveEnterTimestampMonotonic squirrel-web squirrel-worker postgresql; sha256sum /usr/local/lib/squirrel/ytdlp/yt-dlp; dpkg-query -W | sha256sum"; }
server_commands="$(lxc "find /usr/local/bin /usr/bin -name 'squirrel-*' -printf '%f\\n' -o -path /usr/bin/update -printf '%f\\n' | sort -u")"
helps() { local out; out="$(lxc "$1 $2")" || return 1; echo "$out"; [[ "$out" == "usage: $1"* ]]; }
refuses() {
    local out rc=0 name="${1/#squirrel-update/update}"
    out="$(lxc "$1 --wrong </dev/null 2>&1")" || rc=$?
    if [ "$rc" != 0 ] && [[ "$out" == *"usage: $1"* || "$out" == *"usage: $name"* || "$out" == *"is not known"* ]]; then return 0; fi
    echo "$rc $out"; return 1
}
state_before="$(server_state)"
echo "release before: $(lxc "readlink /opt/squirrel/current")"
for command in $server_commands; do
    for flag in --help -h; do check "$command $flag shows help" helps "$command" "$flag"; done
    lxc "$command --help" | sed 's/^/      /'
done
echo "release after --help: $(lxc "readlink /opt/squirrel/current")"
for command in $server_commands; do check "$command --wrong stops" refuses "$command"; done
{ lxc "squirrel-rollback --wrong 2>&1" || true; } | sed 's/^/      /'
echo "release after --wrong: $(lxc "readlink /opt/squirrel/current")"
check "--help and --wrong changed no release, state, backup, service or package" [ "$(server_state)" = "$state_before" ]
# Both use the current release ($V2), which squirrel-update would accept as "already current" without the checks.
# --skip-provenance: only the checksum can stop these two.
check "squirrel-update refuses a tarball without its .sha256" fails lxc "cp /root/$(basename "$(tarball "$V2")") /tmp/nosum.tar.gz && squirrel-update --from /tmp/nosum.tar.gz --skip-provenance"
check "squirrel-update refuses a wrong checksum" fails lxc "cp /root/$(basename "$(tarball "$V2")") /tmp/badsum.tar.gz && printf '%064d  badsum.tar.gz\n' 0 > /tmp/badsum.tar.gz.sha256 && squirrel-update --from /tmp/badsum.tar.gz --skip-provenance"
# The command $2 in the LXC must fail with a message that contains $1.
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

echo "== squirrel-update from the newest release (D55, #1176; a fake github.com on loopback, nftables allows lo)"
GITHUB=http://127.0.0.1:8099
RELEASES=/srv/fakegh/droosma/squirrel/releases
# The fake answers 403 to each request to the API and writes down what it was asked.
docker exec -i "$LXC" sh -c 'cat > /srv/fakegh.sh && chmod 0755 /srv/fakegh.sh' <<'EOF'
#!/bin/sh
read -r method path _
while read -r line && [ "$line" != "$(printf '\r')" ]; do :; done
echo "$method $path" >> /srv/fakegh.asked
empty() { printf 'HTTP/1.1 %s\r\nContent-Length: 0\r\nConnection: close\r\n\r\n' "$1"; }
file="/srv/fakegh$path"
case "$path" in /repos/* | /api/*) empty "403 Forbidden"; exit ;; esac
if [ -f "$file.response" ]; then cat "$file.response"
elif [ -f "$file" ]; then
    printf 'HTTP/1.1 200 OK\r\nContent-Length: %s\r\nConnection: close\r\n\r\n' "$(stat -c %s "$file")"
    [ "$method" = HEAD ] || cat "$file"
else empty "404 Not Found"
fi
EOF
# answers <path under releases> <status> [header]
answers() { lxc "mkdir -p \$(dirname $RELEASES/$1) && printf 'HTTP/1.1 $2\r\n${3:-X-Fake: 1}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n' > $RELEASES/$1.response"; }
# serve_latest <tag>: releases/latest redirects to the page of that tag.
serve_latest() { answers latest "302 Found" "Location: $GITHUB/droosma/squirrel/releases/tag/$1"; }
# publish <tag> <version of the tarball>: the release files under the names of the tag. No .sigstore.json.
publish() {
    local name; name="squirrel-${1#v}-$rid.tar.gz"
    lxc "mkdir -p $RELEASES/download/$1 && cp /root/$(basename "$(tarball "$2")") $RELEASES/download/$1/$name && cd $RELEASES/download/$1 && sha256sum $name > $name.sha256"
}
publish "v$V4" "$V4"
# A release whose file is an older, genuine version: squirrel-update must not install it (no downgrade).
publish v0.0.9-test9 "$V1"
serve_latest "v$V4"
docker exec -d "$LXC" socat TCP-LISTEN:8099,bind=127.0.0.1,fork,reuseaddr EXEC:/srv/fakegh.sh
gh_api="SQUIRREL_GITHUB_URL=$GITHUB"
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
check "squirrel-update --version refuses a tag without a release" lxc_refused "release v9.9.9 of droosma/squirrel has no file for $rid (HTTP 404)" "$gh_api squirrel-update --version v9.9.9"
check "current release is still $V4" current_is "$V4"

echo "== update inside the container (#876): the command of the owner, with the PATH of pct enter and pct exec"
CT_ENV="env PATH=$CT_PATH SQUIRREL_GITHUB_URL=$GITHUB"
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
V4_NAME="$(basename "$(tarball "$V4")")"
DL4=$RELEASES/download/v$V4
no_bundle() { lxc "rm -f $DL4/$V4_NAME.sigstore.json"; }
state_file=/var/lib/squirrel/update-state.json
ALL_STEPS='["download","verify","quiet","backup","install","database","restart","check"]'
# state_step <state> <step> <all steps>: the state file has that end and each step once, in order, with its time.
state_step() {
    lxc "cat $state_file" | jq -e --arg state "$1" --arg step "$2" --argjson all "$3" \
        '.state == $state and .step == $step and [.steps[].step] == $all and .stepAt == .steps[-1].at
         and ([.startedAt, .steps[].at, .time] | . == sort and all(. != null))' >/dev/null || { lxc "cat $state_file"; return 1; }
}
# step_times: the steps of the last update and their seconds.
step_times() { lxc "cat $state_file" | jq -r '[.steps[], {at: .time}] as $s | range($s | length - 1) | "    \($s[.].step): \(($s[. + 1].at | fromdate) - ($s[.].at | fromdate)) s"'; }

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
lxc "cp $DL4/$V4_NAME.sha256 /root/sha.v4 && printf '%064d  $V4_NAME\n' 0 > $DL4/$V4_NAME.sha256"
check "update: wrong checksum: exit 1, no backup, no restart" refused "checksum mismatch" update
lxc "cp /root/sha.v4 $DL4/$V4_NAME.sha256"
check "update: wrong checksum: it failed at its step" state_step failed verify '["download","verify"]'
check "update: missing .sigstore.json: exit 1, no backup, no restart" refused "sigstore.json is missing" update
lxc "cp /root/other-artifact.sigstore.json $DL4/$V4_NAME.sigstore.json"
check "update: wrong .sigstore.json: exit 1, no backup, no restart" refused "has no valid build provenance" update
no_bundle
check "update: GitHub does not answer: exit 1, says what to do" refused "no answer from http://127.0.0.1:1: check that this server reaches it and run update again" SQUIRREL_GITHUB_URL=http://127.0.0.1:1 update
answers latest "403 Forbidden"
check "update: GitHub refuses with 403: says that the address made too many requests" refused "(HTTP 403): this address made too many requests. Try again later" update
answers latest "429 Too Many Requests" "Retry-After: 270"
check "update: GitHub refuses with 429: says after how many minutes to try again" refused "Try again in 5 minutes" update
serve_latest nightly
check "update: the newest release is no version: exit 1" refused "names no newest release" update
serve_latest "v$V4-rc1"
check "update: the newest release is a pre-release: exit 1" refused "names no newest release" update
answers "download/v$V4/$V4_NAME" "429 Too Many Requests" "Retry-After: 60"
serve_latest "v$V4"
check "update: the release file is refused: says so" refused "Try again in 1 minute" update
lxc "rm $RELEASES/download/v$V4/$V4_NAME.response"

job_runs
check "update: a job runs for the whole wait: exit 1, nothing changed" refused "a job still runs (named above): nothing changed" SQUIRREL_QUIET_WAIT=3 update --skip-provenance
names_job() { local out; out="$(in_ct SQUIRREL_QUIET_WAIT=1 update --skip-provenance)" && return 1; [[ "$out" == *"running: pipeline job, queued"* ]] || { echo "$out"; return 1; }; }
check "update: the message names the running job" names_job
job_done
lxc "printf '#!/bin/sh\nexit 1\n' > /usr/local/bin/pg_dump && chmod 0755 /usr/local/bin/pg_dump"
check "update: the backup fails: exit 1, nothing changed" refused "the backup failed: nothing changed" update --skip-provenance
check "update: the backup fails: it failed at its step" state_step failed backup '["download","verify","quiet","backup"]'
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
lxc "cp /root/other-artifact.sigstore.json $DL4/$V4_NAME.sigstore.json"
backup_before="$(ct_backup)"
temporary_before="$(lxc "ls -d /tmp/tmp.* 2>/dev/null | wc -l")"
sleep 1   # backup names have a resolution of one second
owner_output="$(in_ct update)" && owner_rc=0 || owner_rc=$?
echo "--- update (exit $owner_rc)"; printf '%s\n' "$owner_output"; echo "---"
lxc "rm /usr/local/sbin/cosign"
no_bundle
check "update: a newer release, no argument: exit 0" [ "$owner_rc" = 0 ]
check "update: prints the old and the new release" grep -qx "release: $V1 -> $V4" <<< "$owner_output"
check "update: $V4 runs" current_is "$V4"
check "update: /health is 200" healthy
check "update from the terminal: the state has each step once, in order" state_step "done" check "$ALL_STEPS"
echo "--- the steps of this update"; step_times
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

publish "v$V3" "$V3"
serve_latest "v$V3"
not_healthy() { local out; if out="$(in_ct update --skip-provenance)"; then echo "$out"; return 1; fi; [[ "$out" == *"release $V3 is not healthy, switching back to $V4"* ]] || { echo "$out"; return 1; }; }
check "update: the newest release is not healthy: exit 1" not_healthy
check "update: the old release runs" current_is "$V4"
check "update: /health is 200 after the way back" healthy
check "update: a failed health check gives back and then failed" state_step failed back '["download","verify","quiet","backup","install","database","restart","check","back"]'
# The old release is not healthy either: /health does not answer for both.
docker exec -i "$LXC" sh -c 'cat > /usr/local/bin/curl && chmod 0755 /usr/local/bin/curl' <<'STUB'
#!/bin/sh
case "$*" in */health*) exit 22 ;; esac
exec /usr/bin/curl "$@"
STUB
both_unhealthy() { local out; if out="$(in_ct update --skip-provenance)"; then echo "$out"; return 1; fi; [[ "$out" == *"release $V4 is not healthy either"* ]] || { echo "$out"; return 1; }; }
check "update: the old release is not healthy either: exit 1, says so" both_unhealthy
lxc "rm /usr/local/bin/curl"
check "update: the old release is not healthy either: failed at check, after back" \
    lxc "jq -e '.state == \"failed\" and .step == \"check\" and ([.steps[].step][-2:] == [\"check\",\"back\"]) and .stepAt == .steps[-2].at' $state_file"
check "update: after that, $V4 is current" current_is "$V4"
for _ in $(seq 30); do healthy >/dev/null 2>&1 && break; sleep 2; done
check "update: /health is 200 when the old release answers again" healthy
serve_latest "v$V4"

echo "== update from the app (#878): the web host leaves the file 'update'"
requests=/var/lib/squirrel/requests
as_web() { lxc "su -s /bin/sh squirrel -c '$1'"; }
# state_has <jq filter>: waits until the state file matches.
state_has() { lxc "for i in \$(seq 1200); do jq -e '$1' $state_file >/dev/null 2>&1 && exit 0; sleep 0.2; done; cat $state_file; journalctl -u squirrel-app-update --no-pager | tail -n 20; exit 1"; }
request_gone() { lxc "for i in \$(seq 200); do [ ! -e $requests/$1 ] && [ ! -L $requests/$1 ] && exit 0; sleep 0.1; done; ls -l $requests; exit 1"; }
app_unit_ends() { lxc "for i in \$(seq 600); do systemctl is-active --quiet squirrel-app-update || exit 0; sleep 0.2; done; exit 1"; }
web_started() { lxc "systemctl show -p ActiveEnterTimestampMonotonic --value squirrel-web"; }
unit_starts() { lxc "journalctl --no-pager | grep -c 'Started squirrel-app-update' || true"; }
lxc "printf '#!/bin/sh\nexit 0\n' > /usr/local/sbin/cosign && chmod 0755 /usr/local/sbin/cosign"
lxc "systemctl set-environment SQUIRREL_GITHUB_URL=$GITHUB SQUIRREL_QUIET_WAIT=120"
old_release || fail "back to $V1 before the update from the app"
lxc "cp /root/other-artifact.sigstore.json $DL4/$V4_NAME.sigstore.json"
answers latest "429 Too Many Requests" "Retry-After: 270"
lxc "rm -f $state_file"
as_web "touch $requests/update"
check "app update: GitHub refuses: the state names the reason, not the log" state_has '.state == "failed" and (.message | contains("too many requests. Try again in 5 minutes"))'
app_unit_ends || fail "the refused app update unit ends"
check "app update: a refused update changed nothing" current_is "$V1"
serve_latest "v$V4"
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
check "app update: the state has each step once, in order" state_step "done" check "$ALL_STEPS"
echo "--- the steps of the update from the app"; step_times
check "app update: no secret in the state file" lxc "! grep -qE 'test-claude-token|test-client-secret|Password=' $state_file"
echo "--- state after a good update"; lxc "cat $state_file"

lxc "cp /root/other-artifact.sigstore.json $RELEASES/download/v$V3/$(basename "$(tarball "$V3")").sigstore.json"
serve_latest "v$V3"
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
lxc "rm /usr/local/sbin/systemd-run /usr/local/sbin/cosign; systemctl unset-environment SQUIRREL_GITHUB_URL SQUIRREL_QUIET_WAIT; systemctl reset-failed"
serve_latest "v$V4"
no_bundle

echo "== The download shows how far it is (#1171)"
# A curl of its own for the tarball only: half the file, then it waits, so the state in between can be read.
docker exec -i "$LXC" sh -c 'cat > /usr/local/sbin/curl && chmod 0755 /usr/local/sbin/curl' <<'STUB'
#!/bin/sh
case "$*" in *-L\ -o\ *.tar.gz\ http*) ;; *) exec /usr/bin/curl "$@" ;; esac
prev=""
for arg in "$@"; do
    case "$prev" in -D) headers="$arg" ;; -o) out="$arg" ;; esac
    prev="$arg"
done
printf 'HTTP/1.1 200 OK\r\ncontent-length: 4000\r\n' > "$headers"
head -c 1000 /dev/zero > "$out"
while [ ! -e /tmp/finish-download ]; do sleep 0.2; done
exec /usr/bin/curl "$@"
STUB
old_release || fail "back to $V1 before the slow download"
# The fake cosign below accepts any bundle.
lxc "echo '{}' > $DL4/$V4_NAME.sigstore.json"
lxc "printf '#!/bin/sh\nexit 0\n' > /usr/local/sbin/cosign && chmod 0755 /usr/local/sbin/cosign; rm -f /tmp/finish-download"
start_update "" ""
check "update: during the download the state has its bytes and size" state_has '.state == "running" and .step == "download" and .bytes == 1000 and .size == 4000'
lxc "touch /tmp/finish-download"
update_ends || fail "the slow update ends"
check "update: the slow download ends well" [ "$(update_rc)" = 0 ]
check "update: after the download no bytes are left in the state" state_has '.state == "done" and .bytes == null and .size == null'
lxc "rm /usr/local/sbin/curl /tmp/finish-download"

echo "== The update from the previous release, whose script writes no steps (#1171)"
old_release || fail "back to $V1 before the update by the old script"
git cat-file -e 'v0.28.0^{commit}' 2>/dev/null || git fetch -q --depth=1 origin tag v0.28.0
previous_script="$(mktemp)"; git show v0.28.0:deploy/proxmox/install/squirrel.sh > "$previous_script"
docker cp "$previous_script" "$LXC:/usr/local/lib/squirrel/squirrel.sh"
rm -f "$previous_script"
lxc "chmod 0755 /usr/local/lib/squirrel/squirrel.sh; rm -f $state_file"
# That script asks the API of GitHub, which this fake refuses: it updates from the files.
check "the script of v0.28.0 updates to this release" in_ct update --from "$DL4/$V4_NAME"
check "after it $V4 runs" current_is "$V4"
check "its state has no steps and ends as done" state_has '.state == "done" and .step == null and (has("steps") | not)'
check "the new script is installed" lxc "grep -q '^step() {' /usr/local/lib/squirrel/squirrel.sh"
lxc "rm /usr/local/sbin/cosign"
no_bundle

echo "== squirrel-install.sh with --version (the path of a first installation) while the API refuses"
install_env="$install_env SQUIRREL_GITHUB_URL=$GITHUB"
lxc ": > /srv/fakegh.asked"
check "the installer gets release $V4 by its tag" installer "--version v$V4 --skip-provenance"
check "the installer asked for the three files of the tag and for no API" lxc "[ \"\$(grep -c '^GET /droosma/squirrel/releases/download/v$V4/' /srv/fakegh.asked)\" = 3 ] && ! grep -qE ' /(repos|api)/' /srv/fakegh.asked"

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

end_part
