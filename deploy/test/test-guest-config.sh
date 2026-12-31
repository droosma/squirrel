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
exit $fail
