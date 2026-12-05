#!/usr/bin/env bash
# Installs Squirrel in an Alpine LXC (DESIGN.md D32-D34, D37). Runs inside the container as root. Idempotent:
# run it again to repair the install or to change the config.
#
# Usage: squirrel-install.sh [--version <tag> | --from <squirrel-<version>-<rid>.tar.gz>] [--skip-provenance] [--answers <file>]
# The first install needs --version (download the GitHub Release with this tag) or --from (a local tarball with its .sha256
# and .sigstore.json next to it). squirrel.sh must be next to this script: it gets the release and checks the checksum,
# the version and the build provenance (D55) before any package is installed. A failed check stops the install.
# Without --version and --from, a second run only applies the config (the installer is kept in /usr/local/lib/squirrel/).
#
# Config, first match wins: environment variables or the answers file (written by ct/squirrel.sh, deleted after reading),
# then the values in the current env files, then a prompt (only on a terminal), then the default.
#   SQUIRREL_HOSTNAME        public host name, for example squirrel.example.com (required). Also the only allowed Host header
#   SQUIRREL_NGINX_IP        nginx address: the only source the firewall lets in, and ReverseProxy:KnownProxies (required)
#   SQUIRREL_PORT            app port (default 8080)
#   SQUIRREL_ALLOWED_USERS   comma-separated immutable ids, for example github:12345678 (D35); empty denies everyone
#   SQUIRREL_MS_CLIENT_ID, SQUIRREL_MS_CLIENT_SECRET   Microsoft login (optional)
#   SQUIRREL_GH_CLIENT_ID, SQUIRREL_GH_CLIENT_SECRET   GitHub login (optional)
#   SQUIRREL_CLAUDE_TOKEN    Claude Code token from `claude setup-token` (D12). Only the Claude Code child can read it (SEC-12-05).
#                            Empty: the worker sets every summary to blocked-auth (D20)
#   SQUIRREL_CLAUDE_VERSION  claude-code apk version to pin (default: the newest in the stable channel)
#   SQUIRREL_EXTENSION_ORIGINS  comma-separated browser extension origins that may save (Auth:ExtensionOrigins, SEC-3).
#                            Default: the release extension, chrome-extension://meggmfccnnkhiioojonkdoehhjmikmfl (D56).
#                            Firefox: add moz-extension://<uuid> from about:debugging
#
# Users and files (INST-2):
#   squirrel         runs squirrel-web.    /etc/squirrel/squirrel.env  root:squirrel 0640 (OAuth secrets, app DB role)
#   squirrel-worker  runs squirrel-worker. /etc/squirrel/worker.env    root:squirrel-worker 0640 (app DB role)
#   squirrel-media   runs yt-dlp, ffmpeg and whisper for the worker through doas. No file with secrets (SEC-12-05, D82)
#   squirrel-claude  runs Claude Code for the worker through doas. /etc/squirrel/claude.env root:squirrel-claude 0640 (Claude token)
#   root             runs the migrations.  /etc/squirrel/migrate.env   root:root 0600 (the DB owner role)
set -euo pipefail

WEB_ENV=/etc/squirrel/squirrel.env
WORKER_ENV=/etc/squirrel/worker.env
CLAUDE_ENV=/etc/squirrel/claude.env
EXCHANGE=/var/lib/squirrel-exchange
MIGRATE_ENV=/etc/squirrel/migrate.env
WORKER_HOME=/var/lib/squirrel-worker
PG_DATA=/var/lib/postgresql/18/data
CLAUDE_KEY=/etc/apk/keys/claude-code.rsa.pub
CLAUDE_KEY_SHA256=395759c1f7449ef4cdef305a42e820f3c766d6090d142634ebdb049f113168b6
CLAUDE_REPO=https://downloads.claude.ai/claude-code/apk/stable
# The browser extension of the GitHub Release. Its manifest key gives it this id (D56, extension/tests/shared.test.js).
RELEASE_EXTENSION_ORIGIN=chrome-extension://meggmfccnnkhiioojonkdoehhjmikmfl

die() { echo "error: $*" >&2; exit 1; }
log() { echo "==> $*"; }

# The value of KEY in the current env files, or nothing.
existing() {
    local file value
    for file in "$WEB_ENV" "$WORKER_ENV" "$CLAUDE_ENV" "$MIGRATE_ENV"; do
        if [ -r "$file" ]; then
            value="$(sed -n "s/^$1='\(.*\)'$/\1/p" "$file")"
            if [ -n "$value" ]; then echo "${value%%$'\n'*}"; return; fi
        fi
    done
}

# ask VAR "prompt" [default] [secret]
ask() {
    local var="$1" prompt="$2" def value="${!1:-}"
    if [ -z "$value" ]; then
        def="$(existing "$var")"
        def="${def:-${3:-}}"
        if [ -t 0 ]; then
            if [ -n "${4:-}" ]; then
                read -r -s -p "$prompt${def:+ [keep current]}: " value
                echo
            else
                read -r -p "$prompt${def:+ [$def]}: " value
            fi
        fi
        value="${value:-$def}"
    fi
    case "$value" in *"'"* | *$'\n'*) die "$var must not contain a single quote or a line break" ;; esac
    printf -v "$var" '%s' "$value"
}

configure() {
    ask SQUIRREL_HOSTNAME "Public host name (for example squirrel.example.com)"
    ask SQUIRREL_NGINX_IP "nginx IP address (the only allowed source)"
    ask SQUIRREL_PORT "App port" 8080
    ask SQUIRREL_ALLOWED_USERS "Allowed users, comma-separated provider:userId (empty: log in first, see README)"
    ask SQUIRREL_MS_CLIENT_ID "Microsoft client id (empty: no Microsoft login)"
    if [ -n "$SQUIRREL_MS_CLIENT_ID" ]; then ask SQUIRREL_MS_CLIENT_SECRET "Microsoft client secret" "" secret; fi
    ask SQUIRREL_GH_CLIENT_ID "GitHub client id (empty: no GitHub login)"
    if [ -n "$SQUIRREL_GH_CLIENT_ID" ]; then ask SQUIRREL_GH_CLIENT_SECRET "GitHub client secret" "" secret; fi
    : "${SQUIRREL_CLAUDE_TOKEN:=$(existing CLAUDE_CODE_OAUTH_TOKEN)}" # the token lives in claude.env under this name
    ask SQUIRREL_CLAUDE_TOKEN "Claude Code token from 'claude setup-token' (empty: summaries wait as blocked-auth)" "" secret
    ask SQUIRREL_EXTENSION_ORIGINS "Browser extension origins, comma-separated" "$RELEASE_EXTENSION_ORIGIN"

    [[ "$SQUIRREL_HOSTNAME" =~ ^[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?$ ]] || die "SQUIRREL_HOSTNAME must be a host name, for example squirrel.example.com"
    [[ "$SQUIRREL_NGINX_IP" =~ ^[0-9]{1,3}(\.[0-9]{1,3}){3}$ ]] || die "SQUIRREL_NGINX_IP must be an IPv4 address"
    [[ "$SQUIRREL_PORT" =~ ^[0-9]+$ ]] || die "SQUIRREL_PORT must be a number"
    if [ -z "$SQUIRREL_MS_CLIENT_ID$SQUIRREL_GH_CLIENT_ID" ]; then echo "warning: no login provider configured, nobody can log in" >&2; fi
    if [ -z "$SQUIRREL_ALLOWED_USERS" ]; then echo "warning: the allow-list is empty, every login gets 403 until you set it" >&2; fi
    if [ -z "$SQUIRREL_CLAUDE_TOKEN" ]; then echo "warning: no Claude Code token, every summary gets blocked-auth until you set it" >&2; fi
}

# install_packages <squirrel.sh>
install_packages() {
    log "Installing packages"
    apk update -q
    # No compilers, no SSH server (D33).
    # cosign and jq: squirrel-update checks the build provenance of every release (D55).
    # ffmpeg and quickjs: yt-dlp (D74) needs them. gnupg: squirrel-ytdlp-update checks the yt-dlp signature.
    apk add -q postgresql18 postgresql18-client nftables ca-certificates tzdata curl bash logrotate cosign jq ffmpeg quickjs gnupg doas
    # The .NET runtime comes from apk, so apk upgrade patches it (D32). squirrel.sh names the package.
    bash "$1" runtime
    local ssh
    ssh="$(apk info -e openssh openssh-server dropbear 2>/dev/null || true)"
    if [ -n "$ssh" ]; then
        rc-service sshd stop >/dev/null 2>&1 || true
        rc-update del sshd default >/dev/null 2>&1 || true
        # shellcheck disable=SC2086 # one package name per word
        apk del -q $ssh
        log "Removed the SSH server (use pct enter)"
    fi
}

# Claude Code from Anthropic's signed apk repository (D32), pinned, no self-update (D33). The worker runs it.
install_claude_code() {
    local installed
    log "Installing Claude Code (pinned)"
    if [ ! -f "$CLAUDE_KEY" ]; then curl -fsSL -o "$CLAUDE_KEY" https://downloads.claude.ai/keys/claude-code.rsa.pub; fi
    echo "$CLAUDE_KEY_SHA256  $CLAUDE_KEY" | sha256sum -c - >/dev/null || { rm -f "$CLAUDE_KEY"; die "the Claude Code signing key has the wrong checksum"; }
    grep -q "downloads.claude.ai/claude-code/apk" /etc/apk/repositories || echo "$CLAUDE_REPO" >> /etc/apk/repositories
    apk update -q
    if ! apk info -e claude-code >/dev/null; then apk add -q "claude-code${SQUIRREL_CLAUDE_VERSION:+=$SQUIRREL_CLAUDE_VERSION}"; fi
    installed="$(apk info -v 2>/dev/null | sed -n 's/^claude-code-\([0-9].*\)$/\1/p')"
    apk add -q "claude-code=$installed"
    mkdir -p /etc/claude-code
    printf '{\n  "env": { "DISABLE_UPDATES": "1", "DISABLE_AUTOUPDATER": "1" }\n}\n' > /etc/claude-code/managed-settings.json
    printf 'export DISABLE_UPDATES=1\n' > /etc/profile.d/claude-code.sh
}

# One system user per service (D33, INST-2). No login shell. Only the worker has a home: Claude Code keeps its state there.
create_users() {
    getent group squirrel >/dev/null || addgroup -S squirrel
    id squirrel >/dev/null 2>&1 || adduser -S -D -H -h /var/empty -s /sbin/nologin -G squirrel -g squirrel squirrel
    getent group squirrel-worker >/dev/null || addgroup -S squirrel-worker
    id squirrel-worker >/dev/null 2>&1 || adduser -S -D -H -h "$WORKER_HOME" -s /sbin/nologin -G squirrel-worker -g squirrel-worker squirrel-worker
    mkdir -p "$WORKER_HOME"
    chown squirrel-worker:squirrel-worker "$WORKER_HOME"
    chmod 0700 "$WORKER_HOME"
    # SEC-12-05, D82: the children run as other users, so they cannot read worker.env or /proc/<worker>/environ.
    local child
    for child in squirrel-media squirrel-claude; do
        getent group "$child" >/dev/null || addgroup -S "$child"
        id "$child" >/dev/null 2>&1 || adduser -S -D -H -h "/var/lib/$child" -s /sbin/nologin -G "$child" -g "$child" "$child"
        mkdir -p "/var/lib/$child"
        chown "$child:$child" "/var/lib/$child"
        chmod 0700 "/var/lib/$child"
    done
    # Work folders of the media tools: the worker owns them, the group squirrel-media writes (setgid: new folders keep the group).
    mkdir -p "$EXCHANGE"
    chown squirrel-worker:squirrel-media "$EXCHANGE"
    chmod 2770 "$EXCHANGE"
    mkdir -p /etc/doas.d
    printf 'permit nopass squirrel-worker as squirrel-media\npermit nopass squirrel-worker as squirrel-claude\n' > /etc/doas.d/doas.conf
    chmod 0644 /etc/doas.d/doas.conf
}

new_password() { head -c 24 /dev/urandom | od -An -tx1 | tr -d ' \n'; }

# Runs SQL as the postgres superuser (peer login). The passwords are hex, so they need no quoting.
psql_admin() { su -s /bin/sh postgres -c "psql -q -v ON_ERROR_STOP=1 $*"; }

# Creates ROLE with LOGIN when it does not exist and sets its password.
login_role() {
    if [ "$(psql_admin "-tA -c \"SELECT 1 FROM pg_roles WHERE rolname = '$1'\"")" != 1 ]; then psql_admin "-c \"CREATE ROLE $1 LOGIN\""; fi
    # On stdin, not in -c: argv is world-readable in /proc.
    printf "ALTER ROLE %s PASSWORD '%s';\n" "$1" "$2" | psql_admin
}

# Two roles (INST-2): squirrel owns the database and runs the migrations; squirrel_app is the role of both services and
# gets only SELECT, INSERT, UPDATE and DELETE on the tables (squirrel.sh grants them after every migration).
setup_postgres() {
    log "Setting up PostgreSQL (localhost only)"
    rc-update add postgresql default >/dev/null
    if [ ! -s "$PG_DATA/PG_VERSION" ]; then rc-service postgresql setup >/dev/null; fi
    sed -i -E "s/^#?listen_addresses *=.*/listen_addresses = 'localhost'/" "$PG_DATA/postgresql.conf"
    # initdb on Alpine trusts every local user. Peer for the postgres superuser, passwords for everyone else.
    cat > "$PG_DATA/pg_hba.conf" <<'EOF'
# Written by squirrel-install.sh
local   all   postgres                 peer
local   all   all                      scram-sha-256
host    all   all   127.0.0.1/32       scram-sha-256
host    all   all   ::1/128            scram-sha-256
EOF
    chown postgres:postgres "$PG_DATA/pg_hba.conf"
    chmod 0600 "$PG_DATA/pg_hba.conf"
    rc-service postgresql restart >/dev/null

    OWNER_PASSWORD="$(existing Postgres__ConnectionString_Owner | sed -n 's/.*Password=\([^;]*\).*/\1/p')"
    APP_PASSWORD="$(existing Postgres__ConnectionString | sed -n 's/.*Username=squirrel_app;Password=\([^;]*\).*/\1/p')"
    OWNER_PASSWORD="${OWNER_PASSWORD:-$(new_password)}"
    APP_PASSWORD="${APP_PASSWORD:-$(new_password)}"
    login_role squirrel "$OWNER_PASSWORD"
    login_role squirrel_app "$APP_PASSWORD"
    if [ "$(psql_admin "-tA -c \"SELECT 1 FROM pg_database WHERE datname = 'squirrel'\"")" != 1 ]; then
        su -s /bin/sh postgres -c "createdb -O squirrel squirrel"
    fi
    psql_admin "-c \"REVOKE ALL ON DATABASE squirrel FROM PUBLIC\" -c \"GRANT CONNECT ON DATABASE squirrel TO squirrel_app\""
}

line() { if [ -n "$2" ]; then printf "%s='%s'\n" "$1" "$2"; fi; }

# Writes FILE from stdin with OWNER:GROUP and MODE, through a temp file in the same folder (no partial file).
write_file() {
    local file="$1" owner="$2" mode="$3" tmp
    tmp="$(mktemp "$(dirname "$file")/.env.XXXXXX")"
    cat > "$tmp"
    chown "$owner" "$tmp"
    chmod "$mode" "$tmp"
    mv -f "$tmp" "$file"
}

write_env() {
    local connection="Host=127.0.0.1;Database=squirrel;Username=squirrel_app;Password=$APP_PASSWORD;Gss Encryption Mode=Disable"
    log "Writing $WEB_ENV, $WORKER_ENV and $MIGRATE_ENV"
    mkdir -p /etc/squirrel
    chown root:root /etc/squirrel
    chmod 0755 /etc/squirrel
    # GSS off in the connection strings: no Kerberos on localhost, so libgssapi_krb5 (krb5-libs) is not needed.
    {
        echo "# squirrel-web config, written by squirrel-install.sh. Secrets: keep this file root:squirrel 0640."
        line SQUIRREL_HOSTNAME "$SQUIRREL_HOSTNAME"
        line SQUIRREL_NGINX_IP "$SQUIRREL_NGINX_IP"
        line SQUIRREL_PORT "$SQUIRREL_PORT"
        line ASPNETCORE_ENVIRONMENT Production
        line ASPNETCORE_URLS "http://0.0.0.0:$SQUIRREL_PORT"
        line DOTNET_CLI_TELEMETRY_OPTOUT 1
        # nginx sends the public host name; the scripts on the LXC call 127.0.0.1 (INST-4).
        line AllowedHosts "$SQUIRREL_HOSTNAME;localhost;127.0.0.1"
        line Store__Provider Postgres
        line Queue__Provider Postgres
        line Postgres__ConnectionString "$connection"
        line ReverseProxy__KnownProxies__0 "$SQUIRREL_NGINX_IP"
        line SQUIRREL_ALLOWED_USERS "$SQUIRREL_ALLOWED_USERS"
        line Auth__AllowedUsers "$SQUIRREL_ALLOWED_USERS"
        line SQUIRREL_EXTENSION_ORIGINS "$SQUIRREL_EXTENSION_ORIGINS"
        line Auth__ExtensionOrigins "$SQUIRREL_EXTENSION_ORIGINS"
        line SQUIRREL_MS_CLIENT_ID "$SQUIRREL_MS_CLIENT_ID"
        line Auth__Microsoft__ClientId "$SQUIRREL_MS_CLIENT_ID"
        line SQUIRREL_MS_CLIENT_SECRET "${SQUIRREL_MS_CLIENT_SECRET:-}"
        line Auth__Microsoft__ClientSecret "${SQUIRREL_MS_CLIENT_SECRET:-}"
        line SQUIRREL_GH_CLIENT_ID "$SQUIRREL_GH_CLIENT_ID"
        line Auth__GitHub__ClientId "$SQUIRREL_GH_CLIENT_ID"
        line SQUIRREL_GH_CLIENT_SECRET "${SQUIRREL_GH_CLIENT_SECRET:-}"
        line Auth__GitHub__ClientSecret "${SQUIRREL_GH_CLIENT_SECRET:-}"
    } | write_file "$WEB_ENV" root:squirrel 0640
    {
        echo "# squirrel-worker config, written by squirrel-install.sh. Secrets: keep this file root:squirrel-worker 0640."
        line DOTNET_ENVIRONMENT Production
        line DOTNET_CLI_TELEMETRY_OPTOUT 1
        line HOME "$WORKER_HOME"
        line TMPDIR "$EXCHANGE"
        line SQUIRREL_MEDIA_USER squirrel-media
        line SQUIRREL_CLAUDE_USER squirrel-claude
        line Store__Provider Postgres
        line Queue__Provider Postgres
        line Postgres__ConnectionString "$connection"
        line Worker__Lanes default,media,knowledge
        line Knowledge__Owner "${SQUIRREL_ALLOWED_USERS%%,*}"
        line YouTube__YtDlpPath /usr/local/lib/squirrel/ytdlp/yt-dlp
        line Claude__Path /usr/bin/claude
    } | write_file "$WORKER_ENV" root:squirrel-worker 0640
    {
        echo "# Claude Code child config, written by squirrel-install.sh. Read by squirrel-claude-run as squirrel-claude only."
        line HOME /var/lib/squirrel-claude
        line DISABLE_UPDATES 1
        line DISABLE_AUTOUPDATER 1
        line CLAUDE_CODE_OAUTH_TOKEN "$SQUIRREL_CLAUDE_TOKEN"
    } | write_file "$CLAUDE_ENV" root:squirrel-claude 0640
    {
        echo "# Migration bundle config, written by squirrel-install.sh. The database owner role: root only."
        line Postgres__ConnectionString_Owner "Host=127.0.0.1;Database=squirrel;Username=squirrel;Password=$OWNER_PASSWORD;Gss Encryption Mode=Disable"
    } | write_file "$MIGRATE_ENV" root:root 0600
}

# 200 from /health on loopback (the detailed answer, SEC-6) with a worker heartbeat in a later second than $1, the UTC time (%Y-%m-%dT%H:%M:%S)
# taken before the restart. The old worker's last beat is at most 30 s old, so "worker":"healthy" alone proves nothing.
# shortcut: compares whole seconds as text (fixed-width ISO times sort in time order); upgrade if the /health time format changes.
wait_healthy() {
    local since="$1" beat
    for _ in $(seq 1 45); do
        beat="$(curl -fs "http://127.0.0.1:$SQUIRREL_PORT/health" 2>/dev/null | sed -n 's/.*"worker":{"lastBeatAt":"\([^"]*\)".*/\1/p')"
        if [ -n "$beat" ] && [ "${beat%%.*}" \> "$since" ]; then return 0; fi
        sleep 2
    done
    curl -sS "http://127.0.0.1:$SQUIRREL_PORT/health" >&2 || true
    return 1
}

# Inbound: only nginx to the app port, plus established traffic (D33); the rest is Alpine's default ruleset (policy drop).
# Outbound (INST-3): DNS and DHCP to any address, then no private, loopback, link-local or multicast address.
# Postgres stays reachable on loopback. The worker fetches only public addresses (SEC-1); this is the second fence.
setup_firewall() {
    log "Configuring nftables"
    mkdir -p /etc/nftables.d
    cat > /etc/nftables.d/squirrel.nft <<EOF
# Written by squirrel-install.sh
table inet filter {
	chain input {
		ip saddr $SQUIRREL_NGINX_IP tcp dport $SQUIRREL_PORT accept comment "nginx to squirrel-web (D33)"
	}
	chain output {
		oifname "lo" accept comment "loopback, PostgreSQL"
		ct state { established, related } accept comment "replies, for example to nginx"
		meta l4proto { tcp, udp } th dport 53 accept comment "DNS, also to a resolver on the LAN"
		udp dport 67 accept comment "DHCP"
		meta l4proto ipv6-icmp accept comment "IPv6 neighbour discovery"
		ip daddr { 0.0.0.0/8, 10.0.0.0/8, 100.64.0.0/10, 127.0.0.0/8, 169.254.0.0/16, 172.16.0.0/12, 192.0.0.0/24, 192.168.0.0/16, 198.18.0.0/15, 224.0.0.0/3 } reject comment "no private addresses (INST-3)"
		ip6 daddr { ::/127, ::ffff:0:0/96, 64:ff9b::/96, fc00::/7, fe80::/10, ff00::/8 } reject comment "no private addresses (INST-3)"
	}
}
EOF
    rc-update add nftables default >/dev/null
    rc-service nftables restart >/dev/null || die "nftables did not load. The container needs nf_tables support (Proxmox LXC has it)."
}

# The cron jobs run as root, so their logs and the log folder belong to root (INST-4). Each service log is a
# file of its own user in that folder (the OpenRC scripts create it).
setup_cron() {
    log "Scheduling the nightly backup and OS update"
    mkdir -p /var/log/squirrel /etc/periodic/daily
    chown root:root /var/log/squirrel
    chmod 0755 /var/log/squirrel
    # run-parts runs these at 02:00 in name order: the backup first, then the upgrade.
    printf '#!/bin/sh\nexec /usr/local/bin/squirrel-backup >> /var/log/squirrel/backup.log 2>&1\n' > /etc/periodic/daily/squirrel-backup
    printf '#!/bin/sh\nexec /usr/local/bin/squirrel-os-upgrade >> /var/log/squirrel/os-upgrade.log 2>&1\n' > /etc/periodic/daily/squirrel-os-upgrade
    printf '#!/bin/sh\nexec /usr/local/bin/squirrel-ytdlp-update >> /var/log/squirrel/ytdlp-update.log 2>&1\n' > /etc/periodic/daily/squirrel-ytdlp-update
    chmod 0755 /etc/periodic/daily/squirrel-backup /etc/periodic/daily/squirrel-os-upgrade /etc/periodic/daily/squirrel-ytdlp-update
    rc-update add crond default >/dev/null
    rc-service crond start >/dev/null 2>&1 || true
}

# Weekly rotation through the logrotate package's daily cron job (INST-4). The services keep their log files open,
# so copytruncate.
setup_logrotate() {
    cat > /etc/logrotate.d/squirrel <<'EOF'
# Written by squirrel-install.sh
/var/log/squirrel/*.log {
	weekly
	rotate 8
	compress
	delaycompress
	missingok
	notifempty
	copytruncate
	su root root
}
EOF
}

main() {
    local from="" tag="" answers="" ops skip=()
    while [ $# -gt 0 ]; do
        case "$1" in
            --from) from="${2:?}"; shift 2 ;;
            --version) tag="${2:?}"; shift 2 ;;
            --skip-provenance) skip=(--skip-provenance); shift ;;
            --answers) answers="${2:?}"; shift 2 ;;
            *) die "usage: squirrel-install.sh [--version <tag> | --from <tarball>] [--skip-provenance] [--answers <file>]" ;;
        esac
    done
    [ "$(id -u)" = 0 ] || die "run as root"
    [ -f /etc/alpine-release ] || die "this script is for Alpine Linux"
    if [ -n "$from" ] && [ -n "$tag" ]; then die "use --version or --from, not both"; fi
    if [ -n "$from" ]; then [ -f "$from" ] || die "$from does not exist"; fi
    [ -n "$from$tag" ] || [ -L /opt/squirrel/current ] || die "--version <tag> or --from <tarball> is required for the first install"
    if [ -n "$answers" ]; then
        set -a
        # shellcheck source=/dev/null
        . "$answers"
        set +a
        rm -f "$answers"
    fi

    # The release is checked first (D55): a release that fails a check stops the install before any change.
    # squirrel.sh comes from next to this script (the same tag as this script), never from the release under check.
    ops="$(dirname "$(readlink -f "$0")")/squirrel.sh"
    if [ -n "$from$tag" ]; then
        [ -f "$ops" ] || die "$ops is missing: keep squirrel.sh next to squirrel-install.sh"
        # A global, not a local: the EXIT trap runs after main returns (set -u).
        DOWNLOAD_DIR="$(mktemp -d)"
        trap 'rm -rf "$DOWNLOAD_DIR"' EXIT
        if [ -n "$tag" ]; then
            bash "$ops" fetch --version "$tag" --to "$DOWNLOAD_DIR" "${skip[@]}"
            from="$(find "$DOWNLOAD_DIR" -maxdepth 1 -name 'squirrel-*.tar.gz' | head -n 1)"
        else
            bash "$ops" fetch --from "$from" "${skip[@]}"
        fi
    fi

    configure
    install_packages "$ops"
    install_claude_code
    create_users
    setup_postgres
    write_env
    setup_firewall
    setup_cron
    setup_logrotate

    # The update checks the release again, then installs it with its own copy of squirrel.sh.
    if [ -n "$from" ]; then bash "$ops" update --from "$from" "${skip[@]}"; fi
    rc-update add squirrel-web default >/dev/null
    rc-update add squirrel-worker default >/dev/null
    # A changed config takes effect only after a restart (an update to the current release does not restart).
    restart_at="$(date -u +%Y-%m-%dT%H:%M:%S)"
    # Restarting nftables or PostgreSQL makes OpenRC restart the services that need them in the background. Until that ends,
    # a restart here fails with "Call to flock failed" (OpenRC 0.6x): try again.
    for service in squirrel-web squirrel-worker; do
        for attempt in 1 2 3 4 5 6; do
            if rc-service "$service" restart >/dev/null 2>&1; then break; fi
            if [ "$attempt" = 6 ]; then die "$service did not restart"; fi
            sleep 5
        done
    done
    wait_healthy "$restart_at" || die "squirrel-web or squirrel-worker is not healthy. Logs: /var/log/squirrel/web.log, /var/log/squirrel/worker.log"

    # pct exec runs with a minimal PATH that lacks /usr/local/bin: call the helpers by full path.
    /usr/local/bin/squirrel-backup >/dev/null
    # A failed yt-dlp download must not fail the install: the nightly job tries again (D74).
    /usr/local/bin/squirrel-ytdlp-update || echo "warning: yt-dlp is not installed yet, the nightly job retries" >&2

    log "Done. Squirrel $(basename "$(readlink /opt/squirrel/current)") listens on port $SQUIRREL_PORT for $SQUIRREL_NGINX_IP only."
    echo "    OAuth callback URLs: https://$SQUIRREL_HOSTNAME/signin-oidc (Microsoft), https://$SQUIRREL_HOSTNAME/signin-github (GitHub)"
    echo "    Commands: squirrel-status, squirrel-update, squirrel-rollback, squirrel-backup, squirrel-ytdlp-update, squirrel-media-selftest"
}

main "$@"
