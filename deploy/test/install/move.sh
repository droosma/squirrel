# shellcheck shell=bash
# Part "move" of test-install.sh: export, import, both through the app, and ct/squirrel.sh on the Proxmox host (dry run).
# shellcheck source=SCRIPTDIR/common.sh
. deploy/test/install/common.sh
begin_part
install_server "SQUIRREL_MS_ACCOUNTS=personal SQUIRREL_MEDIA=on SQUIRREL_AZURE_SPEECH_ENDPOINT=https://example.cognitiveservices.azure.com SQUIRREL_AZURE_SPEECH_KEY=test-key"
pg_sql "INSERT INTO captures (id, schema_version, url, source_type, status, captured_at, received_at, client) VALUES ('export-880', 2, 'https://example.com/export', 'web', 'summarised', now(), now(), 'test')" squirrel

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

# The import starts from a server A without the data and the media settings of the export cases.
docker rm -f "$LXC" >/dev/null
start_lxc
prepare_lxc >/dev/null
install_env="SQUIRREL_NGINX_IP=$NGINX_IP SQUIRREL_PORT=8080"
installer "--from $(V1_FILE) --skip-provenance" >/dev/null || fail "install A"

echo "== squirrel-import (#881): an export of server A on a new server B"
A="$LXC" A_IP="$LXC_IP" B_IP="${LXC_IP%.*}.11"
on_a() { LXC="$A" LXC_IP="$A_IP" PORT=8080; }
on_b() { LXC="$B" LXC_IP="$B_IP" PORT=8181; }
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
installer "--from $(V1_FILE) --skip-provenance" >/dev/null || fail "install B"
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


end_part
