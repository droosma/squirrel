#!/usr/bin/env bash
# Squirrel operations inside the LXC (DESIGN.md D33, D34, D37). Installed as /usr/local/lib/squirrel/squirrel.sh.
# Run it through the links squirrel-update, squirrel-rollback, squirrel-status, squirrel-backup, squirrel-os-upgrade,
# or as: squirrel.sh <update|fetch|rollback|status|backup|os-upgrade> [args].
#
#   squirrel-update [--version <tag> | --from <tarball>] [--skip-provenance]
#   squirrel.sh fetch (--version <tag> | --from <tarball>) --to <folder> [--skip-provenance]   (squirrel-install.sh uses it)
#   squirrel.sh runtime   installs the .NET runtime of this release (D58; squirrel-install.sh and squirrel-update use it)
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
# The ASP.NET Core runtime of this release (D32, D58). While no untagged (stable) repository has it, it comes from Alpine
# edge through a tagged repository: apk then takes only this package and its dotnet dependencies from edge.
RUNTIME_PACKAGE=aspnetcore11-runtime
EDGE_TAG=edgecommunity
EDGE_REPO="@$EDGE_TAG https://dl-cdn.alpinelinux.org/alpine/edge/community"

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

# Installs RUNTIME_PACKAGE (D58). Stable first: when an untagged repository has the package, it comes from there. A system
# that took it from edge then moves to stable in this order: add the package without the tag (this removes the tag from
# /etc/apk/world), remove the edge line, then apk upgrade --available. With the edge line removed first, apk refuses every
# upgrade ("missing repository tags"). Otherwise the package comes from the tagged edge repository.
ensure_runtime() {
    local policy
    apk update -q
    # apk policy lists one line per repository with the package. An untagged repository line starts with its URL.
    # The output is read first: "cmd | grep -q" fails under pipefail when grep exits before cmd finished writing.
    policy="$(apk policy "$RUNTIME_PACKAGE")"
    if grep -qE '^ +https?://' <<< "$policy"; then
        if grep -qxF "$RUNTIME_PACKAGE@$EDGE_TAG" /etc/apk/world; then
            log "An Alpine stable repository has $RUNTIME_PACKAGE: moving it from edge to stable (D58)"
            apk add -q "$RUNTIME_PACKAGE"
            sed -i "/^@$EDGE_TAG /d" /etc/apk/repositories
            apk update -q
            apk upgrade -q --available
        else
            apk add -q "$RUNTIME_PACKAGE"
        fi
    else
        grep -qxF "$EDGE_REPO" /etc/apk/repositories || echo "$EDGE_REPO" >> /etc/apk/repositories
        apk update -q
        apk add -q "$RUNTIME_PACKAGE@$EDGE_TAG"
    fi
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

# Both services need postgresql, so OpenRC stops and starts them when postgresql restarts. A restart_services at the same
# time then fails ("Call to flock failed", "stopped by something else"). So: stop them, restart postgresql, start them later.
restart_postgresql_alone() {
    local service
    for service in $SERVICES; do rc-service --ifstarted "$service" stop >/dev/null; done
    rc-service postgresql restart
}

packages_hash() { apk info -v | sort | md5sum; }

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
    local json="" latest new old before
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
    # The runtime that the new release needs, from the new release's own script (the migration bundle needs it too).
    # Changed packages (a runtime patch, or the move to stable with its system libraries) restart postgresql here;
    # squirrel-web and squirrel-worker start after the switch.
    before="$(packages_hash)"
    bash "$LIB_DIR/squirrel.sh" runtime
    if [ "$before" != "$(packages_hash)" ]; then
        log "Packages changed: restarting postgresql"
        restart_postgresql_alone
    fi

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
# ensure_runtime moves the runtime from edge to stable when a stable repository has it (D58).
cmd_os_upgrade() {
    local before after
    before="$(packages_hash)"
    ensure_runtime
    apk upgrade -q
    after="$(packages_hash)"
    if [ "$before" = "$after" ]; then
        log "No package changed"
        return 0
    fi
    log "Packages changed: restarting postgresql, squirrel-web and squirrel-worker"
    restart_postgresql_alone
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
        fetch) cmd_fetch "$@" ;;
        runtime) ensure_runtime ;;
        rollback) cmd_rollback ;;
        status) cmd_status ;;
        backup) cmd_backup ;;
        os-upgrade) cmd_os_upgrade ;;
        *) die "usage: squirrel.sh <${COMMANDS// /|}> [args]" ;;
    esac
}

main "$@"
