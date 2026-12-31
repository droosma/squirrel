#!/usr/bin/env bash
# Docker test: the in-guest installer's config on Ubuntu 24.04 (issue #375). Needs Docker, no Proxmox and no release build.
# Usage: deploy/test/test-guest-config.sh
# shellcheck disable=SC2329,SC2317,SC2034,SC2016
set -euo pipefail
if [ "${1:-}" != "--inside" ]; then
    root="$(cd "$(dirname "$0")/../.." && pwd)"
    exec docker run --rm --cap-add NET_ADMIN -v "$root:/src:ro" ubuntu:24.04 bash /src/deploy/test/test-guest-config.sh --inside
fi
INSTALL=/src/deploy/proxmox/install
fail=0
check() { if eval "$2"; then echo "ok   $1"; else echo "FAIL $1"; fail=1; fi; }
die() { echo "$*" >&2; exit 1; }
log() { echo "==> $*"; }
export DEBIAN_FRONTEND=noninteractive
sh /src/deploy/retry.sh "the Ubuntu package server (ca-certificates, curl)" sh -c 'dpkg --configure -a && apt-get update -q && apt-get install -y -q --no-install-recommends ca-certificates curl' >/dev/null || exit 1
load() { eval "$(sed -n "/^$1() {/,/^}/p" "$INSTALL/squirrel-install.sh")"; }

# Packages exist: the install_packages list.
pkgs="$(sed -n 's/^    apt_get install \(.*\) >\/dev\/null$/\1/p' "$INSTALL/squirrel-install.sh")"
# shellcheck disable=SC2086
check "packages exist" "apt-get install --simulate $pkgs >/dev/null"

# Units are valid.
sh /src/deploy/retry.sh "the Ubuntu package server (systemd, postgresql, nftables)" sh -c 'dpkg --configure -a && apt-get install -y -q --no-install-recommends systemd postgresql nftables >/dev/null 2>&1' || exit 1
useradd --system --no-create-home --shell /usr/sbin/nologin --user-group squirrel
useradd --system --no-create-home --shell /usr/sbin/nologin --user-group squirrel-worker
cp /bin/true /usr/bin/dotnet
mkdir -p /opt/squirrel/current/app /opt/squirrel/current/worker /usr/local/lib/squirrel /etc/squirrel /var/log/squirrel
touch /opt/squirrel/current/app/Squirrel.Api.Web.dll /opt/squirrel/current/worker/Squirrel.Worker.dll /etc/squirrel/squirrel.env /etc/squirrel/worker.env
printf '#!/bin/sh\n' > /usr/local/lib/squirrel/squirrel-onlink6.sh; chmod 0755 /usr/local/lib/squirrel/squirrel-onlink6.sh
cp "$INSTALL"/squirrel-web.service "$INSTALL"/squirrel-worker.service /etc/systemd/system/
out="$(systemd-analyze verify /etc/systemd/system/squirrel-web.service /etc/systemd/system/squirrel-worker.service 2>&1)" || true
check "units verify with no output" '[ -z "$out" ]'
[ -z "$out" ] || echo "$out"

# Firewall.
# The heredocs hold a '}' in column 0, so cut at the last command instead of the first '^}'.
eval "$(sed -n '/^setup_firewall() {/,/did not load/p' "$INSTALL/squirrel-install.sh"; echo '}')"
systemctl() { :; }
SQUIRREL_NGINX_IP=10.0.0.5 SQUIRREL_PORT=8080 setup_firewall >/dev/null
check "nft loads" 'nft -f /etc/nftables.conf'
rules="$(nft list chain inet filter input)"
check "input policy drop" 'grep -q "policy drop" <<<"$rules"'
check "nginx rule" 'grep -q "ip saddr 10.0.0.5 tcp dport 8080 accept" <<<"$rules"'
check "no port 22" '! grep -q "dport 22" <<<"$rules"'

# Service users.
load create_users
WORKER_HOME=/var/lib/squirrel-worker
mkdir -p /tmp/stub; printf '#!/bin/sh\n' > /tmp/stub/squirrel.sh
userdel squirrel; userdel squirrel-worker
create_users /tmp/stub/squirrel.sh; before="$(getent passwd squirrel squirrel-worker; stat -c '%U %a' "$WORKER_HOME")"
create_users /tmp/stub/squirrel.sh; after="$(getent passwd squirrel squirrel-worker; stat -c '%U %a' "$WORKER_HOME")"
check "squirrel home and shell" 'getent passwd squirrel | grep -q ":/var/empty:/usr/sbin/nologin$"'
check "worker home and shell" 'getent passwd squirrel-worker | grep -q ":/var/lib/squirrel-worker:/usr/sbin/nologin$"'
check "worker home is squirrel-worker 0700" '[ "$(stat -c "%U %a" "$WORKER_HOME")" = "squirrel-worker 700" ]'
check "second run changes nothing" '[ "$before" = "$after" ]'

# Claude Code.
load install_claude_code
install_claude_code >/dev/null; sum1="$(sha256sum /usr/local/bin/claude)"
install_claude_code >/dev/null; sum2="$(sha256sum /usr/local/bin/claude)"
check "claude runs as nobody" "su -s /bin/sh nobody -c '/usr/local/bin/claude --version'"
check "second run keeps the binary" '[ "$sum1" = "$sum2" ]'

# A download that breaks off is tried again (#1261): a fake curl, a fake script of claude.ai, no real waits.
fake=/tmp/claude-fake
mkdir -p "$fake/bin" "$fake/tmp"
cat > "$fake/bin/curl" <<'STUB'
#!/bin/sh
out=
while [ $# -gt 0 ]; do
    if [ "$1" = -o ]; then out="$2"; shift; fi
    shift
done
cp "$FAKE/script" "$out"
exit "${CURL_RC:-0}"
STUB
cat > "$fake/script" <<'STUB'
echo "$HOME $1" >> "$FAKE/runs"
n=$(wc -l < "$FAKE/runs")
if [ "$n" -le "${HANGS:-0}" ]; then sleep 30; fi
if [ "$n" -le "${FAILS:-0}" ]; then echo "curl: (92) HTTP/2 stream 1 was not closed cleanly" >&2; exit 1; fi
mkdir -p "$HOME/.local/bin"
printf '#!/bin/sh\necho fake %s\n' "$1" > "$HOME/.local/bin/claude"
STUB
chmod +x "$fake/bin/curl"
# claude_try <VAR=value>...: one run of install_claude_code against the fakes, with its output in $out and exit code in $rc.
claude_try() {
    rm -f "$fake/runs" "$fake/waits" /usr/local/bin/claude
    rc=0
    out="$(
        export FAKE="$fake" PATH="$fake/bin:$PATH" TMPDIR="$fake/tmp" SQUIRREL_CLAUDE_VERSION=1.2.3
        for v in "$@"; do export "${v?}"; done
        sleep() { echo "$1" >> "$FAKE/waits"; }
        timeout() { [ "$3" = 600 ] && command timeout "$1" "$2" 2 "${@:4}"; }
        install_claude_code 2>&1
    )" || rc=$?
}
runs() { wc -l 2>/dev/null < "$fake/runs" || echo 0; }
installed() { [ "$rc" = 0 ] && [ "$(/usr/local/bin/claude)" = "fake 1.2.3" ]; }
no_leftovers() { [ -z "$(ls -A "$fake/tmp")" ]; }
homes() { cut -d ' ' -f 1 "$fake/runs" | sort -u | wc -l; }

claude_try FAILS=1
check "one failed download: installed" 'installed && [ "$(runs)" = 2 ] && no_leftovers'
check "one failed download: says so" 'grep -qF "Claude Code: the download broke off, trying again (2 of 3)" <<<"$out"'
claude_try FAILS=2
check "two failed downloads: installed, waits 5 and 20" 'installed && [ "$(paste -sd " " "$fake/waits")" = "5 20" ]'
check "each try has its own HOME and the same version" '[ "$(homes)" = 3 ] && [ "$(cut -d " " -f 2 "$fake/runs" | sort -u)" = 1.2.3 ]'
claude_try FAILS=3
check "three failures: stops" '[ "$rc" != 0 ] && [ "$(runs)" = 3 ] && [ ! -e /usr/local/bin/claude ] && no_leftovers'
check "three failures: what failed and what to do" 'grep -qF "stream 1 was not closed cleanly" <<<"$out" && grep -qF "the Claude Code install failed 3 times" <<<"$out" && grep -qF "run the same command again" <<<"$out"'
claude_try HANGS=1
check "a script that hangs is stopped at its limit and tried again" 'installed && [ "$(runs)" = 2 ] && no_leftovers'
claude_try CURL_RC=18
check "half a script does not run" '[ "$rc" != 0 ] && [ "$(runs)" = 0 ] && no_leftovers'
exit $fail
