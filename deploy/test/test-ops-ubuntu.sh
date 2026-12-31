#!/usr/bin/env bash
# Docker test: the update CLI on Ubuntu 24.04 (runtime, QuickJS, cosign, children, squirrel-setup, yt-dlp, wait-quiet). Needs Docker and network, no systemd.
# Usage: deploy/test/test-ops-ubuntu.sh
# shellcheck disable=SC2016,SC2034 # the checks are eval'd strings
set -u
here="$(cd "$(dirname "$0")" && pwd)"

if [ "${1:-}" != --inside ]; then
    # The capabilities are for the network namespace of the setup test (ip netns, nft).
    exec docker run --rm --cap-add NET_ADMIN --cap-add SYS_ADMIN --security-opt apparmor=unconfined -v "$here/..:/repo:ro" ubuntu:24.04 bash /repo/test/test-ops-ubuntu.sh --inside
fi

REPO=/repo/proxmox/install
SH="$REPO/squirrel.sh"
fail=0
check() { if eval "$2"; then echo "ok   $1"; else echo "FAIL $1"; fail=1; fi; }
hashes() { sha256sum /etc/squirrel/worker.env /etc/squirrel/claude.env /etc/doas.conf; }

# Runtime
ls /etc/apt/sources.list.d > /tmp/sources.before
sh /repo/retry.sh "the Ubuntu package server (runtime, ffmpeg)" sh -c "dpkg --configure -a && bash $SH runtime > /tmp/runtime.log 2>&1"; rc=$?
check "runtime: exit 0" '[ $rc = 0 ] || { tail -n 20 /tmp/runtime.log; false; }'
[ $rc = 0 ] || exit 1
check "runtime: .NET 10 ASP.NET Core runtime" 'dotnet --list-runtimes | grep -q "^Microsoft.AspNetCore.App 10\."'
check "runtime: no new apt source" '[ "$(ls /etc/apt/sources.list.d)" = "$(cat /tmp/sources.before)" ]'
check "runtime: ffmpeg works" 'ffmpeg -version >/dev/null'
check "runtime: cron.daily file is executable" '[ -x /etc/cron.daily/squirrel-ytdlp-update ]'

# #753: another apt run (apt-daily.service) holds a lock. apt locks with fcntl, so flock(1) would not block it.
# hold_lock <file> <seconds>: holds that lock in the background and returns when it is held.
hold_lock() {
    rm -f /tmp/held
    perl -MFcntl -e 'open my $f, ">>", $ARGV[0] or die; my $l = pack("s s x4 q q l x4", F_WRLCK, 0, 0, 0, 0); fcntl($f, F_SETLK, $l) or die "lock: $!"; open my $m, ">", "/tmp/held"; sleep $ARGV[1]' "$1" "$2" &
    holder=$!
    while [ ! -e /tmp/held ] && kill -0 $holder 2>/dev/null; do sleep 0.1; done
}
for lock in /var/lib/apt/lists/lock:update /var/cache/apt/archives/lock:"install --reinstall hostname" /var/lib/dpkg/lock-frontend:"install --reinstall hostname"; do
    file="${lock%%:*}" args="${lock#*:}"
    hold_lock "$file" 8
    start=$SECONDS
    # shellcheck disable=SC2086 # one apt argument per word
    bash "$SH" apt $args > /tmp/apt.log 2>&1; rc=$?
    took=$((SECONDS - start))
    wait $holder
    check "apt: waits for $file and says so" '{ [ $rc = 0 ] && [ $took -ge 5 ] && grep -q "==> Another apt run holds a lock: waiting up to 300 s" /tmp/apt.log; } || { cat /tmp/apt.log; false; }'
done
hold_lock /var/lib/apt/lists/lock 30
out="$(SQUIRREL_APT_LOCK_WAIT=2 bash "$SH" apt update 2>&1)"; rc=$?
kill $holder; wait $holder
check "apt: a lock that stays stops the run and names the reason" '[ $rc != 0 ] && grep -q "another apt run still holds the lock after 2 s" <<< "$out" && grep -q "apt-get update failed" <<< "$out"'
out="$(bash "$SH" apt install no-such-package-753 2>&1)"; rc=$?
check "apt: another failure stops at once, without a wait" '[ $rc = 100 ] && ! grep -q "Another apt run" <<< "$out" && grep -q "apt-get install no-such-package-753 failed" <<< "$out"'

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
check "requests: both units installed, the path unit enabled" '[ -f /etc/systemd/system/squirrel-requests.path ] && [ -f /etc/systemd/system/squirrel-requests.service ] && grep -qx "enable --now squirrel-requests.path squirrel-setup-close.timer" /tmp/systemctl.log'
check "setup: the timer and its service are installed, squirrel-setup is linked" '[ -f /etc/systemd/system/squirrel-setup-close.timer ] && [ -f /etc/systemd/system/squirrel-setup-close.service ] && [ -L /usr/local/bin/squirrel-setup ]'

# #1238: --help of each command of the server shows help and does nothing else. The loop takes each installed link,
# so a new command without help fails here. README.md has a row for each command.
README=/repo/proxmox/README.md
commands="$(find /usr/local/bin /usr/bin -name 'squirrel-*' -printf '%f\n' -o -path /usr/bin/update -printf '%f\n' | sort -u)"
server_state() { { ls -lR --time-style=full-iso /etc/squirrel /etc/cron.daily /opt /var/backups /var/lib/squirrel /var/lib/squirrel-models /var/log/squirrel /usr/local/lib/squirrel /usr/local/bin /run/squirrel-update.lock 2>/dev/null; dpkg-query -W; } | sha256sum; }
before="$(server_state)"
rows=0
for command in $commands; do
    path="$(command -v "$command")"
    out="$("$path" --help 2>&1)"; rc=$?
    usage="$(head -n 1 <<< "$out")" what="$(sed -n 2p <<< "$out")"
    check "help: $command --help is a usage line and one line" '{ [ $rc = 0 ] && [ "$(wc -l <<< "$out")" = 2 ] && [[ "$usage" == "usage: $command" || "$usage" == "usage: $command "* ]] && [ -n "$what" ]; } || { echo "$out"; false; }'
    printf '     %s\n     %s\n' "$usage" "$what"
    short="$("$path" -h 2>&1)"; rc=$?
    check "help: $command -h is the same" '[ $rc = 0 ] && [ "$short" = "$out" ]'
    later="$("$path" --wrong --help 2>&1)"; rc=$?
    check "help: $command --wrong --help is help" '[ $rc = 0 ] && [ "$later" = "$out" ]'
    wrong="$("$path" --wrong 2>&1 </dev/null)"; rc=$?
    if [ "$usage" = "usage: $command" ]; then
        check "help: $command --wrong: exit 2 and the usage" '{ [ $rc = 2 ] && grep -qx "usage: $command" <<< "$wrong"; } || { echo "$rc $wrong"; false; }'
    else
        check "help: $command --wrong stops" '[ $rc != 0 ] || { echo "$wrong"; false; }'
    fi
    if [ "$command" != squirrel-update ]; then
        row="${usage#usage: }"; row="| \`${row//|/\\|}\` | $what"
        check "help: README.md has the row of $command" 'grep -qF -- "$row" "$README" || { echo "$row"; false; }'
        rows=$((rows + 1))
    fi
done
check "help: README.md names no other command" '[ "$(grep -cE "^\| \`(update|squirrel-)" "$README")" = "$rows" ]'
check "help: squirrel.sh <command> --help" '[ "$(bash "$SH" rollback --help | head -n 1)" = "usage: squirrel.sh rollback" ]'
bash "$SH" try --cases --wrong > /dev/null 2>&1; rc=$?
check "help: squirrel-try --cases --wrong stops" '[ $rc != 0 ]'
bash "$SH" try --cases wrong > /dev/null 2>&1; rc=$?
check "help: squirrel-try --cases with a step stops" '[ $rc != 0 ]'
check "help: no command changed a file or a package" '[ "$(server_state)" = "$before" ]'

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
token_check() { su -s /bin/sh squirrel-worker -c "doas -u squirrel-claude $LAUNCHER --check-token"; }
seen="$(token_check)"
check "token check: claude.env with a token is set" '[ "$seen" = set ]'
cp -p /etc/squirrel/claude.env /tmp/claude.env.keep
sed -i '/^CLAUDE_CODE_OAUTH_TOKEN=/d' /etc/squirrel/claude.env
seen="$(token_check)"
check "token check: claude.env without a token is not set" '[ "$seen" = "not set" ]'
cp -p /tmp/claude.env.keep /etc/squirrel/claude.env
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
# A rollback keeps the installed launcher, so match_claude_env decides if the stored token stays.
rollback_to() { bash -c 'ensure_children() { :; }; eval "$(sed -n "/^match_claude_env() {/,/^}/p" "$1")"; WORKER_ENV=/nonexistent; match_claude_env "$2"' _ "$SH" "$1"; }
mkdir -p /tmp/newer/deploy/proxmox/install /tmp/older/deploy/proxmox/install
cp "$LAUNCHER" /tmp/newer/deploy/proxmox/install/
echo '. /etc/squirrel/claude.env' > /tmp/older/deploy/proxmox/install/squirrel-claude-run.sh
rollback_to /tmp/newer
check "token: a rollback to a release with stored settings keeps the file" '[ -e $TOKEN ]'
rollback_to /tmp/older
seen="$(claude_sees)"
check "token: a rollback to a release without them removes it, claude gets claude.env" '[ ! -e $TOKEN ] && [ "$seen" = tok-test ]'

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

# squirrel-setup (D126). The namespace "ct" is the LXC (eth0 10.77.0.2/24) and this one is the network around it: 10.77.0.1 is in
# the subnet of the container, 10.88.0.1 is not. ct runs the ruleset of the installer. A stub stands in for the key command of
# the web host (tests/Squirrel.Api.Web.Tests has its tests); systemctl records its calls.
sh /repo/retry.sh "the Ubuntu package server (nftables, strace)" sh -c 'dpkg --configure -a && DEBIAN_FRONTEND=noninteractive apt-get install -y -q nftables iproute2 netcat-openbsd strace > /tmp/net.log 2>&1' || { tail -n 20 /tmp/net.log; exit 1; }
{ ip netns add ct && ip link add host0 type veth peer name eth0 netns ct; } || { echo "FAIL the network namespace"; fail=1; }
ip addr add 10.77.0.1/24 dev host0 && ip link set host0 up && ip addr add 10.88.0.1/32 dev lo && ip link set lo up
ip -n ct addr add 10.77.0.2/24 dev eth0 && ip -n ct link set eth0 up && ip -n ct link set lo up && ip -n ct route add 10.88.0.0/24 via 10.77.0.1
ct() { ip netns exec ct "$@"; }
printf '#!/bin/sh\necho "$@" >> /tmp/systemctl.log\n[ "$*" != "restart nftables" ] || nft -f /etc/nftables.conf\n' > /usr/local/sbin/systemctl
chmod 0755 /usr/local/sbin/systemctl
ct bash -c 'eval "$(sed -n "/^setup_firewall() {/,/nftables did not load/p" "$1"; echo "}")"; log() { :; }; die() { echo "$*" >&2; exit 1; }
    SQUIRREL_NGINX_IP=10.77.0.9 SQUIRREL_PORT=8080; setup_firewall' _ "$REPO/squirrel-install.sh" || { echo "FAIL the base ruleset"; fail=1; }
ct sh "$REPO/squirrel-onlink6.sh"
ct nc -lk 8080 >/dev/null 2>&1 &
server=$!
mkdir -p /opt/squirrel/current/app
echo "SQUIRREL_PORT='8080'" > /etc/squirrel/squirrel.env
cat > /usr/local/bin/dotnet <<'EOF'
#!/bin/sh
[ "$1 $2" = "Squirrel.Api.Web.dll new-setup-key" ] && [ "$(id -un)" = squirrel ] || exit 1
if [ -e /tmp/has-admin ] && [ "${3:-}" != --reopen ]; then exit 3; fi
head -c 16 /dev/urandom | od -An -tx1 | tr -d ' \n' | tee /tmp/key-made
echo
EOF
chmod 0755 /usr/local/bin/dotnet
RULES=/etc/nftables.d/squirrel-setup.nft
# shellcheck disable=SC2317 # called from the eval'd checks
from() { nc -z -w 2 -s "$1" 10.77.0.2 8080 2>/dev/null; }
show() { echo "     --- rules $1"; ct nft list chain inet filter input | sed 's/^/     /'; }
: > /tmp/systemctl.log
show "before squirrel-setup"
check "setup: before, an address in the subnet cannot connect" '! from 10.77.0.1'
# strace records every command line that squirrel-setup starts.
ct strace -f -qq -s 4096 -e trace=execve -o /tmp/execve bash "$SH" setup > /tmp/setup.out 2>&1; rc=$?
key="$(cat /tmp/key-made)"
sed "s/$key/<key>/; s/^/     /" /tmp/setup.out
show "during setup"
check "setup: prints the key" '[ $rc = 0 ] && grep -q "Key:     $key$" /tmp/setup.out'
check "setup: the link with the address of eth0 and the port is alone on its line" 'grep -qx "http://10.77.0.2:8080/setup#key=$key" /tmp/setup.out'
check "setup: below the link, how long and from where it works" 'grep -A2 "^http://.*#key=" /tmp/setup.out | grep -qx "The link works once, for 24 hours, from 10.77.0.0/24."'
check "setup: after, an address in the subnet can connect" 'from 10.77.0.1'
check "setup: an address outside the subnet cannot" '! from 10.88.0.1'
check "setup: the key is on no command line" '[ ${#key} = 32 ] && grep -q new-setup-key /tmp/execve && ! grep -q "$key" /tmp/execve'
check "setup: the key is in no file of /var/log, /etc, /opt or /var/lib" '! grep -rqs "$key" /var/log /etc /opt /var/lib'
ct bash "$SH" setup > /tmp/setup2.out 2>&1
check "setup: a second run leaves one rule" '[ "$(ct nft list ruleset | grep -c squirrel-setup)" = 1 ]'
echo "SQUIRREL_PORT='9090'" > /etc/squirrel/squirrel.env
ct bash "$SH" setup > /tmp/setup-port.out 2>&1
check "setup: the link has the configured port" 'grep -qx "http://10.77.0.2:9090/setup#key=$(cat /tmp/key-made)" /tmp/setup-port.out'
echo "SQUIRREL_PORT='8080'" > /etc/squirrel/squirrel.env
ct bash "$SH" setup > /tmp/setup2.out 2>&1
# A boot loads /etc/nftables.conf again. Before 24 hours the port stays open; a fake clock then moves past them.
ct nft -f /etc/nftables.conf && ct sh "$REPO/squirrel-onlink6.sh"
ct bash "$SH" setup-expire
check "setup: a boot before 24 hours keeps it open" 'from 10.77.0.1'
printf '#!/bin/sh\nif [ "$*" = +%%s ]; then echo $(($(/usr/bin/date +%%s) + $(cat /tmp/clock))); else exec /usr/bin/date "$@"; fi\n' > /usr/local/sbin/date
chmod 0755 /usr/local/sbin/date
echo 86000 > /tmp/clock
ct bash "$SH" setup-expire
check "setup: open just before 24 hours" 'from 10.77.0.1'
echo 86400 > /tmp/clock
ct nft -f /etc/nftables.conf && ct sh "$REPO/squirrel-onlink6.sh"
ct bash "$SH" setup-expire
check "setup: closed after 24 hours, also after a boot" '[ ! -e $RULES ] && ! from 10.77.0.1'
rm /usr/local/sbin/date
# The request of the web host closes it.
ct bash "$SH" setup > /tmp/setup3.out 2>&1
check "setup: open again" 'from 10.77.0.1'
ask "touch $REQ/close-setup"
start=$(date +%s%N)
out="$(ct bash /usr/local/lib/squirrel/squirrel.sh requests 2>&1)"; rc=$?
took=$((($(date +%s%N) - start) / 1000000))
show "after close-setup ($took ms)"
check "setup: the request close-setup closes within 5 seconds" '[ $rc = 0 ] && [ $took -lt 5000 ] && [ ! -e $RULES ] && ! from 10.77.0.1'
check "setup: no service was restarted, stopped or reloaded" '! grep -qE "^(restart|stop|reload|try-restart) " /tmp/systemctl.log'
check "setup: the IPv6 table of the worker and the nginx rule stay" 'ct nft list table inet squirrel_worker6 >/dev/null && ct nft list chain inet filter input | grep -q "saddr 10.77.0.9 "'
# A server with an admin asks first (D127).
touch /tmp/has-admin
rm /tmp/key-made
out="$(echo n | ct bash "$SH" setup 2>&1)"; rc=$?
check "setup: with an admin, no confirmation means no key and a closed port" '[ $rc = 1 ] && grep -q "stays closed" <<< "$out" && [ ! -e /tmp/key-made ] && [ ! -e $RULES ]'
# read shows its prompt on a terminal only.
out="$(echo y | ct bash "$SH" setup 2>&1)"; rc=$?
check "setup: with an admin, y opens setup again" '[ $rc = 0 ] && [ -e /tmp/key-made ] && from 10.77.0.1'
ct bash "$SH" close-setup >/dev/null
kill $server
rm /usr/local/sbin/systemctl /usr/local/bin/dotnet /tmp/has-admin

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
sh /repo/retry.sh "the Ubuntu package server (postgresql)" sh -c 'dpkg --configure -a && DEBIAN_FRONTEND=noninteractive apt-get install -y -q postgresql > /tmp/pg.log 2>&1' || { tail -n 20 /tmp/pg.log; exit 1; }
pg_ctlcluster 16 main start >> /tmp/pg.log 2>&1 || { tail -n 20 /tmp/pg.log; fail=1; }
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
# The nightly retry and Azure AI Speech (D85): no model download with the worker env line or with both stored speech settings.
sql "CREATE TABLE instance_settings (name text PRIMARY KEY)"
echo old-failure > $MODEL.failed
rm -f $MODEL
cp /etc/squirrel/worker.env /tmp/worker.env.keep
echo "Media__Transcriber='azure-speech'" >> /etc/squirrel/worker.env
out="$(retry)"
check "model: the nightly retry does nothing with Azure Speech in the worker env" '[ -z "$out" ] && [ ! -e $MODEL ]'
cp /tmp/worker.env.keep /etc/squirrel/worker.env
sql "INSERT INTO instance_settings VALUES ('speech.endpoint'), ('speech.key')"
out="$(retry)"
check "model: the nightly retry does nothing with stored Azure Speech settings" '[ -z "$out" ] && [ ! -e $MODEL ]'
sql "DELETE FROM instance_settings WHERE name = 'speech.key'"
out="$(retry)"
check "model: the nightly retry downloads it with half of the stored speech pair" 'cmp /tmp/model.bin $MODEL'

pg_ctlcluster 16 main stop || fail=1
quiet 0
check "wait-quiet: PostgreSQL stopped is a failed check" '[ $rc = 2 ] && grep -q "cannot read the job queue" <<< "$out"'
exit $fail
