#!/usr/bin/env bash
# Installs Squirrel in an Alpine LXC (DESIGN.md D32-D34, D37). Runs inside the container as root. Idempotent:
# run it again to repair the install or to change the config.
#
# Usage: squirrel-install.sh [--from <squirrel-<version>-<rid>.tar.gz>] [--answers <file>]
# --from is required for the first install. Without it, a second run only applies the config (the installer is kept in
# /usr/local/lib/squirrel/squirrel-install.sh).
#
# Config, first match wins: environment variables or the answers file (written by ct/squirrel.sh, deleted after reading),
# then the values in /etc/squirrel/squirrel.env, then a prompt (only on a terminal), then the default.
#   SQUIRREL_HOSTNAME        public host name, for example squirrel.example.com (required)
#   SQUIRREL_NGINX_IP        nginx address: the only source the firewall lets in, and ReverseProxy:KnownProxies (required)
#   SQUIRREL_PORT            app port (default 8080)
#   SQUIRREL_ALLOWED_USERS   comma-separated immutable ids, for example github:12345678 (D35); empty denies everyone
#   SQUIRREL_MS_CLIENT_ID, SQUIRREL_MS_CLIENT_SECRET   Microsoft login (optional)
#   SQUIRREL_GH_CLIENT_ID, SQUIRREL_GH_CLIENT_SECRET   GitHub login (optional)
#   SQUIRREL_CLAUDE_VERSION  claude-code apk version to pin (default: the newest in the stable channel)
set -euo pipefail

ENV_FILE=/etc/squirrel/squirrel.env
PG_DATA=/var/lib/postgresql/18/data
CLAUDE_KEY=/etc/apk/keys/claude-code.rsa.pub
CLAUDE_KEY_SHA256=395759c1f7449ef4cdef305a42e820f3c766d6090d142634ebdb049f113168b6
CLAUDE_REPO=https://downloads.claude.ai/claude-code/apk/stable

die() { echo "error: $*" >&2; exit 1; }
log() { echo "==> $*"; }

# The value of KEY in the current env file, or nothing.
existing() { [ -r "$ENV_FILE" ] && sed -n "s/^$1='\(.*\)'$/\1/p" "$ENV_FILE" | head -n 1 || true; }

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

    [ -n "$SQUIRREL_HOSTNAME" ] || die "SQUIRREL_HOSTNAME is required"
    [[ "$SQUIRREL_NGINX_IP" =~ ^[0-9]{1,3}(\.[0-9]{1,3}){3}$ ]] || die "SQUIRREL_NGINX_IP must be an IPv4 address"
    [[ "$SQUIRREL_PORT" =~ ^[0-9]+$ ]] || die "SQUIRREL_PORT must be a number"
    if [ -z "$SQUIRREL_MS_CLIENT_ID$SQUIRREL_GH_CLIENT_ID" ]; then echo "warning: no login provider configured, nobody can log in" >&2; fi
    if [ -z "$SQUIRREL_ALLOWED_USERS" ]; then echo "warning: the allow-list is empty, every login gets 403 until you set it" >&2; fi
}

install_packages() {
    log "Installing packages"
    apk update -q
    # No compilers, no SSH server (D33). The .NET runtime comes from apk, so apk upgrade patches it (D32).
    apk add -q aspnetcore10-runtime postgresql18 postgresql18-client nftables ca-certificates tzdata curl bash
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

# Claude Code from Anthropic's signed apk repository (D32), pinned, no self-update (D33). No service uses it yet.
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

create_user() {
    getent group squirrel >/dev/null || addgroup -S squirrel
    id squirrel >/dev/null 2>&1 || adduser -S -D -H -h /var/empty -s /sbin/nologin -G squirrel -g squirrel squirrel
}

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

    DB_PASSWORD="$(existing Postgres__ConnectionString | sed -n 's/.*Password=\([^;]*\).*/\1/p')"
    if [ -z "$DB_PASSWORD" ]; then DB_PASSWORD="$(head -c 24 /dev/urandom | od -An -tx1 | tr -d ' \n')"; fi
    local psql=(su -s /bin/sh postgres -c)
    if [ "$("${psql[@]}" "psql -tAc \"SELECT 1 FROM pg_roles WHERE rolname = 'squirrel'\"")" != 1 ]; then
        "${psql[@]}" "psql -qc \"CREATE ROLE squirrel LOGIN\""
    fi
    "${psql[@]}" "psql -qc \"ALTER ROLE squirrel PASSWORD '$DB_PASSWORD'\""
    if [ "$("${psql[@]}" "psql -tAc \"SELECT 1 FROM pg_database WHERE datname = 'squirrel'\"")" != 1 ]; then
        "${psql[@]}" "createdb -O squirrel squirrel"
    fi
}

write_env() {
    local tmp
    log "Writing $ENV_FILE"
    mkdir -p /etc/squirrel
    chown root:squirrel /etc/squirrel
    chmod 0750 /etc/squirrel
    tmp="$(mktemp /etc/squirrel/.env.XXXXXX)"
    {
        echo "# Squirrel config, written by squirrel-install.sh. Secrets: keep this file root:squirrel 0640."
        line SQUIRREL_HOSTNAME "$SQUIRREL_HOSTNAME"
        line SQUIRREL_NGINX_IP "$SQUIRREL_NGINX_IP"
        line SQUIRREL_PORT "$SQUIRREL_PORT"
        line ASPNETCORE_ENVIRONMENT Production
        line ASPNETCORE_URLS "http://0.0.0.0:$SQUIRREL_PORT"
        line DOTNET_CLI_TELEMETRY_OPTOUT 1
        line Store__Provider Postgres
        line Queue__Provider Postgres
        # GSS off: no Kerberos on localhost, so libgssapi_krb5 (krb5-libs) is not needed.
        line Postgres__ConnectionString "Host=127.0.0.1;Database=squirrel;Username=squirrel;Password=$DB_PASSWORD;Gss Encryption Mode=Disable"
        line ReverseProxy__KnownProxies__0 "$SQUIRREL_NGINX_IP"
        line SQUIRREL_ALLOWED_USERS "$SQUIRREL_ALLOWED_USERS"
        line Auth__AllowedUsers "$SQUIRREL_ALLOWED_USERS"
        line SQUIRREL_MS_CLIENT_ID "$SQUIRREL_MS_CLIENT_ID"
        line Auth__Microsoft__ClientId "$SQUIRREL_MS_CLIENT_ID"
        line SQUIRREL_MS_CLIENT_SECRET "${SQUIRREL_MS_CLIENT_SECRET:-}"
        line Auth__Microsoft__ClientSecret "${SQUIRREL_MS_CLIENT_SECRET:-}"
        line SQUIRREL_GH_CLIENT_ID "$SQUIRREL_GH_CLIENT_ID"
        line Auth__GitHub__ClientId "$SQUIRREL_GH_CLIENT_ID"
        line SQUIRREL_GH_CLIENT_SECRET "${SQUIRREL_GH_CLIENT_SECRET:-}"
        line Auth__GitHub__ClientSecret "${SQUIRREL_GH_CLIENT_SECRET:-}"
    } > "$tmp"
    chown root:squirrel "$tmp"
    chmod 0640 "$tmp"
    mv -f "$tmp" "$ENV_FILE"
}

line() { if [ -n "$2" ]; then printf "%s='%s'\n" "$1" "$2"; fi; }

wait_healthy() {
    for _ in $(seq 1 45); do
        if curl -fs -o /dev/null "http://127.0.0.1:$SQUIRREL_PORT/health"; then return 0; fi
        sleep 2
    done
    return 1
}

# Inbound: only nginx to the app port, plus established traffic (D33). The rest is Alpine's default ruleset (policy drop).
setup_firewall() {
    log "Configuring nftables"
    mkdir -p /etc/nftables.d
    cat > /etc/nftables.d/squirrel.nft <<EOF
# Written by squirrel-install.sh
table inet filter {
	chain input {
		ip saddr $SQUIRREL_NGINX_IP tcp dport $SQUIRREL_PORT accept comment "nginx to squirrel-web (D33)"
	}
}
EOF
    rc-update add nftables default >/dev/null
    rc-service nftables restart >/dev/null || die "nftables did not load. The container needs nf_tables support (Proxmox LXC has it)."
}

setup_cron() {
    log "Scheduling the nightly backup and OS update"
    mkdir -p /var/log/squirrel /etc/periodic/daily
    # run-parts runs these at 02:00 in name order: the backup first, then the upgrade.
    printf '#!/bin/sh\nexec /usr/local/bin/squirrel-backup >> /var/log/squirrel/backup.log 2>&1\n' > /etc/periodic/daily/squirrel-backup
    printf '#!/bin/sh\nexec /usr/local/bin/squirrel-os-upgrade >> /var/log/squirrel/os-upgrade.log 2>&1\n' > /etc/periodic/daily/squirrel-os-upgrade
    chmod 0755 /etc/periodic/daily/squirrel-backup /etc/periodic/daily/squirrel-os-upgrade
    rc-update add crond default >/dev/null
    rc-service crond start >/dev/null 2>&1 || true
}

main() {
    local from="" answers="" work
    while [ $# -gt 0 ]; do
        case "$1" in
            --from) from="${2:?}"; shift 2 ;;
            --answers) answers="${2:?}"; shift 2 ;;
            *) die "usage: squirrel-install.sh [--from <tarball>] [--answers <file>]" ;;
        esac
    done
    [ "$(id -u)" = 0 ] || die "run as root"
    [ -f /etc/alpine-release ] || die "this script is for Alpine Linux"
    if [ -n "$from" ]; then [ -f "$from" ] || die "$from does not exist"; fi
    [ -n "$from" ] || [ -L /opt/squirrel/current ] || die "--from <tarball> is required for the first install"
    if [ -n "$answers" ]; then
        set -a
        # shellcheck source=/dev/null
        . "$answers"
        set +a
        rm -f "$answers"
    fi

    configure
    install_packages
    install_claude_code
    create_user
    setup_postgres
    write_env
    setup_firewall

    if [ -n "$from" ]; then
        work="$(mktemp -d)"
        tar -xzf "$from" -C "$work" deploy/proxmox/install/squirrel.sh
        bash "$work/deploy/proxmox/install/squirrel.sh" update --from "$from"
        rm -rf "$work"
    fi
    rc-update add squirrel-web default >/dev/null
    # A changed config takes effect only after a restart (an update to the current release does not restart).
    rc-service squirrel-web restart >/dev/null
    wait_healthy || die "squirrel-web is not healthy. Logs: /var/log/squirrel/web.log"

    setup_cron
    squirrel-backup >/dev/null

    log "Done. Squirrel $(basename "$(readlink /opt/squirrel/current)") listens on port $SQUIRREL_PORT for $SQUIRREL_NGINX_IP only."
    echo "    OAuth callback URLs: https://$SQUIRREL_HOSTNAME/signin-oidc (Microsoft), https://$SQUIRREL_HOSTNAME/signin-github (GitHub)"
    echo "    Commands: squirrel-status, squirrel-update, squirrel-rollback, squirrel-backup"
}

main "$@"
