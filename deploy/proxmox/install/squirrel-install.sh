#!/usr/bin/env bash
# Installs Squirrel in an Ubuntu 24.04 LXC (DESIGN.md D32-D34, D37). Runs inside the container as root. Idempotent:
# run it again to repair the install or to change the config.
#
# Usage: squirrel-install.sh [--version <tag> | --from <squirrel-<version>-<rid>.tar.gz>] [--skip-provenance] [--answers <file>]
# The first install needs --version (download the GitHub Release with this tag) or --from (a local tarball with its .sha256
# and .sigstore.json next to it). squirrel.sh must be next to this script: it gets the release and checks the checksum,
# the version and the build provenance (D55) before any package is installed. A failed check stops the install.
# Without --version and --from, a second run only applies the config (the installer is kept in /usr/local/lib/squirrel/).
#
# Config, first match wins: environment variables or the answers file (written by ct/squirrel.sh, deleted after reading),
# then the values in the current env files, then the default. On a terminal it asks only for the port.
# Without a complete login, an allowed user and the nginx address, and without an admin who can sign in, it ends with squirrel-setup: the
# link with the setup key, with which the login, the public address and the Claude token are set in the browser (D126, D127).
#   SQUIRREL_HOSTNAME        public host name, for example squirrel.example.com (optional). When set, the only allowed Host
#                            header; else every Host passes until the setup page stores the public address
#   SQUIRREL_NGINX_IP        nginx address: the only source the firewall lets in, and ReverseProxy:KnownProxies (optional:
#                            without it nothing gets in until the address is set in the setup page)
#   SQUIRREL_PORT            app port (default 8080)
#   SQUIRREL_ALLOWED_USERS   comma-separated immutable ids, for example github:12345678 (D35); empty denies everyone
#   SQUIRREL_MS_CLIENT_ID, SQUIRREL_MS_CLIENT_SECRET   Microsoft login (optional)
#   SQUIRREL_MS_ACCOUNTS     all (default) or personal: the same as "Supported account types" of the Microsoft app
#   SQUIRREL_GH_CLIENT_ID, SQUIRREL_GH_CLIENT_SECRET   GitHub login (optional)
#   SQUIRREL_ONEDRIVE_CLIENT_ID  client id (GUID) of an own Microsoft app for OneDrive; never asked (empty: keep
#                            OneDrive__ClientId of the env files, else the id of the release)
#   SQUIRREL_AZURE_SPEECH_ENDPOINT, SQUIRREL_AZURE_SPEECH_KEY   Azure AI Speech transcription (optional, D85). Both or neither
#   SQUIRREL_MEDIA           on or off (default off, D84). on: Media__Enabled, the whisper paths and the pinned model (or Azure Speech, no model)
#   SQUIRREL_CLAUDE_TOKEN    Claude Code token from `claude setup-token` (D12). Only the Claude Code child can read it (SEC-12-05).
#                            Empty: the worker sets every summary to blocked-auth (D20)
#   SQUIRREL_CLAUDE_VERSION  Claude Code native-installer version to pin (default: stable)
#   SQUIRREL_EXTENSION_ORIGINS  comma-separated browser extension origins that may save (Auth:ExtensionOrigins, SEC-3).
#                            Default: the release extension, chrome-extension://meggmfccnnkhiioojonkdoehhjmikmfl (D56).
#                            Firefox: add moz-extension://<uuid> from about:debugging
#
# Users and files (INST-2):
#   squirrel         runs squirrel-web.    /etc/squirrel/squirrel.env  root:squirrel 0640 (OAuth secrets, app DB role)
#   squirrel-worker  runs squirrel-worker. /etc/squirrel/worker.env    root:squirrel-worker 0640 (app DB role)
#   squirrel-media   runs yt-dlp, ffmpeg and whisper for the worker through doas. No file with secrets (SEC-12-05, D82)
#   squirrel-browser runs agent-browser and Chrome for the worker through doas, with the same IPv6 and private-address rules (D96)
#   squirrel-claude  runs Claude Code for the worker through doas. /etc/squirrel/claude.env root:squirrel-claude 0640 (Claude token)
#   root             runs the migrations.  /etc/squirrel/migrate.env   root:root 0600 (the DB owner role)
set -euo pipefail
# pct exec and cron start with a short PATH; the pinned tools (D87 d) live in /usr/local/bin.
export PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin

WEB_ENV=/etc/squirrel/squirrel.env
WORKER_ENV=/etc/squirrel/worker.env
CLAUDE_ENV=/etc/squirrel/claude.env
EXCHANGE=/var/lib/squirrel-exchange
MIGRATE_ENV=/etc/squirrel/migrate.env
WORKER_HOME=/var/lib/squirrel-worker
PG_CONF=/etc/postgresql/16/main
# The browser extension of the GitHub Release. Its manifest key gives it this id (D56, extension/tests/shared.test.js).
RELEASE_EXTENSION_ORIGIN=chrome-extension://meggmfccnnkhiioojonkdoehhjmikmfl

export LC_ALL=C.UTF-8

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

# setting VAR [default]: the environment or the answers file, else the current env files, else the default.
setting() {
    local var="$1" value="${!1:-}"
    value="${value:-$(existing "$var")}"
    value="${value:-${2:-}}"
    case "$value" in *"'"* | *$'\n'*) die "$var must not contain a single quote or a line break" ;; esac
    printf -v "$var" '%s' "$value"
}

# ask VAR "prompt" [default]: like setting, with a question on a terminal when no variable gives the value.
ask() {
    local var="$1" def value="${!1:-}"
    if [ -z "$value" ] && [ -t 0 ]; then
        def="$(existing "$var")"
        def="${def:-${3:-}}"
        read -r -p "$2${def:+ [$def]}: " value
        printf -v "$var" '%s' "$value"
    fi
    setting "$var" "${3:-}"
}

# OneDrive__ClientId of this server, also a line that was added by hand with or without quotes.
own_onedrive_client_id() {
    cat "$WEB_ENV" "$WORKER_ENV" 2>/dev/null | sed -n 's/^OneDrive__ClientId=//p' | tail -n 1 | tr -d "\"'\r" || true
}

# True when the nginx address or a complete login with an allowed user is missing: the setup page then asks for them.
needs_setup() {
    [ -z "$SQUIRREL_ALLOWED_USERS" ] && return 0
    [ -z "$SQUIRREL_NGINX_IP" ] && return 0
    { [ -z "$SQUIRREL_MS_CLIENT_ID" ] || [ -z "$SQUIRREL_MS_CLIENT_SECRET" ]; } \
        && { [ -z "$SQUIRREL_GH_CLIENT_ID" ] || [ -z "$SQUIRREL_GH_CLIENT_SECRET" ]; }
}

configure() {
    setting SQUIRREL_HOSTNAME
    setting SQUIRREL_NGINX_IP
    ask SQUIRREL_PORT "App port" 8080
    setting SQUIRREL_ALLOWED_USERS
    setting SQUIRREL_MS_CLIENT_ID
    setting SQUIRREL_MS_CLIENT_SECRET
    : "${SQUIRREL_MS_ACCOUNTS:=$(existing Auth__Microsoft__Accounts)}" # a re-run keeps a line that was added by hand
    setting SQUIRREL_MS_ACCOUNTS
    setting SQUIRREL_GH_CLIENT_ID
    setting SQUIRREL_GH_CLIENT_SECRET
    : "${SQUIRREL_ONEDRIVE_CLIENT_ID:=$(own_onedrive_client_id)}"
    setting SQUIRREL_ONEDRIVE_CLIENT_ID
    : "${SQUIRREL_AZURE_SPEECH_ENDPOINT:=$(existing Media__AzureSpeech__Endpoint)}" # a re-run keeps the lines (D85)
    : "${SQUIRREL_AZURE_SPEECH_KEY:=$(existing Media__AzureSpeech__Key)}"
    if [ -z "${SQUIRREL_MEDIA:-}" ] && [ "$(existing Media__Enabled)" = true ]; then SQUIRREL_MEDIA=on; fi # a re-run keeps media on
    setting SQUIRREL_MEDIA off
    : "${SQUIRREL_CLAUDE_TOKEN:=$(existing CLAUDE_CODE_OAUTH_TOKEN)}" # the token lives in claude.env under this name
    setting SQUIRREL_CLAUDE_TOKEN
    setting SQUIRREL_EXTENSION_ORIGINS "$RELEASE_EXTENSION_ORIGIN"

    [[ -z "$SQUIRREL_HOSTNAME" || "$SQUIRREL_HOSTNAME" =~ ^[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?$ ]] || die "SQUIRREL_HOSTNAME must be a host name, for example squirrel.example.com"
    [[ -z "$SQUIRREL_NGINX_IP" || "$SQUIRREL_NGINX_IP" =~ ^[0-9]{1,3}(\.[0-9]{1,3}){3}$ ]] || die "SQUIRREL_NGINX_IP must be an IPv4 address"
    [[ "$SQUIRREL_MS_ACCOUNTS" =~ ^(all|personal)?$ ]] || die "SQUIRREL_MS_ACCOUNTS must be all or personal"
    [[ "$SQUIRREL_MEDIA" =~ ^(on|off)$ ]] || die "SQUIRREL_MEDIA must be on or off"
    [[ "$SQUIRREL_PORT" =~ ^[0-9]+$ ]] || die "SQUIRREL_PORT must be a number"
    [[ -z "$SQUIRREL_ONEDRIVE_CLIENT_ID" || "$SQUIRREL_ONEDRIVE_CLIENT_ID" =~ ^[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$ ]] \
        || die "SQUIRREL_ONEDRIVE_CLIENT_ID (or OneDrive__ClientId in $WEB_ENV or $WORKER_ENV) must be a GUID"
}

# apt_get <args>: the apt_get of squirrel.sh (noninteractive, keeps local config files, waits for another apt run).
apt_get() { bash "$(dirname "$(readlink -f "$0")")/squirrel.sh" apt "$@"; }

# install_packages <squirrel.sh>
install_packages() {
    log "Installing packages"
    apt_get update >/dev/null
    # No compilers, no SSH server (D33). jq: the state files of squirrel-update, squirrel-export and squirrel-import.
    # ffmpeg: yt-dlp (D74) needs it. gnupg: squirrel-ytdlp-update checks the yt-dlp signature.
    # No cosign and no quickjs: noble has no cosign package, and its quickjs is older than the 2023-12-9 that yt-dlp needs
    # (D87 d). squirrel.sh installs pinned binaries of both.
    apt_get install postgresql postgresql-client nftables iproute2 ca-certificates tzdata curl cron logrotate jq ffmpeg gnupg doas >/dev/null
    # The .NET runtime and the media tools come through squirrel.sh (D32).
    bash "$1" runtime
    local ssh
    # dpkg-query exits 1 for a package it does not know (dropbear): that must not stop the install (pipefail).
    ssh="$( { dpkg-query -W -f='${db:Status-Abbrev} ${Package}\n' openssh-server dropbear 2>/dev/null || true; } | sed -n 's/^ii  //p' | tr '\n' ' ')"
    if [ -n "$ssh" ]; then
        systemctl disable --now ssh.socket ssh.service >/dev/null 2>&1 || true
        # shellcheck disable=SC2086 # one package name per word
        apt_get purge $ssh >/dev/null
        log "Removed the SSH server (use pct enter)"
    fi
}

# Claude Code from the native installer (D32), pinned, no self-update (D33). The worker runs it.
# The installer writes to $HOME/.local: use a temporary HOME and copy the binary to /usr/local/bin, because root's home is 0700.
# The script of claude.ai downloads the binary without a retry, so the whole step runs up to 3 times (#1261). The script
# goes to a file first: a half download never runs.
install_claude_code() {
    local version="${SQUIRREL_CLAUDE_VERSION:-stable}" work try rc wait=5 bin
    log "Installing Claude Code (pinned)"
    if [ ! -x /usr/local/bin/claude ] || [ -n "${SQUIRREL_CLAUDE_VERSION:-}" ]; then
        work="$(mktemp -d)"
        for try in 1 2 3; do
            rc=0
            mkdir "$work/$try"
            { curl -fsSL --retry 3 --max-time 60 -o "$work/$try/install.sh" https://claude.ai/install.sh \
                && HOME="$work/$try" timeout -k 10 600 bash "$work/$try/install.sh" "$version"; } >"$work/$try/log" 2>&1 || rc=$?
            [ "$rc" != 0 ] || break
            if [ "$try" = 3 ]; then
                tail -n 5 "$work/$try/log" >&2
                rm -rf "$work"
                die "the Claude Code install failed 3 times (last exit code $rc): check that this server reaches claude.ai, then run the same command again"
            fi
            log "Claude Code: the download broke off, trying again ($((try + 1)) of 3)"
            sleep "$wait"
            wait=20
        done
        bin="$(readlink -f "$work/$try/.local/bin/claude")"
        install -m 0755 -o root -g root "$bin" /usr/local/bin/claude || { rm -rf "$work"; die "the Claude Code binary is missing"; }
        rm -rf "$work"
    fi
    mkdir -p /etc/claude-code
    printf '{\n  "env": { "DISABLE_UPDATES": "1", "DISABLE_AUTOUPDATER": "1" }\n}\n' > /etc/claude-code/managed-settings.json
    printf 'export DISABLE_UPDATES=1\n' > /etc/profile.d/claude-code.sh
}

# One system user per service (D33, INST-2). No login shell. Only the worker has a home: Claude Code keeps its state there.
# create_users <squirrel.sh>
create_users() {
    id squirrel >/dev/null 2>&1 || useradd --system --no-create-home --home-dir /var/empty --shell /usr/sbin/nologin --user-group squirrel
    id squirrel-worker >/dev/null 2>&1 || useradd --system --no-create-home --home-dir "$WORKER_HOME" --shell /usr/sbin/nologin --user-group squirrel-worker
    mkdir -p "$WORKER_HOME"
    chown squirrel-worker:squirrel-worker "$WORKER_HOME"
    chmod 0700 "$WORKER_HOME"
    # SEC-12-05, D82: the media and Claude Code children (users, doas rule): one function in squirrel.sh, shared with the update.
    bash "$1" children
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
    sed -i -E "s/^#?listen_addresses *=.*/listen_addresses = 'localhost'/" "$PG_CONF/postgresql.conf"
    # Peer for the postgres superuser, passwords for everyone else.
    cat > "$PG_CONF/pg_hba.conf" <<'EOF'
# Written by squirrel-install.sh
local   all   postgres                 peer
local   all   all                      scram-sha-256
host    all   all   127.0.0.1/32       scram-sha-256
host    all   all   ::1/128            scram-sha-256
EOF
    chown postgres:postgres "$PG_CONF/pg_hba.conf"
    chmod 0640 "$PG_CONF/pg_hba.conf"
    systemctl enable postgresql >/dev/null 2>&1
    systemctl restart postgresql

    OWNER_PASSWORD="$(existing Postgres__ConnectionString_Owner | sed -n 's/.*Password=\([^;]*\).*/\1/p')"
    APP_PASSWORD="$(existing Postgres__ConnectionString | sed -n 's/.*Username=squirrel_app;Password=\([^;]*\).*/\1/p')"
    OWNER_PASSWORD="${OWNER_PASSWORD:-$(new_password)}"
    APP_PASSWORD="${APP_PASSWORD:-$(new_password)}"
    login_role squirrel "$OWNER_PASSWORD"
    login_role squirrel_app "$APP_PASSWORD"
    if [ "$(psql_admin "-tA -c \"SELECT 1 FROM pg_database WHERE datname = 'squirrel'\"")" != 1 ]; then
        su -s /bin/sh postgres -c "createdb -O squirrel -E UTF8 -T template0 --locale=C.UTF-8 squirrel"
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
        # Without a host name every Host passes until the public address is stored (it then sets AllowedHosts, D118).
        # The setup gate and the firewall protect that time.
        if [ -n "$SQUIRREL_HOSTNAME" ]; then line AllowedHosts "$SQUIRREL_HOSTNAME;localhost;127.0.0.1"; else line AllowedHosts "*"; fi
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
        line SQUIRREL_MS_ACCOUNTS "$SQUIRREL_MS_ACCOUNTS"
        line Auth__Microsoft__Accounts "$SQUIRREL_MS_ACCOUNTS"
        line SQUIRREL_GH_CLIENT_ID "$SQUIRREL_GH_CLIENT_ID"
        line Auth__GitHub__ClientId "$SQUIRREL_GH_CLIENT_ID"
        line SQUIRREL_GH_CLIENT_SECRET "${SQUIRREL_GH_CLIENT_SECRET:-}"
        line Auth__GitHub__ClientSecret "${SQUIRREL_GH_CLIENT_SECRET:-}"
        line OneDrive__ClientId "$SQUIRREL_ONEDRIVE_CLIENT_ID"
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
        line Media__YtDlpPath /usr/local/lib/squirrel/ytdlp/yt-dlp
        if [ "$SQUIRREL_MEDIA" = on ]; then
            line Media__Enabled true
            if [ -z "${SQUIRREL_AZURE_SPEECH_ENDPOINT:-}" ] || [ -z "${SQUIRREL_AZURE_SPEECH_KEY:-}" ]; then
                line Media__WhisperPath /opt/squirrel/current/whisper/whisper-cli
                line Media__WhisperModelPath /var/lib/squirrel-models/ggml-small.bin
            fi
        fi
        # D85: Azure AI Speech only when the owner sets both variables. The key stays in this file (0640), never in git or logs.
        if [ -n "${SQUIRREL_AZURE_SPEECH_ENDPOINT:-}" ] && [ -n "${SQUIRREL_AZURE_SPEECH_KEY:-}" ]; then
            line Media__Transcriber azure-speech
            line Media__AzureSpeech__Endpoint "$SQUIRREL_AZURE_SPEECH_ENDPOINT"
            line Media__AzureSpeech__Key "$SQUIRREL_AZURE_SPEECH_KEY"
        fi
        line Claude__Path /usr/local/bin/claude
        line OneDrive__ClientId "$SQUIRREL_ONEDRIVE_CLIENT_ID"
        # D96: the browser fallback is on when squirrel.sh installed agent-browser (x86_64). A re-run keeps it: this file is written again from here.
        if [ -x /usr/local/lib/squirrel/browser/agent-browser ]; then
            line SQUIRREL_BROWSER_USER squirrel-browser
            line Browser__Path /usr/local/lib/squirrel/browser/agent-browser
            line Browser__Enabled true
        fi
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

# Inbound: only nginx to the app port, plus established traffic (D33); the rest is the base ruleset below (policy drop).
# Outbound (INST-3): DNS and DHCP to any address, then no private, loopback, link-local or multicast address.
# Postgres stays reachable on loopback. The worker fetches only public addresses (SEC-1); this is the second fence.
setup_firewall() {
    log "Configuring nftables"
    mkdir -p /etc/nftables.d
    # Ubuntu's default ruleset accepts everything and has no include: write the base (policy drop, no port 22).
    cat > /etc/nftables.conf <<'EOF'
#!/usr/sbin/nft -f
# Written by squirrel-install.sh
flush ruleset

table inet filter {
	chain input {
		type filter hook input priority filter; policy drop;
		iifname "lo" accept
		ct state { established, related } accept
		meta l4proto { icmp, ipv6-icmp } accept
	}
	chain forward {
		type filter hook forward priority filter; policy drop;
	}
	chain output {
		type filter hook output priority filter; policy accept;
	}
}
include "/etc/nftables.d/*.nft"
EOF
    local nginx_rule=""
    if [ -n "$SQUIRREL_NGINX_IP" ]; then nginx_rule="ip saddr $SQUIRREL_NGINX_IP tcp dport $SQUIRREL_PORT accept comment \"nginx to squirrel-web (D33)\""; fi
    cat > /etc/nftables.d/squirrel.nft <<EOF
# Written by squirrel-install.sh
table inet filter {
	chain input {
		$nginx_rule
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
    systemctl enable nftables >/dev/null 2>&1
    systemctl restart nftables || die "nftables did not load. The container needs nf_tables support (Proxmox LXC has it)."
}

# The cron jobs run as root, so their logs and the log folder belong to root (INST-4). Each service log is a
# file of its own user in that folder (the systemd units create it).
setup_cron() {
    log "Scheduling the nightly backup and OS update"
    mkdir -p /var/log/squirrel /etc/cron.daily
    chown root:root /var/log/squirrel
    chmod 0755 /var/log/squirrel
    # /etc/crontab runs run-parts for /etc/cron.daily at 06:25, in name order: the backup first, then the upgrade.
    printf '#!/bin/sh\nexec /usr/local/bin/squirrel-backup >> /var/log/squirrel/backup.log 2>&1\n' > /etc/cron.daily/squirrel-backup
    printf '#!/bin/sh\nexec /usr/local/bin/squirrel-os-upgrade >> /var/log/squirrel/os-upgrade.log 2>&1\n' > /etc/cron.daily/squirrel-os-upgrade
    printf '#!/bin/sh\nexec /usr/local/bin/squirrel-ytdlp-update >> /var/log/squirrel/ytdlp-update.log 2>&1\n' > /etc/cron.daily/squirrel-ytdlp-update
    chmod 0755 /etc/cron.daily/squirrel-backup /etc/cron.daily/squirrel-os-upgrade /etc/cron.daily/squirrel-ytdlp-update
    systemctl enable --now cron >/dev/null 2>&1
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
    if ! grep -qx 'ID=ubuntu' /etc/os-release || ! grep -qx 'VERSION_ID="24.04"' /etc/os-release; then die "this script is for Ubuntu 24.04"; fi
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
    create_users "$ops"
    setup_postgres
    write_env
    setup_firewall
    setup_cron
    setup_logrotate

    # The update checks the release again, then installs it with its own copy of squirrel.sh.
    if [ -n "$from" ]; then SQUIRREL_NO_VERDICT=1 bash "$ops" update --from "$from" "${skip[@]}"; fi
    # D84: the pinned model, after the release (its checksum file) is in place. Fails closed. Azure Speech needs no model (D85).
    if [ "$SQUIRREL_MEDIA" = on ] && { [ -z "${SQUIRREL_AZURE_SPEECH_ENDPOINT:-}" ] || [ -z "${SQUIRREL_AZURE_SPEECH_KEY:-}" ]; }; then
        bash "$ops" whisper-model
    fi
    systemctl enable squirrel-web squirrel-worker >/dev/null 2>&1
    # A changed config takes effect only after a restart (an update to the current release does not restart).
    restart_at="$(date -u +%Y-%m-%dT%H:%M:%S)"
    # systemctl restart waits for the job, so restarting right after nftables or PostgreSQL does not race.
    systemctl restart squirrel-web squirrel-worker || die "squirrel-web or squirrel-worker did not restart"
    # The one wait_healthy lives in squirrel.sh; it reads the port from the environment.
    SQUIRREL_PORT="$SQUIRREL_PORT" bash "$ops" wait-healthy "$restart_at" || die "squirrel-web or squirrel-worker is not healthy. Logs: /var/log/squirrel/web.log, /var/log/squirrel/worker.log"

    # pct exec runs with a minimal PATH that lacks /usr/local/bin: call the helpers by full path.
    /usr/local/bin/squirrel-backup >/dev/null
    # A failed yt-dlp download must not fail the install: the nightly job tries again (D74).
    if ! /usr/local/bin/squirrel-ytdlp-update; then
        if [ -x /usr/local/lib/squirrel/ytdlp/yt-dlp ]; then
            echo "warning: yt-dlp is not refreshed, the installed version stays, the nightly job retries" >&2
        else
            echo "warning: yt-dlp is not installed yet, the nightly job retries" >&2
        fi
    fi

    local audience="nobody until the nginx address is set in setup"
    if [ -n "$SQUIRREL_NGINX_IP" ]; then audience="$SQUIRREL_NGINX_IP only"; fi
    log "Done. Squirrel $(basename "$(readlink /opt/squirrel/current)") listens on port $SQUIRREL_PORT for $audience."
    if [ -n "$SQUIRREL_HOSTNAME" ]; then
        echo "    OAuth callback URLs: https://$SQUIRREL_HOSTNAME/signin-oidc (Microsoft), https://$SQUIRREL_HOSTNAME/signin-github (GitHub)"
    fi
    echo "    Commands: squirrel-status, squirrel-update, squirrel-rollback, squirrel-backup, squirrel-ytdlp-update, squirrel-media-selftest, squirrel-browser-selftest"
    # Without setup, nothing else asks for the token. With setup, the page asks for it.
    if ! needs_setup && [ -z "$SQUIRREL_CLAUDE_TOKEN" ]; then echo "warning: no Claude Code token, every summary gets blocked-auth until you set it" >&2; fi
    # Last, so the address and the key end the output. A server with an admin who can sign in stays as it is.
    if needs_setup; then bash "$ops" setup --if-no-admin; fi
}

main "$@"
