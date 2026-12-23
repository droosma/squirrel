#!/usr/bin/env bash
# Docker test: the update CLI on Ubuntu 24.04 (runtime, QuickJS, cosign, children, yt-dlp, wait-quiet). Needs Docker and network, no systemd.
# Usage: deploy/test/test-ops-ubuntu.sh
# shellcheck disable=SC2016,SC2034 # the checks are eval'd strings
set -u
here="$(cd "$(dirname "$0")" && pwd)"

if [ "${1:-}" != --inside ]; then
    exec docker run --rm -v "$here/..:/repo:ro" ubuntu:24.04 bash /repo/test/test-ops-ubuntu.sh --inside
fi

REPO=/repo/proxmox/install
SH="$REPO/squirrel.sh"
fail=0
check() { if eval "$2"; then echo "ok   $1"; else echo "FAIL $1"; fail=1; fi; }
hashes() { sha256sum /etc/squirrel/worker.env /etc/squirrel/claude.env /etc/doas.conf; }

# Runtime
ls /etc/apt/sources.list.d > /tmp/sources.before
bash "$SH" runtime > /tmp/runtime.log 2>&1; rc=$?
check "runtime: exit 0" '[ $rc = 0 ] || { tail -n 20 /tmp/runtime.log; false; }'
check "runtime: .NET 10 ASP.NET Core runtime" 'dotnet --list-runtimes | grep -q "^Microsoft.AspNetCore.App 10\."'
check "runtime: no new apt source" '[ "$(ls /etc/apt/sources.list.d)" = "$(cat /tmp/sources.before)" ]'
check "runtime: ffmpeg works" 'ffmpeg -version >/dev/null'
check "runtime: cron.daily file is executable" '[ -x /etc/cron.daily/squirrel-ytdlp-update ]'

# QuickJS
case "$(uname -m)" in
    x86_64) qjs_pin=$(sed -n 's/^QJS_SHA256_X86_64=//p' "$SH"); cosign_pin=$(sed -n 's/^COSIGN_SHA256_AMD64=//p' "$SH") ;;
    aarch64) qjs_pin=$(sed -n 's/^QJS_SHA256_AARCH64=//p' "$SH"); cosign_pin=$(sed -n 's/^COSIGN_SHA256_ARM64=//p' "$SH") ;;
esac
check "qjs: SHA-256 equals the pin" '[ "$(sha256sum /usr/local/bin/qjs | cut -d " " -f 1)" = "$qjs_pin" ]'
check "qjs: runs" '[ "$(qjs -e "print(1+1)")" = 2 ]'

# cosign refuses a foreign attestation
mkdir -p /tmp/rel/src && echo 0.0.1 > /tmp/rel/src/VERSION
tar -czf /tmp/rel/t.tgz -C /tmp/rel/src VERSION
(cd /tmp/rel && sha256sum t.tgz > t.tgz.sha256)
cp /repo/test/other-artifact.sigstore.json /tmp/rel/t.tgz.sigstore.json
out="$(bash "$SH" fetch --from /tmp/rel/t.tgz 2>&1)"; rc=$?
check "cosign: foreign attestation refused" '[ $rc = 1 ] && grep -q "has no valid build provenance" <<< "$out"'
check "cosign: v2.6.6" 'cosign version 2>&1 | grep -q "v2.6.6"'

# cosign pin: a wrong digest installs nothing
rm -f /usr/local/bin/cosign
sed -E 's/^(COSIGN_SHA256_[A-Z0-9]+=)./\10/' "$SH" > /tmp/squirrel-badpin.sh
out="$(bash -c 'eval "$(sed "\$d" /tmp/squirrel-badpin.sh)"; need_tools' 2>&1)"; rc=$?
check "cosign pin: wrong digest fails with a SHA-256 message" '[ $rc = 1 ] && grep -q "SHA-256" <<< "$out"'
check "cosign pin: no binary installed" '[ ! -e /usr/local/bin/cosign ]'

# Children
useradd --system squirrel-worker
mkdir -p /etc/squirrel
echo "CLAUDE_CODE_OAUTH_TOKEN='tok-test'" > /etc/squirrel/worker.env
bash "$SH" children > /tmp/children.log 2>&1 || { tail -n 20 /tmp/children.log; fail=1; }
first="$(hashes)"
bash "$SH" children >> /tmp/children.log 2>&1 || { tail -n 20 /tmp/children.log; fail=1; }
check "children: nologin shells" '[ "$(getent passwd squirrel-media squirrel-claude | cut -d: -f7 | sort -u)" = /usr/sbin/nologin ]'
check "children: doas.conf has three permit lines" '[ "$(grep -c "^permit nopass" /etc/doas.conf)" = 3 ]'
check "children: worker runs as squirrel-media" '[ "$(su -s /bin/sh squirrel-worker -c "doas -u squirrel-media id -un")" = squirrel-media ]'
check "children: worker runs as squirrel-browser" '[ "$(su -s /bin/sh squirrel-worker -c "doas -u squirrel-browser id -un")" = squirrel-browser ]'
check "children: worker cannot become root" '! su -s /bin/sh squirrel-worker -c "doas -u root id" >/dev/null 2>&1'
check "children: token only in claude.env" '[ "$(grep -rl tok-test /etc/squirrel)" = /etc/squirrel/claude.env ]'
check "children: second run changes no file" '[ "$(hashes)" = "$first" ]'

# Settings key and root requests (D119, D121). No systemd here: a stub records the systemctl calls of `tools`.
KEY=/etc/squirrel/settings.key
REQ=/var/lib/squirrel/requests
MODEL=/var/lib/squirrel-models/ggml-small.bin
useradd --system --user-group squirrel
# The first run is `runtime`, the second is `tools`: both call ensure_settings.
bash "$SH" runtime > /tmp/settings.log 2>&1 || { tail -n 20 /tmp/settings.log; fail=1; }
check "settings: runtime makes a key of 32 bytes" '[ "$(stat -c %s $KEY)" = 32 ]'
key="$(sha256sum $KEY)"
printf '#!/bin/sh\necho "$@" >> /tmp/systemctl.log\n' > /usr/local/sbin/systemctl
chmod 0755 /usr/local/sbin/systemctl
mkdir -p /tmp/tools/deploy && ln -s /repo/proxmox /tmp/tools/deploy/proxmox
bash "$SH" tools /tmp/tools > /tmp/tools.log 2>&1 || { tail -n 20 /tmp/tools.log; fail=1; }
rm /usr/local/sbin/systemctl
check "settings: the second run keeps the key" '[ "$(sha256sum $KEY)" = "$key" ]'
stat -c '     %U:%G %a %n' $KEY $REQ
check "settings: key is root:squirrel-settings 0640" '[ "$(stat -c "%U:%G %a" $KEY)" = "root:squirrel-settings 640" ]'
check "settings: requests folder is squirrel 0700" '[ "$(stat -c "%U:%G %a" $REQ)" = "squirrel:squirrel 700" ]'
for user in squirrel squirrel-worker; do
    check "settings: $user can read the key" 'su -s /bin/sh $user -c "cat $KEY" >/dev/null'
done
for user in squirrel-media squirrel-browser squirrel-claude; do
    check "settings: $user cannot read the key" 'id $user >/dev/null && ! su -s /bin/sh $user -c "cat $KEY" >/dev/null 2>&1'
done
check "requests: both units installed, the path unit enabled" '[ -f /etc/systemd/system/squirrel-requests.path ] && [ -f /etc/systemd/system/squirrel-requests.service ] && grep -qx "enable --now squirrel-requests.path" /tmp/systemctl.log'

# A stored Claude token (D122): the folder as the worker unit makes it, the file as the worker writes it, the installed launcher.
TOKEN=/run/squirrel-claude/token
LAUNCHER=/usr/local/lib/squirrel/squirrel-claude-run.sh
prestart="$(sed -n 's/^ExecStartPre=+\(.*squirrel-claude.*\)$/\1/p' "$REPO/squirrel-worker.service")"
eval "$prestart"
printf '#!/bin/sh\nprintf "%%s\\n" "$CLAUDE_CODE_OAUTH_TOKEN"\n' > /usr/local/bin/fake-claude
chmod 0755 /usr/local/bin/fake-claude
claude_sees() { su -s /bin/sh squirrel-worker -c "doas -u squirrel-claude $LAUNCHER /usr/local/bin/fake-claude"; }
seen="$(claude_sees)"
check "token: no stored token, claude gets the value of claude.env" '[ "$seen" = tok-test ]'
stored='sk-ant-a'\''b"c$HOME$(id)`id`\n-end'
printf '%s\n' "$stored" | su -s /bin/sh squirrel-worker -c "umask 027; cat > $TOKEN"
seen="$(claude_sees)"
check "token: claude gets the stored token unchanged" '[ "$seen" = "$stored" ]'
stat -c '     %U:%G %a %n' /run/squirrel-claude $TOKEN
check "token: folder is squirrel-worker:squirrel-claude 2750" '[ "$(stat -c "%U:%G %a" /run/squirrel-claude)" = "squirrel-worker:squirrel-claude 2750" ]'
check "token: file is squirrel-worker:squirrel-claude 0640" '[ "$(stat -c "%U:%G %a" $TOKEN)" = "squirrel-worker:squirrel-claude 640" ]'
check "token: squirrel-claude can read the file" 'su -s /bin/sh squirrel-claude -c "cat $TOKEN" >/dev/null'
for user in squirrel-media squirrel-browser; do
    check "token: $user cannot read the file" 'id $user >/dev/null && ! su -s /bin/sh $user -c "cat $TOKEN" >/dev/null 2>&1'
done
eval "$prestart"
seen="$(claude_sees)"
check "token: the next service start keeps the file" '[ "$seen" = "$stored" ]'
rm $TOKEN

# A fake release and model, so the action whisper-model needs no download.
mkdir -p /opt/squirrel/current/whisper
echo fake-model > /tmp/model.bin
echo "$(sha256sum /tmp/model.bin | cut -d " " -f 1)  ggml-small.bin" > /opt/squirrel/current/whisper/ggml-small.bin.sha256
requests() { out="$(SQUIRREL_WHISPER_MODEL_URL=file:///tmp/model.bin bash /usr/local/lib/squirrel/squirrel.sh requests 2>&1)"; rc=$?; printf '     %s\n' "${out//$'\n'/$'\n     '}"; }
ask() { su -s /bin/sh squirrel -c "$1"; }
ask "touch $REQ/whisper-model"
requests
check "requests: whisper-model runs the action once" '[ $rc = 0 ] && [ "$(grep -c "downloading ggml-small.bin" <<< "$out")" = 1 ] && cmp /tmp/model.bin $MODEL'
check "requests: the file is removed" '[ -z "$(ls -A $REQ)" ]'
requests
check "requests: an empty folder does nothing" '[ $rc = 0 ] && [ -z "$out" ]'
rm -f $MODEL
echo keep > /tmp/victim
ask "touch $REQ/unknown $REQ/.hidden && ln -s /tmp/victim $REQ/whisper-model && mkdir $REQ/close-setup && ln -s /tmp $REQ/dirlink"
# No file can be named "../x": the nearest is a link that points to ../x, outside the folder.
ask "ln -s ../x $REQ/x"
touch /var/lib/squirrel/x
requests
check "requests: a link, a folder and unknown names run no action" '[ $rc = 0 ] && ! grep -q "^==> Request" <<< "$out" && [ ! -e $MODEL ]'
check "requests: they are all deleted" '[ -z "$(ls -A $REQ)" ]'
check "requests: nothing outside the folder changed" '[ "$(cat /tmp/victim)" = keep ] && [ -e /var/lib/squirrel/x ] && [ -d /tmp ]'
ask "touch $REQ/close-setup $REQ/whisper-model"
echo "0000000000000000000000000000000000000000000000000000000000000000  ggml-small.bin" > /opt/squirrel/current/whisper/ggml-small.bin.sha256
requests
check "requests: a failed action fails the run, the other request still runs" '[ $rc = 1 ] && grep -q "nothing to close" <<< "$out" && [ -z "$(ls -A $REQ)" ] && [ ! -e $MODEL ]'
check "model: the failure reason is readable by the worker" 'su -s /bin/sh squirrel-worker -c "cat $MODEL.failed" | grep -q "does not match the pinned SHA-256"'

# Too little disk space: a df stub that reports 500 MB free. Nothing is downloaded.
echo "$(sha256sum /tmp/model.bin | cut -d " " -f 1)  ggml-small.bin" > /opt/squirrel/current/whisper/ggml-small.bin.sha256
printf '#!/bin/sh\necho header\necho "disk 1000000 488000 512000 49%% /"\n' > /usr/local/sbin/df
chmod 0755 /usr/local/sbin/df
ask "touch $REQ/whisper-model"
requests
check "model: too little disk space fails with the reason and downloads nothing" '[ $rc = 1 ] && grep -qx "not enough free disk space for the model: 500 MB free, 1024 MB needed" $MODEL.failed && ! grep -q downloading <<< "$out" && [ ! -e $MODEL ]'
rm /usr/local/sbin/df

# The nightly job (cmd_os_upgrade) calls retry_whisper_model; the script without its last line defines the functions.
retry() { SQUIRREL_WHISPER_MODEL_URL=file:///tmp/model.bin bash -c 'eval "$(sed "\$d" /usr/local/lib/squirrel/squirrel.sh)"; retry_whisper_model' 2>&1; }
out="$(retry)"
check "model: the nightly retry downloads it and removes the reason" 'cmp /tmp/model.bin $MODEL && [ ! -e $MODEL.failed ]'
rm -f $MODEL
out="$(retry)"
check "model: the nightly retry does nothing without a failed download" '[ -z "$out" ] && [ ! -e $MODEL ]'

# yt-dlp
bash "$REPO/squirrel-ytdlp-update.sh" > /tmp/ytdlp.log 2>&1 || { tail -n 20 /tmp/ytdlp.log; fail=1; }
check "yt-dlp: installed" '/usr/local/lib/squirrel/ytdlp/yt-dlp --version >/dev/null'
check "yt-dlp: second run is current" 'bash "$REPO/squirrel-ytdlp-update.sh" 2>&1 | grep -q "is current"'

# yt-dlp tamper: one byte of the binary changed
case "$(uname -m)" in x86_64) asset=yt-dlp_linux ;; aarch64) asset=yt-dlp_linux_aarch64 ;; esac
mkdir /tmp/ytrel
for f in SHA2-256SUMS SHA2-256SUMS.sig "$asset"; do
    curl -fsSL --retry 3 -o "/tmp/ytrel/$f" "https://github.com/yt-dlp/yt-dlp/releases/latest/download/$f" || { echo "FAIL download $f"; fail=1; }
done
orig=$(od -An -tu1 -j100 -N1 "/tmp/ytrel/$asset")
printf '%b' "\\x$(printf %02x $(((orig + 1) % 256)))" | dd of="/tmp/ytrel/$asset" bs=1 seek=100 conv=notrunc 2>/dev/null
before="$(sha256sum /usr/local/lib/squirrel/ytdlp/yt-dlp)"
out="$(YTDLP_RELEASE_URL=file:///tmp/ytrel bash "$REPO/squirrel-ytdlp-update.sh" 2>&1)"; rc=$?
check "yt-dlp tamper: refused" '[ $rc = 1 ] && grep -q "SHA-256 of $asset" <<< "$out"'
check "yt-dlp tamper: old binary stays" '[ "$(sha256sum /usr/local/lib/squirrel/ytdlp/yt-dlp)" = "$before" ]'

# wait-quiet: a queue_jobs table with the columns that the command reads
{ DEBIAN_FRONTEND=noninteractive apt-get install -y -q postgresql && pg_ctlcluster 16 main start; } > /tmp/pg.log 2>&1 || { tail -n 20 /tmp/pg.log; fail=1; }
sql() { su -s /bin/sh postgres -c "psql -q -v ON_ERROR_STOP=1 -d ${2:-squirrel} -c \"$1\"" || { echo "FAIL sql: $1"; fail=1; }; }
quiet() { start=$SECONDS; out="$(bash "$SH" wait-quiet "$1" 2>&1)"; rc=$?; took=$((SECONDS - start)); echo "     wait-quiet $1: exit $rc after $took s: $out"; }
sql "CREATE DATABASE squirrel" postgres
sql "CREATE TABLE queue_jobs (id bigint GENERATED ALWAYS AS IDENTITY, kind text, lease_token uuid, visible_at timestamptz NOT NULL DEFAULT now(), poisoned_at timestamptz, enqueued_at timestamptz NOT NULL DEFAULT now())"
quiet 0
check "wait-quiet: empty queue is quiet at once" '[ $rc = 0 ] && [ -z "$out" ] && [ $took -le 2 ]'
# Waiting, expired lease and poisoned: none of them runs.
sql "INSERT INTO queue_jobs (kind) VALUES ('waiting')"
sql "INSERT INTO queue_jobs (kind, lease_token, visible_at) VALUES ('expired', gen_random_uuid(), now() - interval '1 second')"
sql "INSERT INTO queue_jobs (kind, lease_token, visible_at, poisoned_at) VALUES ('poisoned', gen_random_uuid(), now() + interval '1 hour', now())"
sql "INSERT INTO queue_jobs (kind, visible_at) VALUES ('delayed', now() + interval '1 hour')"
quiet 0
check "wait-quiet: waiting, expired and poisoned jobs do not count" '[ $rc = 0 ] && [ -z "$out" ]'
sql "INSERT INTO queue_jobs (kind, lease_token, visible_at, enqueued_at) VALUES ('topic-digest', gen_random_uuid(), now() + interval '1 hour', now() - interval '1 hour')"
quiet 0
check "wait-quiet 0: a leased job is busy, with kind and age" '[ $rc = 1 ] && grep -Eqx "running: topic-digest job, queued 36[0-9]{2} s ago" <<< "$out"'
sql "UPDATE queue_jobs SET kind = NULL WHERE kind = 'topic-digest'"
quiet 2
check "wait-quiet 2: still busy after the time" '[ $rc = 1 ] && [ $took -ge 2 ] && grep -q "^running: pipeline job" <<< "$out"'
sql "UPDATE queue_jobs SET visible_at = now() + interval '3 seconds' WHERE kind IS NULL"
quiet 60
check "wait-quiet: the lease ends during the wait" '[ $rc = 0 ] && [ $took -ge 2 ] && [ $took -lt 30 ]'
quiet soon
check "wait-quiet: a bad argument is a failed check" '[ $rc = 2 ]'
pg_ctlcluster 16 main stop || fail=1
quiet 0
check "wait-quiet: PostgreSQL stopped is a failed check" '[ $rc = 2 ] && grep -q "cannot read the job queue" <<< "$out"'
exit $fail
