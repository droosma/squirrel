#!/usr/bin/env bash
# Squirrel operations inside the LXC (DESIGN.md D33, D34, D37). Installed as /usr/local/lib/squirrel/squirrel.sh.
# Run it through the links squirrel-update, squirrel-rollback, squirrel-status, squirrel-backup, squirrel-os-upgrade,
# or as: squirrel.sh <update|rollback|status|backup|os-upgrade> [args].
# The container downloads no release: ct/squirrel.sh on the Proxmox host gets the release, checks its checksum and its
# build provenance, and pushes it in (INST-1). squirrel-update checks the checksum again.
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

# Copies this script, the installer and the OpenRC services from a release folder (a new inode, so a running copy is not changed).
install_tools() {
    local release="$1" cmd script service
    mkdir -p "$LIB_DIR"
    for script in squirrel.sh squirrel-install.sh; do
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
}

switch_to() { ln -sfn "releases/$1" "$ROOT/current"; }

restart_services() {
    local service
    for service in $SERVICES; do rc-service "$service" restart >/dev/null; done
}

# 200 from /health on loopback (the detailed answer, SEC-6) with a fresh worker heartbeat.
wait_healthy() {
    for _ in $(seq 1 45); do
        if curl -fs "http://127.0.0.1:${SQUIRREL_PORT:-8080}/health" 2>/dev/null | grep -qF '"worker":"healthy"'; then return 0; fi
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
    "$ROOT/releases/$release/efbundle" --connection "$connection"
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

cmd_update() {
    local from="" new old
    while [ $# -gt 0 ]; do
        case "$1" in
            --from) from="${2:?--from needs a path}"; shift 2 ;;
            *) die "usage: squirrel-update --from <tarball> (ct/squirrel.sh --update <ctid> on the Proxmox host gets a release)" ;;
        esac
    done
    [ -n "$from" ] || die "usage: squirrel-update --from <tarball>"
    load_env
    [ -f "$from" ] || die "$from does not exist"
    verify_checksum "$from"
    WORK="$(mktemp -d)"
    trap 'rm -rf "$WORK"' EXIT

    mkdir "$WORK/release"
    tar -xzf "$from" -C "$WORK/release"
    new="$(cat "$WORK/release/VERSION")"
    case "$new" in "" | *[!A-Za-z0-9._+-]*) die "the release has an invalid VERSION '$new'" ;; esac
    old="$(current_version)"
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

    # Expand/contract (D31): the previous release keeps working on the new schema, so a failed start can switch back.
    log "Applying database migrations"
    migrate "$new"
    grant_app_role

    switch_to "$new"
    restart_services
    if wait_healthy; then
        if [ -n "$old" ]; then echo "$old" > "$ROOT/previous"; fi
        prune_releases
        log "Squirrel $new is running and healthy"
        return 0
    fi
    if [ -n "$old" ]; then
        echo "error: release $new is not healthy, switching back to $old" >&2
        switch_to "$old"
        restart_services
        wait_healthy || echo "error: release $old is not healthy either" >&2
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
    echo "$old" > "$ROOT/previous"
    restart_services
    wait_healthy || die "release $target is not healthy. Logs: /var/log/squirrel/web.log, /var/log/squirrel/worker.log"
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
    apk update -q
    apk upgrade -q
    after="$(apk info -v | sort | md5sum)"
    if [ "$before" = "$after" ]; then
        log "No package changed"
        return 0
    fi
    log "Packages changed: restarting postgresql, squirrel-web and squirrel-worker"
    rc-service postgresql restart
    restart_services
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
        rollback) cmd_rollback ;;
        status) cmd_status ;;
        backup) cmd_backup ;;
        os-upgrade) cmd_os_upgrade ;;
        *) die "usage: squirrel.sh <${COMMANDS// /|}> [args]" ;;
    esac
}

main "$@"
