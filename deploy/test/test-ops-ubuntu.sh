#!/usr/bin/env bash
# Docker test: the update CLI on Ubuntu 24.04 (runtime, QuickJS, cosign, children, yt-dlp). Needs Docker and network, no systemd.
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
exit $fail
