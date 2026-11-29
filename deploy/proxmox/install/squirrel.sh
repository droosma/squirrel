#!/usr/bin/env bash
# Squirrel operations inside the LXC (DESIGN.md D33, D34, D37). Installed as /usr/local/lib/squirrel/squirrel.sh.
# Run it through the links squirrel-update, squirrel-rollback, squirrel-status, squirrel-backup, squirrel-os-upgrade,
# or as: squirrel.sh <update|rollback|status|backup|os-upgrade> [args].
# shellcheck disable=SC2012 # ls -t sorts by time; the names are versions and generated dump names
set -euo pipefail

ROOT=/opt/squirrel
ENV_FILE=/etc/squirrel/squirrel.env
BACKUP_DIR=/var/backups/squirrel
LIB_DIR=/usr/local/lib/squirrel
REPO="${SQUIRREL_REPO:-droosma/squirrel}"
KEEP_RELEASES=3
KEEP_BACKUPS="${SQUIRREL_KEEP_BACKUPS:-14}"
COMMANDS="update rollback status backup os-upgrade"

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

rid() {
    case "$(uname -m)" in
        x86_64) echo linux-musl-x64 ;;
        aarch64) echo linux-musl-arm64 ;;
        *) die "unsupported architecture $(uname -m)" ;;
    esac
}

# Downloads the release asset for this architecture and its .sha256 into <dir>. Prints the tarball path.
# The repository is private: set GITHUB_TOKEN (read access to contents) until it is public.
download() {
    local tag="$1" dir="$2" api="https://api.github.com/repos/$REPO/releases" url name
    local auth=()
    if [ -n "${GITHUB_TOKEN:-}" ]; then auth=(-H "Authorization: Bearer $GITHUB_TOKEN"); fi
    if [ "$tag" = latest ]; then url="$api/latest"; else url="$api/tags/$tag"; fi
    curl -fsSL "${auth[@]}" -H "Accept: application/vnd.github+json" "$url" > "$dir/release.json" \
        || die "cannot read release '$tag' of $REPO (private repository: set GITHUB_TOKEN)"
    # Each asset object lists "url" (…/releases/assets/<id>) before "name".
    grep -oE '"(url|name)": *"[^"]*"' "$dir/release.json" | sed -E 's/"(url|name)": *"([^"]*)"/\1 \2/' \
        | awk '$1 == "url" { u = $2 } $1 == "name" && u ~ /\/releases\/assets\// { print u, $2; u = "" }' \
        | grep -E " squirrel-.*-$(rid)\.tar\.gz(\.sha256)?$" > "$dir/assets" || die "release '$tag' has no squirrel-*-$(rid).tar.gz asset"
    while read -r url name; do
        curl -fsSL "${auth[@]}" -H "Accept: application/octet-stream" -o "$dir/$name" "$url"
    done < "$dir/assets"
    find "$dir" -name 'squirrel-*.tar.gz' | head -n 1
}

# Checks <tarball>.sha256 when it exists. A download always has one.
verify_checksum() {
    local tarball="$1"
    if [ -f "$tarball.sha256" ]; then
        (cd "$(dirname "$tarball")" && sha256sum -c "$(basename "$tarball").sha256" >/dev/null) || die "checksum mismatch for $tarball"
    else
        echo "warning: no $tarball.sha256, checksum not checked" >&2
    fi
}

# Copies this script, the installer and the OpenRC service from a release folder (a new inode, so a running copy is not changed).
install_tools() {
    local release="$1" cmd script
    mkdir -p "$LIB_DIR"
    for script in squirrel.sh squirrel-install.sh; do
        cp "$release/deploy/proxmox/install/$script" "$LIB_DIR/.$script.new"
        chmod 0755 "$LIB_DIR/.$script.new"
        mv -f "$LIB_DIR/.$script.new" "$LIB_DIR/$script"
    done
    cp "$release/deploy/proxmox/install/squirrel-web.initd" /etc/init.d/.squirrel-web.new
    chmod 0755 /etc/init.d/.squirrel-web.new
    mv -f /etc/init.d/.squirrel-web.new /etc/init.d/squirrel-web
    for cmd in $COMMANDS; do ln -sfn "$LIB_DIR/squirrel.sh" "/usr/local/bin/squirrel-$cmd"; done
}

switch_to() { ln -sfn "releases/$1" "$ROOT/current"; }

restart_web() { rc-service squirrel-web restart >/dev/null; }

wait_healthy() {
    for _ in $(seq 1 45); do
        if curl -fs -o /dev/null "http://127.0.0.1:${SQUIRREL_PORT:-8080}/health"; then return 0; fi
        sleep 2
    done
    curl -sS "http://127.0.0.1:${SQUIRREL_PORT:-8080}/health" >&2 || true
    return 1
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
    local from="" tag="latest" new old
    while [ $# -gt 0 ]; do
        case "$1" in
            --from) from="${2:?--from needs a path}"; shift 2 ;;
            --version) tag="${2:?--version needs a tag}"; shift 2 ;;
            *) die "usage: squirrel-update [--from <tarball> | --version <tag>]" ;;
        esac
    done
    load_env
    WORK="$(mktemp -d)"
    trap 'rm -rf "$WORK"' EXIT
    if [ -z "$from" ]; then
        log "Downloading release $tag of $REPO"
        from="$(download "$tag" "$WORK")"
    fi
    [ -f "$from" ] || die "$from does not exist"
    verify_checksum "$from"

    mkdir "$WORK/release"
    tar -xzf "$from" -C "$WORK/release"
    new="$(cat "$WORK/release/VERSION")"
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
    # shellcheck disable=SC2154 # set by the env file
    "$ROOT/releases/$new/efbundle" --connection "$Postgres__ConnectionString"

    switch_to "$new"
    restart_web
    if wait_healthy; then
        if [ -n "$old" ]; then echo "$old" > "$ROOT/previous"; fi
        prune_releases
        log "Squirrel $new is running and healthy"
        return 0
    fi
    if [ -n "$old" ]; then
        echo "error: release $new is not healthy, switching back to $old" >&2
        switch_to "$old"
        restart_web
        wait_healthy || echo "error: release $old is not healthy either" >&2
    fi
    die "update to $new failed. Logs: /var/log/squirrel/web.log"
}

cmd_rollback() {
    local old target
    load_env
    old="$(current_version)"
    target="$(cat "$ROOT/previous" 2>/dev/null || true)"
    [ -n "$target" ] && [ -d "$ROOT/releases/$target" ] || die "no previous release to roll back to"
    log "Rolling back from $old to $target"
    switch_to "$target"
    echo "$old" > "$ROOT/previous"
    restart_web
    wait_healthy || die "release $target is not healthy. Logs: /var/log/squirrel/web.log"
    log "Squirrel $target is running and healthy (run squirrel-rollback again to return to $old)"
}

cmd_status() {
    load_env
    echo "release:  $(current_version) (previous: $(cat "$ROOT/previous" 2>/dev/null || echo none))"
    echo "releases: $(ls -1 "$ROOT/releases" 2>/dev/null | tr '\n' ' ')"
    rc-service squirrel-web status || true
    rc-service postgresql status || true
    echo "health:   $(curl -sS "http://127.0.0.1:${SQUIRREL_PORT:-8080}/health" || echo unreachable)"
    echo "backup:   $(ls -1t "$BACKUP_DIR" 2>/dev/null | head -n 1)"
    echo "OAuth callbacks: https://${SQUIRREL_HOSTNAME:-<host>}/signin-oidc and https://${SQUIRREL_HOSTNAME:-<host>}/signin-github"
}

# Nightly pg_dump (D37). The dumps hold the cookie keys: mode 0600, folder 0700.
cmd_backup() {
    local file
    umask 077
    mkdir -p "$BACKUP_DIR"
    chmod 0700 "$BACKUP_DIR"
    file="$BACKUP_DIR/squirrel-$(date +%Y%m%d-%H%M%S).dump"
    su -s /bin/sh postgres -c "pg_dump --format=custom squirrel" > "$file.tmp"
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
    log "Packages changed: restarting postgresql and squirrel-web"
    rc-service postgresql restart
    rc-service squirrel-web restart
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
