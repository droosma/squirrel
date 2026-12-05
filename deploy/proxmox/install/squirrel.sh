#!/usr/bin/env bash
# Squirrel operations inside the LXC (DESIGN.md D33, D34, D37). Installed as /usr/local/lib/squirrel/squirrel.sh.
# Run it through the links squirrel-update, squirrel-rollback, squirrel-status, squirrel-backup, squirrel-os-upgrade,
# or as: squirrel.sh <update|fetch|rollback|status|backup|os-upgrade> [args].
#
#   squirrel-update [--version <tag> | --from <tarball>] [--skip-provenance]
#   squirrel.sh fetch (--version <tag> | --from <tarball>) --to <folder> [--skip-provenance]   (squirrel-install.sh uses it)
#   squirrel.sh tools <release-dir>   installs the scripts and services of a release folder (squirrel-update uses it)
#   squirrel.sh media     installs ffmpeg, quickjs, gnupg, the nightly yt-dlp cron file and runs squirrel-ytdlp-update once (squirrel-update uses it)
#   squirrel.sh children  creates the media and Claude Code child users, the doas rule and claude.env (ensure_media runs it too; squirrel-install.sh uses it)
#   squirrel.sh runtime   moves Alpine to ALPINE_TARGET (restarting PostgreSQL and refreshing collations when icu-libs or postgresql18 changed),
#                         installs the .NET runtime of this release, then the media tools (squirrel-install.sh, squirrel-update and CI use it)
#
# Without --version and --from, squirrel-update installs the latest GitHub Release of $SQUIRREL_REPO (DESIGN.md D55).
# It does nothing when that release is the current one. Every release is checked before anything in it runs (INST-1, D55):
#   1. checksum:   <tarball>.sha256 must be there and match.
#   2. version:    VERSION in the tarball must be the version of the release tag (no downgrade through a wrong asset).
#   3. provenance: cosign checks <tarball>.sigstore.json, the GitHub build provenance attestation (verify_provenance).
# --skip-provenance skips step 3 only. Use it only for a tarball that you checked yourself (deploy/proxmox/README.md).
# The download needs no token: the repository is public. Hosts: api.github.com, github.com, release-assets.githubusercontent.com
# (the asset redirect) and tuf-repo-cdn.sigstore.dev (the Sigstore trust root). nftables allows them: they are public.
# shellcheck disable=SC2012 # ls -t sorts by time; the names are versions and generated dump names
set -euo pipefail

ROOT=/opt/squirrel
ENV_FILE=/etc/squirrel/squirrel.env
MIGRATE_ENV=/etc/squirrel/migrate.env
BACKUP_DIR=/var/backups/squirrel
LIB_DIR=/usr/local/lib/squirrel
KEEP_RELEASES=3
KEEP_BACKUPS="${SQUIRREL_KEEP_BACKUPS:-14}"
COMMANDS="update rollback status backup os-upgrade"
SERVICES="squirrel-web squirrel-worker"
SQUIRREL_REPO="${SQUIRREL_REPO:-droosma/squirrel}"
# Only deploy/test/test-install.sh sets another API address. The provenance check does not trust the API.
GITHUB_API="${SQUIRREL_GITHUB_API:-https://api.github.com}"
OIDC_ISSUER=https://token.actions.githubusercontent.com
# The ASP.NET Core runtime of this release, from the Alpine stable repositories (D32). The only place that names it.
RUNTIME_PACKAGE=aspnetcore10-runtime
# The Alpine release every guest runs (D70). The only place that names it.
ALPINE_TARGET=3.25

die() { echo "error: $*" >&2; exit 1; }
log() { echo "==> $*"; }

load_env() {
    [ -r "$ENV_FILE" ] || die "$ENV_FILE is missing. Run squirrel-install.sh first."
    set -a
    # shellcheck source=/dev/null
    . "$ENV_FILE"
    set +a
}

current_version() { if [ -L "$ROOT/current" ]; then basename "$(readlink "$ROOT/current")"; fi; }

# Checks <tarball>.sha256. A tarball without one is refused (INST-1).
verify_checksum() {
    local tarball="$1"
    [ -f "$tarball.sha256" ] || die "$tarball.sha256 is missing: the checksum cannot be checked"
    (cd "$(dirname "$tarball")" && sha256sum -c "$(basename "$tarball").sha256" >/dev/null) || die "checksum mismatch for $tarball"
}

# Installs the download and check tools when they are missing (the first install runs this before its package step).
need_tools() {
    local tool missing=""
    for tool in curl jq cosign; do command -v "$tool" >/dev/null || missing="$missing $tool"; done
    if [ -n "$missing" ]; then
        log "Installing$missing"
        apk update -q
        # shellcheck disable=SC2086 # one package name per word
        apk add -q $missing
    fi
}

# A changed icu-libs or postgresql18 (D70). The running postmaster keeps the old binary and maps the old, now deleted ICU data.
pg_stamp() { apk info -v icu-libs postgresql18 2>/dev/null | sort | tr '\n' ' '; }
pg_running() { rc-service postgresql status >/dev/null 2>&1; }

wait_postgresql() {
    local _
    for _ in $(seq 1 60); do
        if pg_isready -q; then return 0; fi
        sleep 1
    done
    die "postgresql does not accept connections"
}

# REINDEX and REFRESH COLLATION VERSION for every database whose collation version differs from the one the OS provides
# (template1 and postgres included). Idempotent: it does nothing without a mismatch. Under set -e a failure stops the update.
refresh_collations() {
    local db
    wait_postgresql
    for db in $(su -s /bin/sh postgres -c "psql -Atq -d postgres -c 'SELECT datname FROM pg_database WHERE datallowconn AND datcollversion IS DISTINCT FROM pg_database_collation_actual_version(oid)'"); do
        log "Collation version of database $db differs from the OS: reindexing"
        su -s /bin/sh postgres -c "psql -q -v ON_ERROR_STOP=1 -d '$db' -c 'REINDEX DATABASE \"$db\"' -c 'ALTER DATABASE \"$db\" REFRESH COLLATION VERSION'"
        log "Database $db: collation version refreshed"
    done
}

# The D70 rule after an OS package change: restart a running PostgreSQL when icu-libs or postgresql18 changed since <stamp>
# (pg_stamp), then refresh the collations. Does nothing before PostgreSQL is installed and running (first install).
settle_postgresql() {
    pg_running || return 0
    if [ "$(pg_stamp)" != "$1" ]; then
        log "icu-libs or postgresql18 changed: restarting postgresql"
        restart_postgresql_alone
    fi
    refresh_collations
}

# Moves the guest to ALPINE_TARGET in place (D70), one release at a time (Alpine upgrade procedure). Only the Alpine
# lines of /etc/apk/repositories change (other repositories, such as Claude Code's, stay). Idempotent: it does nothing on
# the target release. Under set -e a failed apk stops the update before the new release switches.
ensure_alpine() {
    local current next stamp
    [ -r /etc/alpine-release ] || return 0
    stamp="$(pg_stamp)"
    current="$(cut -d. -f1,2 /etc/alpine-release)"
    while [ "$current" != "$ALPINE_TARGET" ] && [ "$(printf '%s\n%s\n' "$current" "$ALPINE_TARGET" | sort -V | head -n 1)" = "$current" ]; do
        next="${current%.*}.$((${current#*.} + 1))"
        if [ "$(printf '%s\n%s\n' "$next" "$ALPINE_TARGET" | sort -V | head -n 1)" != "$next" ] || [ "$next" = "$current" ]; then next="$ALPINE_TARGET"; fi
        log "Upgrading Alpine $current -> $next"
        sed -i -E "s#(/alpine/)v$current(/)#\1v$next\2#" /etc/apk/repositories
        apk update
        apk upgrade --available
        current="$next"
    done
    settle_postgresql "$stamp"
    log "Alpine $(cat /etc/alpine-release) (target $ALPINE_TARGET)"
}

# Installs RUNTIME_PACKAGE. squirrel-update runs it from the new release's script, so a release that needs another
# runtime gets it before its migration bundle runs.
ensure_runtime() {
    apk update -q
    apk add -q "$RUNTIME_PACKAGE"
}

# The build provenance check (INST-1, D55). cosign verifies the Sigstore bundle against the Sigstore public-good trust root
# (from its TUF repository): the certificate chain (Fulcio), the transparency log entry (Rekor), the signature over the
# in-toto statement, the SHA-256 of the tarball in the statement's subjects, the SLSA provenance v1 predicate type, and
# the certificate identity: this repository's release workflow at the tag of this version, from the GitHub Actions issuer.
# --new-bundle-format: the legacy JSON bundle path of cosign before 2.6.5 had an identity bypass (GHSA-fx35-mq7g-6g98).
verify_provenance() {
    local tarball="$1" version="$2" bundle="$1.sigstore.json" identity out
    identity="https://github.com/$SQUIRREL_REPO/.github/workflows/release.yml@refs/tags/v$version"
    [ -f "$bundle" ] || die "$bundle is missing: the build provenance cannot be checked"
    need_tools
    log "Checking the build provenance of $(basename "$tarball")"
    if ! out="$(HOME="${HOME:-/root}" cosign verify-blob-attestation --new-bundle-format --bundle "$bundle" --type slsaprovenance1 \
        --certificate-oidc-issuer "$OIDC_ISSUER" --certificate-identity "$identity" "$tarball" 2>&1)"; then
        printf '%s\n' "$out" | tail -n 5 >&2
        die "$tarball has no valid build provenance from $identity"
    fi
}

# The GitHub Release JSON of a tag, or of the latest release.
release_json() {
    local url="$GITHUB_API/repos/$SQUIRREL_REPO/releases/latest"
    if [ "$1" != latest ]; then url="$GITHUB_API/repos/$SQUIRREL_REPO/releases/tags/$1"; fi
    curl -fsSL -H "Accept: application/vnd.github+json" "$url" || die "cannot read the GitHub release '$1' of $SQUIRREL_REPO"
}

# Downloads the tarball for this machine with its .sha256 and .sigstore.json into a folder. Sets TARBALL.
download_release() {
    local json="$1" dir="$2" rid name file url
    case "$(uname -m)" in
        x86_64) rid=linux-musl-x64 ;;
        aarch64) rid=linux-musl-arm64 ;;
        *) die "no Squirrel release for $(uname -m)" ;;
    esac
    name="$(jq -r --arg rid "$rid" '[.assets[].name | select(startswith("squirrel-") and endswith("-" + $rid + ".tar.gz"))][0] // empty' <<< "$json")"
    [ -n "$name" ] || die "the release has no $rid tarball"
    for file in "$name" "$name.sha256" "$name.sigstore.json"; do
        url="$(jq -r --arg file "$file" '.assets[] | select(.name == $file) | .browser_download_url' <<< "$json")"
        # A missing .sha256 or .sigstore.json stops the check later, with a clear message.
        if [ -n "$url" ]; then curl -fsSL -o "$dir/$file" "$url" || die "cannot download $file"; fi
    done
    TARBALL="$dir/$name"
}

# Gets a release and checks it: checksum, version and provenance. Sets TARBALL and RELEASE_VERSION.
# get_release <folder> <tarball file or ""> <release JSON or ""> <skip provenance: 0 or 1>
get_release() {
    local dir="$1" from="$2" json="$3" skip="$4" tag=""
    if [ -n "$from" ]; then
        [ -f "$from" ] || die "$from does not exist"
        TARBALL="$from"
    else
        tag="$(jq -r .tag_name <<< "$json")"
        log "Downloading Squirrel $tag from $SQUIRREL_REPO"
        download_release "$json" "$dir"
    fi
    verify_checksum "$TARBALL"
    # Only reads VERSION: nothing in the tarball runs before the checks.
    RELEASE_VERSION="$(tar -xzf "$TARBALL" -O VERSION 2>/dev/null)" || die "$TARBALL has no VERSION file"
    case "$RELEASE_VERSION" in "" | *[!A-Za-z0-9._+-]*) die "the release has an invalid VERSION '$RELEASE_VERSION'" ;; esac
    if [ -n "$tag" ] && [ "$tag" != "v$RELEASE_VERSION" ]; then die "release $tag holds version $RELEASE_VERSION, not ${tag#v}"; fi
    if [ "$skip" = 1 ]; then
        echo "warning: --skip-provenance: the build provenance of $(basename "$TARBALL") is not checked" >&2
    else
        verify_provenance "$TARBALL" "$RELEASE_VERSION"
    fi
}

# Parses --version, --from, --to and --skip-provenance into OPT_TAG, OPT_FROM, OPT_TO and OPT_SKIP.
release_options() {
    OPT_TAG="" OPT_FROM="" OPT_TO="" OPT_SKIP=0
    while [ $# -gt 0 ]; do
        case "$1" in
            --version) OPT_TAG="${2:?--version needs a tag, for example v0.1.0}"; shift 2 ;;
            --from) OPT_FROM="${2:?--from needs a path}"; shift 2 ;;
            --to) OPT_TO="${2:?--to needs a folder}"; shift 2 ;;
            --skip-provenance) OPT_SKIP=1; shift ;;
            *) die "usage: squirrel-update [--version <tag> | --from <tarball>] [--skip-provenance]" ;;
        esac
    done
    if [ -n "$OPT_TAG" ] && [ -n "$OPT_FROM" ]; then die "use --version or --from, not both"; fi
}

# Copies this script, the installer and the OpenRC services from a release folder (a new inode, so a running copy is not changed).
# cmd_update runs it twice: the old script installs its own file list, then `squirrel.sh tools` of the new script installs the new list.
install_tools() {
    local release="$1" cmd script service
    mkdir -p "$LIB_DIR"
    for script in squirrel.sh squirrel-install.sh squirrel-onlink6.sh squirrel-ytdlp-update.sh squirrel-media-selftest.sh squirrel-claude-run.sh yt-dlp-public.key; do
        cp "$release/deploy/proxmox/install/$script" "$LIB_DIR/.$script.new"
        chmod 0755 "$LIB_DIR/.$script.new"
        mv -f "$LIB_DIR/.$script.new" "$LIB_DIR/$script"
    done
    for service in $SERVICES; do
        cp "$release/deploy/proxmox/install/$service.initd" "/etc/init.d/.$service.new"
        chmod 0755 "/etc/init.d/.$service.new"
        mv -f "/etc/init.d/.$service.new" "/etc/init.d/$service"
    done
    for cmd in $COMMANDS; do ln -sfn "$LIB_DIR/squirrel.sh" "/usr/local/bin/squirrel-$cmd"; done
    ln -sfn "$LIB_DIR/squirrel-ytdlp-update.sh" /usr/local/bin/squirrel-ytdlp-update
    ln -sfn "$LIB_DIR/squirrel-media-selftest.sh" /usr/local/bin/squirrel-media-selftest
}

# Brings a guest that was installed before D74 up to date: the media packages, the nightly yt-dlp cron file and one
# yt-dlp update. Idempotent. A failed yt-dlp download is not fatal: the nightly job retries.
ensure_media() {
    log "Checking the media tools (ffmpeg, quickjs, yt-dlp)"
    apk add -q ffmpeg quickjs gnupg
    mkdir -p /var/log/squirrel /etc/periodic/daily
    printf '#!/bin/sh\nexec /usr/local/bin/squirrel-ytdlp-update >> /var/log/squirrel/ytdlp-update.log 2>&1\n' > /etc/periodic/daily/squirrel-ytdlp-update
    chmod 0755 /etc/periodic/daily/squirrel-ytdlp-update
    /usr/local/bin/squirrel-ytdlp-update || echo "warning: yt-dlp is not installed yet, the nightly job retries" >&2
    # Older guests have no yt-dlp path in the worker env (the binary is not on PATH). Only when the worker env exists and lacks it.
    # D84: the setting is Media__YtDlpPath now. Rename an old line (once), else add the line.
    if [ -f /etc/squirrel/worker.env ]; then
        sed -i 's/^YouTube__YtDlpPath=/Media__YtDlpPath=/' /etc/squirrel/worker.env
        if ! grep -q '^Media__YtDlpPath=' /etc/squirrel/worker.env; then
            echo "Media__YtDlpPath='/usr/local/lib/squirrel/ytdlp/yt-dlp'" >> /etc/squirrel/worker.env
        fi
    fi
    # D85: Azure AI Speech lines only when both variables are set and the worker env has none yet.
    if [ -f /etc/squirrel/worker.env ] && [ -n "${SQUIRREL_AZURE_SPEECH_ENDPOINT:-}" ] && [ -n "${SQUIRREL_AZURE_SPEECH_KEY:-}" ] \
        && ! grep -q '^Media__AzureSpeech__Key=' /etc/squirrel/worker.env; then
        printf "Media__Transcriber='azure-speech'\nMedia__AzureSpeech__Endpoint='%s'\nMedia__AzureSpeech__Key='%s'\n" \
            "$SQUIRREL_AZURE_SPEECH_ENDPOINT" "$SQUIRREL_AZURE_SPEECH_KEY" >> /etc/squirrel/worker.env
    fi
    ensure_knowledge_env /etc/squirrel/worker.env "$ENV_FILE"
    ensure_children
}

WORKER_ENV=/etc/squirrel/worker.env
CLAUDE_ENV=/etc/squirrel/claude.env
EXCHANGE=/var/lib/squirrel-exchange

# The value of KEY in an env file (one quoted line), or nothing. Never echo it to a log.
env_value() { { sed -n "s/^$2='\(.*\)'\$/\1/p" "$1" 2>/dev/null || true; } | head -n 1; }

# SEC-12-05, D82: the media and Claude Code children run as their own users through doas. The one place that sets this up:
# squirrel-install.sh calls it (`squirrel.sh children`) and every update reaches it through ensure_media, so an old guest gets it
# before the new worker starts (the update of v0.12.1 calls only `tools` and `runtime` of the new script). Idempotent.
# Does nothing on a fresh install before squirrel-worker exists: squirrel-install.sh calls it again after create_users.
# Expand/contract: the token leaves worker.env here, so a rollback to a release without children puts it back (restore_claude_token).
ensure_children() {
    local child token
    id squirrel-worker >/dev/null 2>&1 || return 0
    apk add -q doas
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
    [ -f "$WORKER_ENV" ] || return 0
    token="$(env_value "$WORKER_ENV" CLAUDE_CODE_OAUTH_TOKEN)"
    [ -n "$token" ] || token="$(env_value "$WORKER_ENV" SQUIRREL_CLAUDE_TOKEN)"
    if [ ! -f "$CLAUDE_ENV" ]; then
        {
            echo "# Claude Code child config, written by squirrel-install.sh. Read by squirrel-claude-run as squirrel-claude only."
            echo "HOME='/var/lib/squirrel-claude'"
            echo "DISABLE_UPDATES='1'"
            echo "DISABLE_AUTOUPDATER='1'"
            if [ -n "$token" ]; then echo "CLAUDE_CODE_OAUTH_TOKEN='$token'"; fi
        } > "$CLAUDE_ENV.new"
        chown root:squirrel-claude "$CLAUDE_ENV.new"
        chmod 0640 "$CLAUDE_ENV.new"
        mv -f "$CLAUDE_ENV.new" "$CLAUDE_ENV"
    fi
    grep -q '^SQUIRREL_MEDIA_USER=' "$WORKER_ENV" || echo "SQUIRREL_MEDIA_USER='squirrel-media'" >> "$WORKER_ENV"
    grep -q '^SQUIRREL_CLAUDE_USER=' "$WORKER_ENV" || echo "SQUIRREL_CLAUDE_USER='squirrel-claude'" >> "$WORKER_ENV"
    # Only after claude.env holds the token (when there is one) does it leave worker.env.
    if [ -z "$token" ] || [ "$(env_value "$CLAUDE_ENV" CLAUDE_CODE_OAUTH_TOKEN)" = "$token" ]; then
        sed -i '/^SQUIRREL_CLAUDE_TOKEN=/d;/^CLAUDE_CODE_OAUTH_TOKEN=/d' "$WORKER_ENV"
    fi
    chown root:squirrel-worker "$WORKER_ENV"
    chmod 0640 "$WORKER_ENV"
}

# Rollback to a release from before D82 (no squirrel-claude-run.sh): its worker reads the token from worker.env, so put it back.
# A release with children gets ensure_children instead. Both run before the services restart.
# shortcut: the token then sits in both files until the next update or a rollback forward; upgrade if a release must never see it in worker.env.
match_claude_env() {
    local release="$1" token
    if [ -f "$release/deploy/proxmox/install/squirrel-claude-run.sh" ]; then ensure_children; return 0; fi
    [ -f "$WORKER_ENV" ] || return 0
    token="$(env_value "$CLAUDE_ENV" CLAUDE_CODE_OAUTH_TOKEN)"
    if [ -n "$token" ] && ! grep -q '^CLAUDE_CODE_OAUTH_TOKEN=' "$WORKER_ENV"; then
        printf "SQUIRREL_CLAUDE_TOKEN='%s'\nCLAUDE_CODE_OAUTH_TOKEN='%s'\n" "$token" "$token" >> "$WORKER_ENV"
    fi
    return 0
}

# D83: older guests poll only default,media and know no knowledge owner. Called from ensure_media, which the update of every older release
# runs through `runtime` or `media` (an old update script never calls a newer function by name). Only the exact old lane value is changed.
ensure_knowledge_env() {
    local env="$1" web="$2" owner
    [ -f "$env" ] || return 0
    sed -i "s/^Worker__Lanes='default,media'\$/Worker__Lanes='default,media,knowledge'/" "$env"
    if ! grep -q '^Knowledge__Owner=' "$env" && [ -f "$web" ]; then
        owner="$(sed -n "s/^Auth__AllowedUsers='\([^,']*\).*/\1/p" "$web" | head -n 1)"
        if [ -n "$owner" ]; then echo "Knowledge__Owner='$owner'" >> "$env"; fi
    fi
}

switch_to() { ln -sfn "releases/$1" "$ROOT/current"; }

# A failed restart must not end the script (set -e): the health gate decides, and cmd_update switches back.
restart_services() {
    local service
    for service in $SERVICES; do rc-service "$service" restart >/dev/null; done
}

# Both services need postgresql, so OpenRC stops them when postgresql restarts and starts them again in the background.
# A restart_services at the same time then fails ("Call to flock failed", "stopped by something else").
# So: stop them first, then restart postgresql. The caller starts them after it.
restart_postgresql_alone() {
    local service
    for service in $SERVICES; do rc-service --ifstarted "$service" stop >/dev/null; done
    rc-service postgresql restart
}

now_utc() { date -u +%Y-%m-%dT%H:%M:%S; }

# 200 from /health on loopback (the detailed answer, SEC-6) with a worker heartbeat in a later second than $1, the UTC time (%Y-%m-%dT%H:%M:%S)
# taken before the restart. The old worker's last beat is at most 30 s old, so "worker":"healthy" alone proves nothing.
# shortcut: compares whole seconds as text (fixed-width ISO times sort in time order); upgrade if the /health time format changes.
wait_healthy() {
    local since="$1" beat
    for _ in $(seq 1 45); do
        beat="$(curl -fs "http://127.0.0.1:${SQUIRREL_PORT:-8080}/health" 2>/dev/null | sed -n 's/.*"worker":{"lastBeatAt":"\([^"]*\)".*/\1/p')"
        if [ -n "$beat" ] && [ "${beat%%.*}" \> "$since" ]; then return 0; fi
        sleep 2
    done
    curl -sS "http://127.0.0.1:${SQUIRREL_PORT:-8080}/health" >&2 || true
    return 1
}

# The migration bundle runs as the database owner role (INST-2). Its connection string is in a root-only file.
migrate() {
    local release="$1" connection
    [ -r "$MIGRATE_ENV" ] || die "$MIGRATE_ENV is missing. Run squirrel-install.sh first."
    connection="$(sed -n "s/^Postgres__ConnectionString_Owner='\(.*\)'$/\1/p" "$MIGRATE_ENV")"
    [ -n "$connection" ] || die "$MIGRATE_ENV has no Postgres__ConnectionString_Owner"
    # In the environment, not argv: any user can read /proc/<pid>/cmdline. The design-time factory reads this variable.
    Postgres__ConnectionString="$connection" "$ROOT/releases/$release/efbundle"
}

# The services' role squirrel_app gets data access only: no DDL, and the migration history is read-only (INST-2).
# Runs after every migration, so new tables are covered.
grant_app_role() {
    su -s /bin/sh postgres -c "psql -q -v ON_ERROR_STOP=1 -d squirrel" <<'SQL'
GRANT USAGE ON SCHEMA public TO squirrel_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO squirrel_app;
GRANT USAGE, SELECT, UPDATE ON ALL SEQUENCES IN SCHEMA public TO squirrel_app;
REVOKE INSERT, UPDATE, DELETE ON "__EFMigrationsHistory" FROM squirrel_app;
SQL
}

# Keeps the current release, the previous one and the newest KEEP_RELEASES folders.
prune_releases() {
    local keep_current keep_previous dir
    keep_current="$(current_version)"
    keep_previous="$(cat "$ROOT/previous" 2>/dev/null || true)"
    for dir in $(ls -1t "$ROOT/releases" | tail -n +$((KEEP_RELEASES + 1))); do
        if [ "$dir" != "$keep_current" ] && [ "$dir" != "$keep_previous" ]; then rm -rf "${ROOT:?}/releases/$dir"; fi
    done
}

# squirrel.sh fetch: gets and checks a release before squirrel-install.sh installs packages, so a bad release stops the
# first install early. With --version, the files land in the --to folder.
cmd_fetch() {
    local json=""
    release_options "$@"
    [ -n "$OPT_FROM" ] || [ -n "$OPT_TAG" ] || die "usage: squirrel.sh fetch (--version <tag> | --from <tarball>) --to <folder>"
    [ -n "$OPT_FROM" ] || [ -d "$OPT_TO" ] || die "--to <folder> is required with --version"
    if [ -z "$OPT_FROM" ]; then need_tools; json="$(release_json "$OPT_TAG")"; fi
    get_release "$OPT_TO" "$OPT_FROM" "$json" "$OPT_SKIP"
    log "Release $RELEASE_VERSION passed the checks"
}

cmd_update() {
    local json="" latest new old
    release_options "$@"
    [ -z "$OPT_TO" ] || die "squirrel-update has no --to option"
    load_env
    old="$(current_version)"
    if [ -z "$OPT_FROM" ]; then
        need_tools
        json="$(release_json "${OPT_TAG:-latest}")"
        latest="$(jq -r .tag_name <<< "$json")"
        if [ "${latest#v}" = "$old" ]; then
            log "Squirrel $old is already the current release ($latest)"
            return 0
        fi
    fi
    WORK="$(mktemp -d)"
    trap 'rm -rf "$WORK"' EXIT
    get_release "$WORK" "$OPT_FROM" "$json" "$OPT_SKIP"

    mkdir "$WORK/release"
    tar -xzf "$TARBALL" -C "$WORK/release"
    new="$(cat "$WORK/release/VERSION")"
    [ "$new" = "$RELEASE_VERSION" ] || die "VERSION changed during the update"
    if [ "$new" = "$old" ]; then
        log "Squirrel $new is already the current release"
        return 0
    fi

    log "Installing release $new"
    mkdir -p "$ROOT/releases"
    rm -rf "${ROOT:?}/releases/$new"
    mv "$WORK/release" "$ROOT/releases/$new"
    chown -R root:root "$ROOT/releases/$new"
    chmod -R u=rwX,go=rX "$ROOT/releases/$new"
    chmod 0755 "$ROOT/releases/$new/efbundle"
    install_tools "$ROOT/releases/$new"
    # The tool list of the new release, from the new release's own script (the old script may not know every file).
    bash "$LIB_DIR/squirrel.sh" tools "$ROOT/releases/$new"
    # The runtime that the new release needs, from the new release's own script (the migration bundle needs it too).
    # It also installs the media tools: the update of v0.11.0 and older calls only `tools` and `runtime` of this script.
    bash "$LIB_DIR/squirrel.sh" runtime

    # Expand/contract (D31): the previous release keeps working on the new schema, so a failed start can switch back.
    log "Applying database migrations"
    migrate "$new"
    grant_app_role

    switch_to "$new"
    restart_at="$(now_utc)"
    restart_services || echo "warning: a service did not restart" >&2
    if wait_healthy "$restart_at"; then
        if [ -n "$old" ]; then echo "$old" > "$ROOT/previous"; fi
        prune_releases
        log "Squirrel $new is running and healthy"
        return 0
    fi
    if [ -n "$old" ]; then
        echo "error: release $new is not healthy, switching back to $old" >&2
        switch_to "$old"
        match_claude_env "$ROOT/releases/$old"
        # The new tools and init scripts stay installed: the old release installs its own again (CQ-12-23).
        bash "$ROOT/releases/$old/deploy/proxmox/install/squirrel.sh" tools "$ROOT/releases/$old" || echo "warning: the tools of release $old were not restored" >&2
        restart_at="$(now_utc)"
        restart_services || echo "warning: a service did not restart" >&2
        wait_healthy "$restart_at" || echo "error: release $old is not healthy either" >&2
    fi
    die "update to $new failed. Logs: /var/log/squirrel/web.log, /var/log/squirrel/worker.log"
}

cmd_rollback() {
    local old target
    load_env
    old="$(current_version)"
    target="$(cat "$ROOT/previous" 2>/dev/null || true)"
    if [ -z "$target" ] || [ ! -d "$ROOT/releases/$target" ]; then die "no previous release to roll back to"; fi
    log "Rolling back from $old to $target"
    switch_to "$target"
    match_claude_env "$ROOT/releases/$target"
    echo "$old" > "$ROOT/previous"
    restart_at="$(now_utc)"
    restart_services || echo "warning: a service did not restart" >&2
    wait_healthy "$restart_at" || die "release $target is not healthy. Logs: /var/log/squirrel/web.log, /var/log/squirrel/worker.log"
    log "Squirrel $target is running and healthy (run squirrel-rollback again to return to $old)"
}

cmd_status() {
    local service
    load_env
    echo "release:  $(current_version) (previous: $(cat "$ROOT/previous" 2>/dev/null || echo none))"
    echo "releases: $(ls -1 "$ROOT/releases" 2>/dev/null | tr '\n' ' ')"
    for service in $SERVICES postgresql; do rc-service "$service" status || true; done
    echo "health:   $(curl -sS "http://127.0.0.1:${SQUIRREL_PORT:-8080}/health" || echo unreachable)"
    echo "backup:   $(ls -1t "$BACKUP_DIR" 2>/dev/null | head -n 1)"
    echo "OAuth callbacks: https://${SQUIRREL_HOSTNAME:-<host>}/signin-oidc and https://${SQUIRREL_HOSTNAME:-<host>}/signin-github"
}

# Nightly pg_dump (D37). The dumps hold the cookie keys: mode 0600, folder 0700. Owner postgres (it can read all the
# data anyway), so the restore runs as postgres (deploy/proxmox/README.md) and the service users cannot read them.
cmd_backup() {
    local file
    # The parent folder must stay 0755, so postgres can reach its own folder.
    mkdir -p "$(dirname "$BACKUP_DIR")"
    umask 077
    mkdir -p "$BACKUP_DIR"
    chown postgres:postgres "$BACKUP_DIR"
    chmod 0700 "$BACKUP_DIR"
    file="$BACKUP_DIR/squirrel-$(date +%Y%m%d-%H%M%S).dump"
    su -s /bin/sh postgres -c "pg_dump --format=custom --file='$file.tmp' squirrel"
    chmod 0600 "$file.tmp"
    mv "$file.tmp" "$file"
    ls -1t "$BACKUP_DIR"/squirrel-*.dump | tail -n +$((KEEP_BACKUPS + 1)) | xargs -r rm -f
    log "Backup $file"
}

# Nightly OS update (D33). Alpine has no stable auto-update tool and apk restarts nothing, so restart the services here.
# claude-code stays on its pinned version (claude-code=<version> in /etc/apk/world).
cmd_os_upgrade() {
    local before after
    before="$(apk info -v | sort | md5sum)"
    ensure_runtime
    apk upgrade -q
    after="$(apk info -v | sort | md5sum)"
    if [ "$before" = "$after" ]; then
        log "No package changed"
        return 0
    fi
    log "Packages changed: restarting postgresql, squirrel-web and squirrel-worker"
    restart_at="$(now_utc)"
    # A failed PostgreSQL restart must not leave web and worker stopped (CQ-12-22): start them again, then report.
    if ! restart_postgresql_alone; then
        restart_services || echo "warning: a service did not restart" >&2
        die "postgresql did not restart after the OS update"
    fi
    refresh_collations
    restart_services || echo "warning: a service did not restart" >&2
    wait_healthy "$restart_at" || die "Squirrel is not healthy after the OS update. Logs: /var/log/squirrel/web.log, /var/log/squirrel/worker.log"
}

main() {
    local cmd
    cmd="$(basename "$0")"
    case "$cmd" in
        squirrel-*) cmd="${cmd#squirrel-}" ;;
        *) cmd="${1:-}"; shift || true ;;
    esac
    case "$cmd" in
        update) cmd_update "$@" ;;
        fetch) cmd_fetch "$@" ;;
        runtime) ensure_alpine; ensure_runtime; ensure_media ;;
        media) ensure_media ;;
        children) ensure_children ;;
        tools) install_tools "${1:?usage: squirrel.sh tools <release-dir>}" ;;
        rollback) cmd_rollback ;;
        status) cmd_status ;;
        backup) cmd_backup ;;
        os-upgrade) cmd_os_upgrade ;;
        wait-healthy) wait_healthy "${1:?usage: squirrel.sh wait-healthy <utc-time-before-restart>}" ;;
        *) die "usage: squirrel.sh <${COMMANDS// /|}> [args]" ;;
    esac
}

main "$@"
