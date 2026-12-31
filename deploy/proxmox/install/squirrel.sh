#!/usr/bin/env bash
# Squirrel operations inside the LXC (DESIGN.md D33, D34, D37). Installed as /usr/local/lib/squirrel/squirrel.sh.
# Run it through the links update (/usr/bin/update, the same as squirrel-update), squirrel-update, squirrel-rollback, squirrel-status, squirrel-backup, squirrel-os-upgrade,
# squirrel-setup, squirrel-export, squirrel-import and squirrel-try (the three also in /usr/bin), squirrel-ytdlp-update, squirrel-media-selftest and
# squirrel-browser-selftest, or as: squirrel.sh <command> [args]. Each of them answers --help and -h (COMMAND_TABLE) and changes nothing then.
#
#   update [--version <tag> | --from <tarball>] [--skip-provenance]   (root; the output is also in /var/log/squirrel/update.log)
#                         It waits until no job runs, makes a backup, then installs. A closed terminal stops it with nothing
#                         changed before the install; from the install on it goes to its end.
#   squirrel.sh fetch (--version <tag> | --from <tarball>) --to <folder> [--skip-provenance]   (squirrel-install.sh uses it)
#   squirrel.sh tools <release-dir>   installs the scripts and services of a release folder and opens the console without a
#                         login (D912) (squirrel-update uses it)
#   squirrel.sh media     installs ffmpeg, quickjs (QuickJS-NG), gnupg, the nightly yt-dlp cron file and runs squirrel-ytdlp-update once (squirrel-update uses it)
#   squirrel.sh apt <args>  apt-get that waits for another apt run (squirrel-install.sh uses it)
#   squirrel.sh children  creates the media and Claude Code child users, the doas rule and claude.env (ensure_media runs it too; squirrel-install.sh uses it)
#   squirrel.sh whisper-model  downloads the pinned ggml small model into /var/lib/squirrel-models (squirrel-install.sh and squirrel-media-selftest use it)
#   squirrel.sh runtime   installs the .NET runtime of this release (restarting PostgreSQL and refreshing collations when libicu74,
#                         libc6 or postgresql-16 changed), then the media tools (squirrel-install.sh, squirrel-update and CI use it)
#   squirrel.sh browser   installs agent-browser and the pinned Chrome it drives (x86_64 only), the browser child user and worker.env lines (runtime runs it too)
#   squirrel.sh utf8      converts a SQL_ASCII database to UTF8 (a no-op on a UTF8 database; runtime and squirrel-update run it too)
#   squirrel-setup        makes a new setup key, opens the app port to the subnet of eth0 and prints the link with the key (D126, D127, D896)
#                         (--if-no-admin, for squirrel-install.sh: does nothing on a server with an admin, a login and an nginx address.
#                         --reopen: does not ask on a server with an admin, for pct exec)
#   squirrel.sh close-setup    closes that port again (the request of the web host)
#   squirrel-export [<file>]   (root) writes the database, the settings key and the values of the env files into one file that a
#                         password protects (default: /root/squirrel-<yyyymmdd-hhmmss>.squirrel). It never overwrites a file.
#   squirrel-import [--replace] <file>   (root) puts that file in place on this server (D881). The new database is made next to the
#                         old one; then the services stop and both are swapped. An error puts the old data and settings back.
#                         A server with items or an admin is refused without --replace and the typed word "replace".
#   squirrel.sh setup-expire   closes it when it has been open for 24 hours, and puts the old nginx address back when a new
#                         one had no check in 10 minutes (squirrel-setup-close.timer runs it)
#   squirrel.sh set-proxy, try-proxy, keep-proxy   the nginx address that was saved in the browser (requests of the web host, D945):
#                         for good, on trial for 10 minutes with the setup port open, and the end of a trial that worked
#   squirrel.sh app-export, app-import  (root) the export and the import of the app, in units of their own (D882)
#   squirrel.sh requests  runs the root actions that the web host asked for (squirrel-requests.service runs it, D121)
#                         `update` starts in the unit squirrel-app-update; each update writes /var/lib/squirrel/update-state.json (D878)
#   squirrel.sh wait-quiet <seconds>   waits until no job runs, so an update does not cut one off (0 = check once).
#                         Exit 0 quiet, 1 still busy (prints the kind and age of each running job), 2 the check failed
#
# Without --version and --from, update installs the latest GitHub Release of $SQUIRREL_REPO (DESIGN.md D55).
# It does nothing when that release is the current one. Every release is checked before anything in it runs (INST-1, D55):
#   1. checksum:   <tarball>.sha256 must be there and match.
#   2. version:    VERSION in the tarball must be the version of the release tag (no downgrade through a wrong asset).
#   3. provenance: cosign checks <tarball>.sigstore.json, the GitHub build provenance attestation (verify_provenance).
# --skip-provenance skips step 3 only. Use it only for a tarball that you checked yourself (deploy/proxmox/README.md).
# The download needs no token and no request to the GitHub API: the newest release is the redirect of releases/latest, and
# the file names are fixed (#1176). Hosts: github.com, release-assets.githubusercontent.com (the asset redirect) and tuf-repo-cdn.sigstore.dev (the Sigstore trust root). nftables allows them: they are public.
# shellcheck disable=SC2012 # ls -t sorts by time; the names are versions and generated dump names
set -euo pipefail
# pct exec and cron start with a short PATH; the pinned tools (D87 d) live in /usr/local/bin.
export PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
export LC_ALL=C.UTF-8

ROOT=/opt/squirrel
ENV_FILE=/etc/squirrel/squirrel.env
MIGRATE_ENV=/etc/squirrel/migrate.env
BACKUP_DIR=/var/backups/squirrel
LIB_DIR=/usr/local/lib/squirrel
KEEP_RELEASES=3
KEEP_BACKUPS="${SQUIRREL_KEEP_BACKUPS:-14}"
# The commands of the server: name;arguments;what it does. Each one has a link squirrel-<name> and answers --help with this.
# A command without arguments here refuses each argument. deploy/proxmox/README.md has the same rows.
COMMAND_TABLE=(
    "update;[--version <tag> | --from <tarball>] [--skip-provenance];Installs the latest release, or the one you give, after a backup."
    "rollback;;Switches back to the previous release."
    "status;;Shows the release, the services, the health and the newest backup."
    "backup;;Makes a dump of the database now."
    "os-upgrade;;Updates the packages of the system and restarts Squirrel when one changed."
    "setup;[--reopen];Makes a new setup key and opens the setup page to the local network."
    "export;[<file>];Writes the whole Squirrel to one file that a password protects."
    "import;[--replace] <file>;Puts an export in place on this server."
    "try;<step> (--item <id or address> | --items newest:<n>|topic:<name>) [options];Runs a step of the pipeline on saved links and saves no result."
    "ytdlp-update;;Installs the newest yt-dlp."
    "media-selftest;;Measures yt-dlp and whisper on this server."
    "browser-selftest;;Measures the browser on this server."
)
COMMANDS="$(printf '%s\n' "${COMMAND_TABLE[@]}" | cut -d ';' -f 1 | paste -sd ' ')"
SERVICES="squirrel-web squirrel-worker"
UPDATE_LOG=/var/log/squirrel/update.log
UPDATE_LOCK=/run/squirrel-update.lock
UPDATE_STATE=/var/lib/squirrel/update-state.json
APP_UPDATE_UNIT=squirrel-app-update
TRANSFER=/var/lib/squirrel/transfer
TRANSFER_STATE=/var/lib/squirrel
TRANSFER_WORK=/var/lib/squirrel/transfer-work
# SQUIRREL_QUIET_WAIT (seconds) is a test hook.
QUIET_WAIT="${SQUIRREL_QUIET_WAIT:-500}"
SQUIRREL_REPO="${SQUIRREL_REPO:-droosma/squirrel}"
# Only deploy/test/test-install.sh sets another address. The provenance check does not trust it.
GITHUB_URL="${SQUIRREL_GITHUB_URL:-https://github.com}"
OIDC_ISSUER=https://token.actions.githubusercontent.com
# The ASP.NET Core runtime of this release, from the Ubuntu archive (D32, D70). The only place that names it.
RUNTIME_PACKAGE=aspnetcore-runtime-10.0
# Pinned binaries (D87 d). cosign 2.6.6 (https://github.com/sigstore/cosign/releases/tag/v2.6.6, cosign_checksums.txt):
# the same CLI as 2.6.3, and newer than 2.6.5, which fixed GHSA-fx35-mq7g-6g98.
COSIGN_URL=https://github.com/sigstore/cosign/releases/download/v2.6.6
COSIGN_SHA256_AMD64=5fa3aa8eb78b8bdb29f129ee080a7581b411fa2240e270174f8b0ce18ef78905
COSIGN_SHA256_ARM64=542d347f063b024a68bdf6f84927f5093b9684c843021a04b0ecdf2fef9e39d7
# QuickJS-NG v0.18.0 (https://github.com/quickjs-ng/quickjs/releases/tag/v0.18.0): noble's quickjs is older than the yt-dlp minimum.
QJS_URL=https://github.com/quickjs-ng/quickjs/releases/download/v0.18.0
QJS_SHA256_X86_64=85ded23b9fabe8c1644fc40a8d2bbdd71157affcbd807359c618cc717ee24d7d
QJS_SHA256_AARCH64=2c005c7171424a598d31c53c8dc4a0ae2e4958eb6fbb37908c885a307c78187c
# agent-browser v0.45.1 (https://github.com/vercel-labs/agent-browser/releases/tag/v0.45.1, asset digests) and Chrome for Testing 159.0.8154.59
# (https://googlechromelabs.github.io/chrome-for-testing/, SHA-256 of chrome-linux64.zip computed by us). Chrome for Testing has no linux arm64 build.
# The URLs are test hooks (a file:// URL works with curl); the pins stay.
AGENT_BROWSER_URL="${SQUIRREL_AGENT_BROWSER_URL:-https://github.com/vercel-labs/agent-browser/releases/download/v0.45.1/agent-browser-linux-x64}"
AGENT_BROWSER_SHA256_X64=02a8212b11c45807eea77cee4dd3cd394f5b7574106d3b7f9d289fc23b934603
CHROME_URL="${SQUIRREL_CHROME_URL:-https://storage.googleapis.com/chrome-for-testing-public/159.0.8154.59/linux64/chrome-linux64.zip}"
CHROME_SHA256_X64=90a50ae501264dcba9ebacf3986475a8ca4fc42c455d06e431da85bea4cca423
BROWSER_DIR=/usr/local/lib/squirrel/browser
BROWSER_BIN=$BROWSER_DIR/agent-browser
BROWSER_HOME=/var/lib/squirrel-browser
# The system libraries of Chrome (Ubuntu 24.04 names).
BROWSER_PACKAGES="unzip fonts-liberation libnss3 libnspr4 libatk1.0-0t64 libatk-bridge2.0-0t64 libcups2t64 libdrm2 libxkbcommon0 libxcomposite1 libxdamage1 libxfixes3 libxrandr2 libgbm1 libasound2t64 libpango-1.0-0 libcairo2 libxext6 libx11-6 libxcb1 libdbus-1-3 libglib2.0-0t64 libgtk-3-0t64"

die() { DIE_MESSAGE="$*"; echo "error: $*" >&2; exit 1; }
log() { echo "==> $*"; }

# Another apt run (apt-daily.service) holds a lock for a while, and apt-get then fails at once: DPkg::Lock::Timeout does not
# cover the lists and archives locks. So a locked call is tried again for up to 5 minutes. A failed lock changes nothing.
# LANGUAGE=en keeps the matched messages in English. squirrel-install.sh uses it through `squirrel.sh apt`.
# SQUIRREL_APT_LOCK_WAIT (seconds) is a test hook.
apt_get() {
    local err rc wait="${SQUIRREL_APT_LOCK_WAIT:-300}" waiting=0 deadline
    deadline=$((SECONDS + wait))
    err="$(mktemp)"
    while :; do
        rc=0
        # stdout goes past the pipe (fd 3); stderr is shown and kept.
        { LANGUAGE=en DEBIAN_FRONTEND=noninteractive apt-get -y -q -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold "$@" 2>&1 >&3 3>&- | tee "$err" >&2; } 3>&1 || rc=$?
        if [ "$rc" = 0 ] || ! grep -qE 'Could not get lock|is another process using it' "$err"; then break; fi
        if [ "$SECONDS" -ge "$deadline" ]; then
            echo "error: another apt run still holds the lock after $wait s (systemctl status apt-daily.service apt-daily-upgrade.service). Run the command again when it is done." >&2
            break
        fi
        if [ "$waiting" = 0 ]; then echo "==> Another apt run holds a lock: waiting up to $wait s for it" >&2; waiting=1; fi
        sleep 5
    done
    rm -f "$err"
    if [ "$rc" != 0 ]; then echo "error: apt-get $* failed (exit $rc)" >&2; fi
    return "$rc"
}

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

# Downloads <url> and installs it as <dest> (root, 0755) only when its SHA-256 is <sha>. Fails closed. Does nothing when <dest> already matches.
install_pinned() {
    local url="$1" sha="$2" dest="$3" tmp have
    if [ -x "$dest" ] && [ "$(sha256sum "$dest" | cut -d ' ' -f 1)" = "$sha" ]; then return 0; fi
    tmp="$(mktemp)"
    if ! curl -fsSL --retry 3 --max-time 300 -o "$tmp" "$url"; then rm -f "$tmp"; die "download of $url failed"; fi
    have="$(sha256sum "$tmp" | cut -d ' ' -f 1)"
    if [ "$have" != "$sha" ]; then rm -f "$tmp"; die "SHA-256 of $url is $have, expected $sha"; fi
    install -o root -g root -m 0755 "$tmp" "$dest"
    rm -f "$tmp"
}

# cosign and QuickJS-NG: the pin of this machine (uname -m) decides the asset.
ensure_cosign() {
    case "$(uname -m)" in
        x86_64) install_pinned "$COSIGN_URL/cosign-linux-amd64" "$COSIGN_SHA256_AMD64" /usr/local/bin/cosign ;;
        aarch64) install_pinned "$COSIGN_URL/cosign-linux-arm64" "$COSIGN_SHA256_ARM64" /usr/local/bin/cosign ;;
        *) die "no cosign binary for $(uname -m)" ;;
    esac
}

ensure_qjs() {
    case "$(uname -m)" in
        x86_64) install_pinned "$QJS_URL/qjs-linux-x86_64" "$QJS_SHA256_X86_64" /usr/local/bin/qjs ;;
        aarch64) install_pinned "$QJS_URL/qjs-linux-aarch64" "$QJS_SHA256_AARCH64" /usr/local/bin/qjs ;;
        *) die "no QuickJS binary for $(uname -m)" ;;
    esac
}

# Installs the download and check tools when they are missing (the first install runs this before its package step).
need_tools() {
    local missing=""
    command -v curl >/dev/null || missing=" curl"
    [ -f /etc/ssl/certs/ca-certificates.crt ] || missing="$missing ca-certificates"
    if [ -n "$missing" ]; then
        log "Installing$missing"
        apt_get update
        # shellcheck disable=SC2086 # one package name per word
        apt_get install $missing
    fi
    ensure_cosign
}

# A changed libicu74, libc6 or postgresql-16 (D70). The running postmaster keeps the old binary and maps the old, now deleted ICU data.
# PostgreSQL 16 uses the libc collation provider by default, so libc6 counts.
pg_stamp() { dpkg-query -W -f '${Package}=${Version}\n' postgresql-16 libicu74 libc6 2>/dev/null || true; }
pg_running() { systemctl is-active --quiet postgresql; }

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

# The D70 rule after an OS package change: restart a running PostgreSQL when libicu74, libc6 or postgresql-16 changed since <stamp>
# (pg_stamp), then refresh the collations. Does nothing before PostgreSQL is installed and running (first install).
settle_postgresql() {
    pg_running || return 0
    if [ "$(pg_stamp)" != "$1" ]; then
        log "libicu74, libc6 or postgresql-16 changed: restarting postgresql"
        restart_postgresql_alone
    fi
    refresh_collations
}

# Installs RUNTIME_PACKAGE. squirrel-update runs it from the new release's script, so a release that needs another
# runtime gets it before its migration bundle runs.
ensure_runtime() {
    apt_get update
    apt_get install "$RUNTIME_PACKAGE" gnupg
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

# The reason of a 403 or 429 answer. GitHub says in Retry-After how many seconds to wait.
github_refused() {
    local status="$1" headers="$2" wait minutes again="later"
    wait="$(sed -n 's/^retry-after: *\([0-9]\{1,6\}\)\r*$/\1/Ip' "$headers" | tail -n 1)"
    if [ -n "$wait" ]; then
        minutes=$(((10#$wait + 59) / 60))
        again="in $minutes minutes"
        if [ "$minutes" -le 1 ]; then again="in 1 minute"; fi
    fi
    echo "GitHub refused the request (HTTP $status): this address made too many requests. Try again $again"
}

# github_get <headers file> <url> [curl options]: sets HTTP_STATUS. It stops the script when GitHub gives no answer or refuses.
# Call it and its callers without $(...): a die in a subshell does not reach the state file, which the app shows (#1176).
github_get() {
    local headers="$1" url="$2"
    shift 2
    HTTP_STATUS="$(curl -sS --connect-timeout 30 -D "$headers" -w '%{http_code}' "$@" "$url")" \
        || die "no answer from $GITHUB_URL: check that this server reaches it and run update again, or use update --from <tarball>"
    case "$HTTP_STATUS" in 403 | 429) die "$(github_refused "$HTTP_STATUS" "$headers")" ;; esac
}

# github_download <headers file> <url> <file>: as github_get for a file, and writes its size and its bytes to the update
# state, at most once a second. The size is the content-length of the answer after the redirect (#1171).
github_download() {
    local headers="$1" url="$2" file="$3" written=-1 rc=0
    : > "$headers"
    curl -sS --connect-timeout 30 -D "$headers" -w '%{http_code}' -L -o "$file" "$url" > "$headers.status" &
    DOWNLOAD_PID=$!
    while kill -0 "$DOWNLOAD_PID" 2>/dev/null; do
        if [ "$SECONDS" != "$written" ]; then
            written=$SECONDS
            DL_SIZE="$(sed -n 's/^content-length: *\([1-9][0-9]\{0,14\}\)\r*$/\1/Ip' "$headers" | tail -n 1)"
            DL_BYTES="$(stat -c %s "$file" 2>/dev/null || echo 0)"
            write_state running "$STATE_FROM" "${STATE_TO:-}" ""
        fi
        sleep 0.2
    done
    wait "$DOWNLOAD_PID" || rc=$?
    DOWNLOAD_PID=""
    [ "$rc" = 0 ] \
        || die "no answer from $GITHUB_URL: check that this server reaches it and run update again, or use update --from <tarball>"
    HTTP_STATUS="$(cat "$headers.status")"
    case "$HTTP_STATUS" in 403 | 429) die "$(github_refused "$HTTP_STATUS" "$headers")" ;; esac
}

# find_latest_tag <folder>: sets LATEST_TAG from the redirect of releases/latest to the page of the newest release.
find_latest_tag() {
    local headers="${1:?}/headers" url="$GITHUB_URL/$SQUIRREL_REPO/releases/latest"
    github_get "$headers" "$url" -I -o /dev/null --max-time 30
    LATEST_TAG="$(sed -n 's|^location: .*/releases/tag/\(v[0-9]\{1,9\}\.[0-9]\{1,9\}\.[0-9]\{1,9\}\)\r*$|\1|Ip' "$headers")"
    [ -n "$LATEST_TAG" ] || die "GitHub names no newest release of $SQUIRREL_REPO (HTTP $HTTP_STATUS): run update again later, or use update --version <tag>"
}

# download_release <tag> <folder>: the tarball for this machine with its .sha256 and .sigstore.json. Sets TARBALL.
download_release() {
    local tag="$1" dir="${2:?}" rid name file
    [[ "$tag" =~ ^v[A-Za-z0-9._+-]+$ ]] || die "--version needs a tag such as v0.1.0"
    case "$(uname -m)" in
        x86_64) rid=linux-x64 ;;
        aarch64) rid=linux-arm64 ;;
        *) die "no Squirrel release for $(uname -m)" ;;
    esac
    name="squirrel-${tag#v}-$rid.tar.gz"
    for file in "$name" "$name.sha256" "$name.sigstore.json"; do
        if [ "$file" = "$name" ] && [ -n "${STATE_FROM:-}" ]; then
            github_download "$dir/headers" "$GITHUB_URL/$SQUIRREL_REPO/releases/download/$tag/$file" "$dir/$file"
        else
            github_get "$dir/headers" "$GITHUB_URL/$SQUIRREL_REPO/releases/download/$tag/$file" -L -o "$dir/$file"
        fi
        case "$HTTP_STATUS" in
            200) ;;
            404)
                # The body is GitHub's error page. A missing .sha256 or .sigstore.json stops the check later, with a clear message.
                rm -f "${dir:?}/${file:?}"
                [ "$file" != "$name" ] || die "release $tag of $SQUIRREL_REPO has no file for $rid (HTTP 404), or there is no release $tag" ;;
            *) die "cannot download $file (HTTP $HTTP_STATUS)" ;;
        esac
    done
    rm -f "${dir:?}/headers" "${dir:?}/headers.status"
    TARBALL="$dir/$name"
}

# Gets a release and checks it: checksum, version and provenance. Sets TARBALL and RELEASE_VERSION.
# get_release <folder> <tarball file or ""> <release tag or ""> <skip provenance: 0 or 1>
get_release() {
    local dir="$1" from="$2" tag="$3" skip="$4"
    if [ -n "$from" ]; then
        [ -f "$from" ] || die "$from does not exist"
        TARBALL="$from"
    else
        log "Downloading Squirrel $tag from $SQUIRREL_REPO"
        download_release "$tag" "$dir"
    fi
    step verify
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
            *) die "usage: update [--version <tag> | --from <tarball>] [--skip-provenance]" ;;
        esac
    done
    if [ -n "$OPT_TAG" ] && [ -n "$OPT_FROM" ]; then die "use --version or --from, not both"; fi
}

# Copies this script, the installer and the systemd units from a release folder (a new inode, so a running copy is not changed).
# cmd_update runs it twice: the old script installs its own file list, then `squirrel.sh tools` of the new script installs the new list.
install_tools() {
    local release="$1" cmd script unit
    mkdir -p "$LIB_DIR"
    for script in squirrel.sh squirrel-install.sh squirrel-onlink6.sh squirrel-ytdlp-update.sh squirrel-media-selftest.sh squirrel-browser-selftest.sh squirrel-claude-run.sh yt-dlp-public.key; do
        cp "$release/deploy/proxmox/install/$script" "$LIB_DIR/.$script.new"
        chmod 0755 "$LIB_DIR/.$script.new"
        mv -f "$LIB_DIR/.$script.new" "$LIB_DIR/$script"
    done
    for unit in squirrel-web.service squirrel-worker.service squirrel-requests.service squirrel-requests.path \
        squirrel-setup-close.service squirrel-setup-close.timer; do
        cp "$release/deploy/proxmox/install/$unit" "/etc/systemd/system/.$unit.new"
        chmod 0644 "/etc/systemd/system/.$unit.new"
        mv -f "/etc/systemd/system/.$unit.new" "/etc/systemd/system/$unit"
    done
    systemctl daemon-reload
    systemctl enable --now squirrel-requests.path squirrel-setup-close.timer >/dev/null
    for cmd in $COMMANDS; do ln -sfn "$LIB_DIR/squirrel.sh" "/usr/local/bin/squirrel-$cmd"; done
    # pct enter and pct exec have no /usr/local/bin in their PATH.
    ln -sfn "$LIB_DIR/squirrel.sh" /usr/bin/update
    ln -sfn "$LIB_DIR/squirrel.sh" /usr/bin/squirrel-export
    ln -sfn "$LIB_DIR/squirrel.sh" /usr/bin/squirrel-import
    ln -sfn "$LIB_DIR/squirrel.sh" /usr/bin/squirrel-try
}

# put_file <mode> <file>: writes stdin to <file>, only when the content differs.
put_file() {
    local mode="$1" file="$2" new
    new="$(dirname "$file")/.$(basename "$file").new"
    mkdir -p "$(dirname "$file")" && cat > "$new" || return 1
    if cmp -s "$new" "$file"; then rm -f "$new"; else chmod "$mode" "$new" && mv -f "$new" "$file"; fi
}

# autologin_drop_in <unit> <agetty arguments of the distribution>: agetty logs root in. The distribution passes -o to login,
# and agetty then adds no -f of its own, so -f is in those options: without it login asks for a password.
autologin_drop_in() {
    printf "[Service]\nExecStart=\nExecStart=-/sbin/agetty -o '-p -f -- \\\\\\\\u' --autologin root %s\n" "$2" \
        | put_file 0644 "/etc/systemd/system/$1.d/squirrel-autologin.conf"
}

# D912: the console in Proxmox opens as root without a login. Only a terminal that still waits for a name (agetty) is
# restarted. A session keeps its process (login), and its terminal opens without a login after it ends.
setup_console() {
    local units unit pid
    autologin_drop_in container-getty@.service "--noclear - \$TERM" || return 1
    autologin_drop_in console-getty.service "--noclear --keep-baud - 115200,38400,9600 \$TERM" || return 1
    put_file 0755 /etc/update-motd.d/60-squirrel <<'EOF' || return 1
#!/bin/sh
# The first install restarts the terminals before the link "current" exists: then the only release folder gives the version.
release="$(readlink /opt/squirrel/current || ls /opt/squirrel/releases)"
echo "Squirrel $(basename "$release"). Update: update. Status: squirrel-status"
EOF
    systemctl daemon-reload || return 1
    units="$(systemctl list-units --plain --no-legend --state=active 'container-getty@*.service' console-getty.service)" || return 1
    while read -r unit _; do
        [ -n "$unit" ] || continue
        pid="$(systemctl show -p MainPID --value "$unit")" || return 1
        if [ "$(cat "/proc/$pid/comm" 2>/dev/null)" = agetty ]; then systemctl restart "$unit" || return 1; fi
    done <<< "$units"
}

ensure_console() {
    setup_console || echo "warning: the console of the container still asks for a login. Everything else goes on" >&2
}

# Brings a guest that was installed before D74 up to date: the media packages, the nightly yt-dlp cron file and one
# yt-dlp update. Idempotent. A failed yt-dlp download is not fatal: the nightly job retries.
ensure_media() {
    log "Checking the media tools (ffmpeg, quickjs, yt-dlp)"
    apt_get install ffmpeg gnupg curl ca-certificates
    ensure_qjs
    mkdir -p /var/log/squirrel /etc/cron.daily
    printf '#!/bin/sh\nexec /usr/local/bin/squirrel-ytdlp-update >> /var/log/squirrel/ytdlp-update.log 2>&1\n' > /etc/cron.daily/squirrel-ytdlp-update
    chmod 0755 /etc/cron.daily/squirrel-ytdlp-update
    if [ -x /usr/local/bin/squirrel-ytdlp-update ]; then
        if ! /usr/local/bin/squirrel-ytdlp-update; then
            if [ -x "$LIB_DIR/ytdlp/yt-dlp" ]; then
                echo "warning: yt-dlp is not refreshed, the installed version stays, the nightly job retries" >&2
            else
                echo "warning: yt-dlp is not installed yet, the nightly job retries" >&2
            fi
        fi
    fi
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

# D96: agent-browser and the Chrome it drives, pinned (SHA-256) under /usr/local/lib/squirrel/browser, root-owned. Fails closed: a wrong
# checksum leaves no binary. No-op when both match. x86_64 only: on another machine it warns and leaves the browser fallback off.
# Chrome runs through a wrapper that adds the flags an unprivileged LXC needs; the config of the browser user names the wrapper.
ensure_browser() {
    local want zip tmp stamp="$BROWSER_DIR/chrome.sha256"
    if [ "$(uname -m)" != x86_64 ]; then
        echo "warning: no Chrome for Testing build for $(uname -m): the browser fallback stays off" >&2
        return 0
    fi
    log "Checking the browser (agent-browser, Chrome)"
    # shellcheck disable=SC2086 # one package name per word
    apt_get install $BROWSER_PACKAGES || die "cannot install the Chrome libraries"
    mkdir -p "$BROWSER_DIR"
    install_pinned "$AGENT_BROWSER_URL" "$AGENT_BROWSER_SHA256_X64" "$BROWSER_BIN"
    want="$CHROME_SHA256_X64"
    if [ ! -x "$BROWSER_DIR/chrome-linux64/chrome" ] || [ "$(cat "$stamp" 2>/dev/null)" != "$want" ]; then
        tmp="$(mktemp -d)"
        zip="$tmp/chrome.zip"
        if ! curl -fsSL --retry 3 --max-time 600 -o "$zip" "$CHROME_URL"; then rm -rf "$tmp"; die "download of $CHROME_URL failed"; fi
        if [ "$(sha256sum "$zip" | cut -d ' ' -f 1)" != "$want" ]; then rm -rf "$tmp"; die "SHA-256 of $CHROME_URL does not match the pin"; fi
        unzip -q "$zip" -d "$tmp" || { rm -rf "$tmp"; die "cannot unpack Chrome"; }
        rm -rf "$BROWSER_DIR/chrome-linux64"
        mv "$tmp/chrome-linux64" "$BROWSER_DIR/chrome-linux64"
        chown -R root:root "$BROWSER_DIR/chrome-linux64"
        echo "$want" > "$stamp"
        rm -rf "$tmp"
    fi
    printf '#!/bin/sh\nexec %s/chrome-linux64/chrome --no-sandbox --disable-dev-shm-usage "$@"\n' "$BROWSER_DIR" > "$BROWSER_DIR/chrome"
    chmod 0755 "$BROWSER_DIR/chrome"
    # Creates the browser user, its config and the worker.env lines (nothing yet on a first install: the installer calls it again).
    ensure_children
}

MODEL_DIR=/var/lib/squirrel-models
MODEL_MIN_FREE_KB=1048576

# The worker shows this reason (D129).
model_failed() {
    echo "$1" > "$MODEL_DIR/ggml-small.bin.failed"
    chmod 0644 "$MODEL_DIR/ggml-small.bin.failed"
    die "$1"
}

# D84: the pinned whisper model (sha256 from the current release). No-op when the file matches; fails closed and leaves no model on a mismatch.
# A failure leaves ggml-small.bin.failed with the reason; a new attempt removes it (D129).
# SQUIRREL_WHISPER_MODEL_URL is a test hook (a file:// URL works with curl).
ensure_whisper_model() {
    local model="$MODEL_DIR/ggml-small.bin" want free url="${SQUIRREL_WHISPER_MODEL_URL:-https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small.bin}"
    mkdir -p "$MODEL_DIR"
    chmod 0755 "$MODEL_DIR"
    # The request unit and the nightly job can run at the same time.
    exec 9> "$MODEL_DIR/.lock"
    flock 9
    rm -f "$model.failed"
    read -r want _ < "$ROOT/current/whisper/ggml-small.bin.sha256" || model_failed "the current release has no ggml-small.bin.sha256"
    if [ -f "$model" ] && [ "$(sha256sum "$model" | cut -d ' ' -f 1)" = "$want" ]; then return 0; fi
    free="$(df -Pk "$MODEL_DIR" | awk 'NR == 2 { print $4 }')"
    [ "$free" -ge "$MODEL_MIN_FREE_KB" ] || model_failed "not enough free disk space for the model: $((free / 1024)) MB free, 1024 MB needed"
    echo "model:       downloading ggml-small.bin"
    # A stalled download fails, so that it can be tried again.
    curl -fsSL --retry 3 --connect-timeout 30 --speed-limit 1000 --speed-time 120 -o "$model.part" "$url" || { rm -f "$model.part"; model_failed "model download failed"; }
    [ "$(sha256sum "$model.part" | cut -d ' ' -f 1)" = "$want" ] || { rm -f "$model.part"; model_failed "ggml-small.bin does not match the pinned SHA-256"; }
    chmod 0644 "$model.part"
    mv "$model.part" "$model"
}

# D85: Azure AI Speech needs no model. The worker env turns it on, or the stored settings when they hold both halves (D118; only
# the names are read). Without a readable database only the worker env counts.
uses_azure_speech() {
    local stored
    [ "$(env_value "$WORKER_ENV" Media__Transcriber)" != azure-speech ] || return 0
    stored="$(su -s /bin/sh postgres -c "psql -XtAq -v ON_ERROR_STOP=1 -d squirrel -c 'SELECT name FROM instance_settings'" 2>/dev/null)" || return 1
    grep -qxF speech.endpoint <<<"$stored" && grep -qxF speech.key <<<"$stored"
}

# D129: the nightly job tries a failed download again. A process of its own, so a failure does not stop the OS update.
retry_whisper_model() {
    [ -e "$MODEL_DIR/ggml-small.bin.failed" ] || return 0
    ! uses_azure_speech || return 0
    bash "$LIB_DIR/squirrel.sh" whisper-model || echo "warning: the whisper model is still missing, the next nightly job retries" >&2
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
    apt_get install doas
    for child in squirrel-media squirrel-claude squirrel-browser; do
        getent group "$child" >/dev/null || groupadd --system "$child"
        id "$child" >/dev/null 2>&1 || useradd --system --no-create-home --home-dir "/var/lib/$child" --shell /usr/sbin/nologin --gid "$child" "$child"
        mkdir -p "/var/lib/$child"
        chown "$child:$child" "/var/lib/$child"
        chmod 0700 "/var/lib/$child"
    done
    # Work folders of the media tools: the worker owns them, the group squirrel-media writes (setgid: new folders keep the group).
    mkdir -p "$EXCHANGE"
    chown squirrel-worker:squirrel-media "$EXCHANGE"
    chmod 2770 "$EXCHANGE"
    printf 'permit nopass squirrel-worker as squirrel-media\npermit nopass squirrel-worker as squirrel-claude\npermit nopass squirrel-worker as squirrel-browser\n' > /etc/doas.conf
    chmod 0644 /etc/doas.conf
    if [ -x "$BROWSER_BIN" ]; then
        mkdir -p "$BROWSER_HOME/.agent-browser"
        printf '{\n  "executablePath": "%s/chrome"\n}\n' "$BROWSER_DIR" > "$BROWSER_HOME/.agent-browser/config.json"
        chown -R squirrel-browser:squirrel-browser "$BROWSER_HOME"
    fi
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
    # Only with the binary: a guest without it (arm64, a failed download) keeps the browser fallback off.
    if [ -x "$BROWSER_BIN" ] && ! grep -q '^Browser__Enabled=' "$WORKER_ENV"; then
        printf "SQUIRREL_BROWSER_USER='squirrel-browser'\nBrowser__Path='%s'\nBrowser__Enabled='true'\n" "$BROWSER_BIN" >> "$WORKER_ENV"
    fi
    chown root:squirrel-worker "$WORKER_ENV"
    chmod 0640 "$WORKER_ENV"
}

# Rollback to a release from before D82 (no squirrel-claude-run.sh): its worker reads the token from worker.env, so put it back.
# A release with children gets ensure_children instead. Both run before the services restart.
# shortcut: the token then sits in both files until the next update or a rollback forward; upgrade if a release must never see it in worker.env.
match_claude_env() {
    local release="$1" token
    # D122: a launcher from before stored settings knows no token file, and its worker never removes it. A rollback keeps the new
    # launcher installed, so the file goes now. A release that knows the file writes it again when its worker starts.
    grep -qsF /run/squirrel-claude/token "$release/deploy/proxmox/install/squirrel-claude-run.sh" || rm -f /run/squirrel-claude/token
    if [ -f "$release/deploy/proxmox/install/squirrel-claude-run.sh" ]; then ensure_children; return 0; fi
    [ -f "$WORKER_ENV" ] || return 0
    token="$(env_value "$CLAUDE_ENV" CLAUDE_CODE_OAUTH_TOKEN)"
    if [ -n "$token" ] && ! grep -q '^CLAUDE_CODE_OAUTH_TOKEN=' "$WORKER_ENV"; then
        printf "SQUIRREL_CLAUDE_TOKEN='%s'\nCLAUDE_CODE_OAUTH_TOKEN='%s'\n" "$token" "$token" >> "$WORKER_ENV"
    fi
    return 0
}

SETTINGS_KEY=/etc/squirrel/settings.key
REQUESTS=/var/lib/squirrel/requests

# D119, D121: the key of the stored settings (made once, never replaced; readable by the two services only) and the folder in
# which the web host asks for a root action. `tools` and `runtime` both call it, so the update by an older script gets it too.
# Does nothing before the service users exist (the first install runs `runtime` before create_users).
ensure_settings() {
    local user
    { id squirrel && id squirrel-worker; } >/dev/null 2>&1 || return 0
    getent group squirrel-settings >/dev/null || groupadd --system squirrel-settings
    for user in squirrel squirrel-worker; do usermod -aG squirrel-settings "$user"; done
    mkdir -p "$(dirname "$SETTINGS_KEY")"
    if [ ! -e "$SETTINGS_KEY" ]; then
        (umask 077; head -c 32 /dev/urandom > "$SETTINGS_KEY.new")
        mv "$SETTINGS_KEY.new" "$SETTINGS_KEY"
    fi
    chown root:squirrel-settings "$SETTINGS_KEY"
    chmod 0640 "$SETTINGS_KEY"
    # The parent stays root's, so the web host cannot replace the requests folder with a link.
    mkdir -p "$REQUESTS"
    chown root:root "$(dirname "$REQUESTS")"
    chmod 0755 "$(dirname "$REQUESTS")"
    chown squirrel:squirrel "$REQUESTS"
    chmod 0700 "$REQUESTS"
    mkdir -p "$TRANSFER"
    chown squirrel:squirrel "$TRANSFER"
    chmod 0700 "$TRANSFER"
    remove_stale_export
}

# A killed unit or a reboot leaves the working folder of the app export, with a whole or a partial export in it.
remove_stale_export() {
    if [ -d "$TRANSFER_WORK/export" ] && ! systemctl is-active --quiet squirrel-app-export; then rm -rf "$TRANSFER_WORK/export"; fi
}

# D126: the setup port is one rule in one file, which /etc/nftables.conf includes, so it survives a reboot. Only that rule is
# added or deleted: a reload of /etc/nftables.conf flushes the ruleset, which also drops the IPv6 table of the worker (D66),
# and a restart of nftables restarts the services that require it.
SETUP_NFT=/etc/nftables.d/squirrel-setup.nft
SETUP_SECONDS=86400

delete_rules() {
    local rules handle
    rules="$(nft -a list ruleset)" || die "cannot read the firewall rules"
    while read -r handle; do
        nft delete rule inet filter input handle "$handle"
    done < <(sed -n "s/.* comment \"$1\" # handle \([0-9]*\)\$/\1/p" <<< "$rules")
}

delete_setup_rule() { delete_rules squirrel-setup; }

setup_subnet() { ip -4 -o route show dev eth0 proto kernel scope link | awk 'NR == 1 { print $1 }'; }
own_address() { ip -4 -o addr show dev eth0 scope global | awk 'NR == 1 { sub(/\/.*/, "", $4); print $4 }'; }

# open_setup <subnet> <port>. The mtime of the file is the time of the opening.
open_setup() {
    mkdir -p "$(dirname "$SETUP_NFT")"
    cat > "$SETUP_NFT.new" <<EOF
# Written by squirrel-setup. close-setup and squirrel-setup-close.timer remove it (D126).
table inet filter {
	chain input {
		ip saddr $1 tcp dport $2 accept comment "squirrel-setup"
	}
}
EOF
    chmod 0644 "$SETUP_NFT.new"
    delete_setup_rule
    mv -f "$SETUP_NFT.new" "$SETUP_NFT"
    nft -f "$SETUP_NFT" || { rm -f "$SETUP_NFT"; die "cannot open the firewall"; }
}

# The rule goes first: when that fails, the file stays and the timer tries again.
close_setup() {
    if [ ! -e "$SETUP_NFT" ]; then log "Setup is not open: nothing to close"; return 0; fi
    delete_setup_rule
    rm -f "$SETUP_NFT"
    log "Setup is closed"
}

expire_setup() {
    [ -e "$SETUP_NFT" ] || return 0
    if [ $(($(date +%s) - $(stat -c %Y "$SETUP_NFT"))) -ge "$SETUP_SECONDS" ]; then close_setup; fi
}

NGINX_NFT=/etc/nftables.d/squirrel.nft
NGINX_RULE="nginx to squirrel-web (D33)"
PROXY_STATE=/var/lib/squirrel/proxy-state.json
PROXY_PENDING=/var/lib/squirrel/proxy-pending
PROXY_SECONDS=600
PROXY_LOCK=/run/squirrel-proxy.lock

private_ipv4() {
    local octet='(25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])' first second
    [[ "$1" =~ ^$octet\.$octet\.$octet\.$octet$ ]] || return 1
    first="${BASH_REMATCH[1]}" second="${BASH_REMATCH[2]}"
    [ "$first" = 10 ] || { [ "$first" = 172 ] && [ "$second" -ge 16 ] && [ "$second" -le 31 ]; } || { [ "$first" = 192 ] && [ "$second" = 168 ]; }
}

stored_proxy_address() {
    su -s /bin/sh squirrel -c "cd '$ROOT/current/app' && exec dotnet Squirrel.Api.Web.dll proxy-address"
}

apply_proxy() {
    local address="$1" port="$2" line=""
    cp -p "$ENV_FILE" "$ENV_FILE.proxy"
    {
        grep -vE '^(SQUIRREL_NGINX_IP|ReverseProxy__KnownProxies__0)=' "$ENV_FILE" || true
        if [ -n "$address" ]; then printf "SQUIRREL_NGINX_IP='%s'\nReverseProxy__KnownProxies__0='%s'\n" "$address" "$address"; fi
    } > "$ENV_FILE.proxy"
    mv -f "$ENV_FILE.proxy" "$ENV_FILE"
    if [ -n "$address" ]; then line="ip saddr $address tcp dport $port accept comment \"$NGINX_RULE\""; fi
    awk -v rule="$line" -v comment="$NGINX_RULE" 'index($0, comment) { next } { print } /chain input \{/ && rule != "" { print "\t\t" rule }' \
        "$NGINX_NFT" > "$NGINX_NFT.new"
    chmod 0644 "$NGINX_NFT.new"
    mv -f "$NGINX_NFT.new" "$NGINX_NFT"
    delete_rules "$NGINX_RULE"
    if [ -n "$address" ]; then
        nft add rule inet filter input ip saddr "$address" tcp dport "$port" accept comment "\"$NGINX_RULE\"" || die "cannot change the firewall"
    fi
    systemctl restart squirrel-web
}

write_proxy_state() {
    jq -n --arg state "$1" --arg address "$2" --arg previous "$3" --arg until "$4" --arg opened "$5" \
        '{state: $state, address: $address, previous: $previous, until: $until, opened: $opened}' > "$PROXY_STATE.new"
    chmod 0644 "$PROXY_STATE.new"
    mv -f "$PROXY_STATE.new" "$PROXY_STATE"
}

proxy_state() { jq -r ".$1" "$PROXY_STATE"; }

end_trial() {
    local opened
    opened="$(proxy_state opened)"
    if [ -n "$opened" ] && [ "$opened" = "$(stat -c %Y "$SETUP_NFT" 2>/dev/null)" ]; then close_setup; fi
    write_proxy_state "$1" "$(proxy_state address)" "$(proxy_state previous)" "$(proxy_state until)" ""
    rm -f "$PROXY_PENDING"
}

cmd_proxy() {
    local address port previous opened="" until subnet
    load_env
    port="${SQUIRREL_PORT:-8080}"
    address="$(stored_proxy_address)" || die "no nginx address is saved: nothing changed"
    private_ipv4 "$address" || die "the nginx address must be one private IPv4 address (10.x, 172.16-31.x or 192.168.x): nothing changed"
    [ "$address" != "$(own_address)" ] || die "the nginx address is the address of this server: nothing changed"
    previous="${SQUIRREL_NGINX_IP:-}"
    if [ "$1" = set ]; then
        rm -f "$PROXY_PENDING" "$PROXY_STATE"
        if [ "$address" != "$previous" ]; then apply_proxy "$address" "$port"; fi
        log "The nginx address is $address"
        return 0
    fi
    [ "$address" != "$previous" ] || return 0
    if [ -e "$PROXY_PENDING" ]; then previous="$(proxy_state previous)" opened="$(proxy_state opened)"; fi
    if [ ! -e "$SETUP_NFT" ]; then
        subnet="$(setup_subnet)"
        [ -n "$subnet" ] || die "eth0 has no IPv4 address"
        open_setup "$subnet" "$port"
        opened="$(stat -c %Y "$SETUP_NFT")"
    fi
    until="$(date -u -d "+$PROXY_SECONDS seconds" +%Y-%m-%dT%H:%M:%SZ)"
    write_proxy_state pending "$address" "$previous" "$until" "$opened"
    touch "$PROXY_PENDING"
    apply_proxy "$address" "$port"
    log "The nginx address $address is on trial until $until"
    if [ "$address" = "$previous" ]; then end_trial kept; fi
}

keep_proxy() {
    [ -e "$PROXY_PENDING" ] || return 0
    load_env
    [ "$(proxy_state address)" = "${SQUIRREL_NGINX_IP:-}" ] || return 0
    end_trial kept
    log "The nginx address is ${SQUIRREL_NGINX_IP:-}"
}

expire_proxy() {
    local previous
    [ -e "$PROXY_PENDING" ] || return 0
    [ "$(date +%s)" -ge "$(date -d "$(proxy_state until)" +%s)" ] || return 0
    load_env
    previous="$(proxy_state previous)"
    apply_proxy "$previous" "${SQUIRREL_PORT:-8080}"
    end_trial reverted
    log "No check passed through the new nginx address: it is ${previous:-not set} again"
}

with_proxy_lock() {
    exec 7> "$PROXY_LOCK"
    flock 7
    "$@"
}

# The web host's own command makes the key and stores its hash (D124). It runs as squirrel, with the env of load_env.
new_setup_key() {
    su -s /bin/sh squirrel -c "cd '$ROOT/current/app' && exec dotnet Squirrel.Api.Web.dll new-setup-key $*"
}

# True when a provider has a client id and a secret, in squirrel.env (load_env) or in the stored settings. Only the names of
# the stored settings are read: the values are encrypted.
has_login() {
    local stored
    stored="$(su -s /bin/sh postgres -c "psql -XtAq -v ON_ERROR_STOP=1 -d squirrel -c 'SELECT name FROM instance_settings'")" \
        || die "cannot read the stored settings"
    part() { [ -n "${!1:-}" ] || grep -qxF "$2" <<<"$stored"; }
    { part Auth__Microsoft__ClientId microsoft.clientId && part Auth__Microsoft__ClientSecret microsoft.clientSecret; } \
        || { part Auth__GitHub__ClientId github.clientId && part Auth__GitHub__ClientSecret github.clientSecret; }
}

# The key is printed with builtins only: never on a command line, never in a log (D124).
cmd_setup() {
    local subnet address port key answer rc=0
    case "$*" in "" | --if-no-admin | --reopen) ;; *) die "usage: squirrel-setup [--reopen]" ;; esac
    [ "$(id -u)" = 0 ] || die "run as root"
    load_env
    port="${SQUIRREL_PORT:-8080}"
    subnet="$(setup_subnet)"
    address="$(own_address)"
    if [ -z "$subnet" ] || [ -z "$address" ]; then die "eth0 has no IPv4 address"; fi
    key="$(new_setup_key)" || rc=$?
    # 3: an active admin exists. This is the way back in when no admin can sign in (D127).
    if [ "$rc" = 3 ]; then
        if [ "${1:-}" = --if-no-admin ]; then
            # Without a login no admin can sign in, for example one that SQUIRREL_ALLOWED_USERS made, and without an nginx
            # address nobody gets in: open setup.
            if [ -n "${SQUIRREL_NGINX_IP:-}" ] && has_login; then return 0; fi
        elif [ "${1:-}" != --reopen ]; then
            read -r -p "This server has an admin. Open setup again? [y/N] " answer || answer=""
            [[ "$answer" =~ ^[Yy]$ ]] || die "setup stays closed"
        fi
        rc=0
        key="$(new_setup_key --reopen)" || rc=$?
    fi
    if [ "$rc" != 0 ] || [ -z "$key" ]; then die "cannot make a setup key"; fi
    open_setup "$subnet" "$port"
    # The key is in the fragment of the link: a browser never sends it in an address.
    printf '\nSetup is open. Open this link:\n\nhttp://%s:%s/setup#key=%s\n\nThe link works once, for 24 hours, from %s.\nTo type the key instead, open http://%s:%s/setup\n  Key:     %s\n' \
        "$address" "$port" "$key" "$subnet" "$address" "$port" "$key"
}

# The start time of this process, as /proc/<pid>/stat has it.
process_start() {
    local stat
    stat="$(cat "/proc/$$/stat")"
    # shellcheck disable=SC2086 # one field per word, after the command name
    set -- ${stat##*) }
    echo "${20}"
}

utc_time() { date -u +%Y-%m-%dT%H:%M:%SZ; }

# step <name>: the step of the update that runs now (capture contract v40, "The update shape"). Only cmd_update of a
# server with a release has STATE_FROM and tells the web host.
step() {
    STEP="$1"
    STEPS="${STEPS:-}$1 $(utc_time)"$'\n'
    if [ -n "${STATE_FROM:-}" ]; then write_state running "$STATE_FROM" "${STATE_TO:-}" ""; fi
}

# write_state <running|done|failed> <from> <to> <message>. The web host reads it: root writes, everybody reads, no secret.
# pid and start name this process, so the web host sees a running update that is gone. The steps come from step().
write_state() {
    local start
    start="$(process_start)"
    mkdir -p "$(dirname "$UPDATE_STATE")" \
        && jq -n --arg state "$1" --arg from "$2" --arg to "$3" --arg message "$4" --arg time "$(utc_time)" \
            --arg started "${STARTED_AT:-}" --arg steps "${STEPS:-}" --arg step "${STEP:-}" --arg bytes "${DL_BYTES:-}" --arg size "${DL_SIZE:-}" \
            --argjson pid "$$" --argjson start "$start" \
            'def text: if . == "" then null else .[:300] end;
             def number: if . == "" or $step != "download" then null else tonumber end;
             ($steps | split("\n") | map(select(. != "") | split(" ") | {step: .[0], at: .[1]})) as $all
             | {state: $state, from: ($from | text), to: ($to | text), time: $time, message: ($message | text), pid: $pid, start: $start,
                startedAt: ($started | text), step: ($step | text), stepAt: ([$all[] | select(.step == $step)][0].at), steps: $all,
                bytes: ($bytes | number), size: ($size | number)}' \
            > "$UPDATE_STATE.new" \
        && chmod 0644 "$UPDATE_STATE.new" \
        && mv -f "$UPDATE_STATE.new" "$UPDATE_STATE" \
        || echo "warning: the update state is not written" >&2
}

# start_unit <unit> <state file> <command>: runs squirrel.sh <command> in that unit and returns 0 when it wrote its state.
start_unit() {
    local before after
    before="$(cat "$2" 2>/dev/null || true)"
    systemd-run --quiet --collect --unit="$1" "$LIB_DIR/squirrel.sh" "$3" || return 1
    for _ in $(seq 100); do
        after="$(cat "$2" 2>/dev/null || true)"
        if [ "$after" != "$before" ]; then return 0; fi
        systemctl is-active --quiet "$1" || break
        sleep 0.1
    done
    # It may have written its state and ended between the two looks.
    [ "$(cat "$2" 2>/dev/null || true)" != "$before" ]
}

# The update restarts services, so it runs in a unit of its own. The request file stays until that unit has written its state:
# until then the web host shows the update as running.
start_app_update() {
    local before
    if systemctl is-active --quiet "$APP_UPDATE_UNIT"; then
        log "An update already runs: nothing started"
        return 0
    fi
    before="$(cat "$UPDATE_STATE" 2>/dev/null || true)"
    if start_unit "$APP_UPDATE_UNIT" "$UPDATE_STATE" update; then return 0; fi
    # Another update holds the lock: the state is its own.
    if [ "$(cat "$UPDATE_STATE" 2>/dev/null || true)" = "$before" ] && flock -n "$UPDATE_LOCK" true; then
        write_state failed "$(current_version)" "" "the update could not start: see journalctl -u $APP_UPDATE_UNIT"
        return 1
    fi
}

# write_transfer_state <export|import> <running|ready|done|failed> <message> [items] [users]: as write_state, for D882.
write_transfer_state() {
    local start file="$TRANSFER_STATE/$1-state.json"
    start="$(process_start)"
    mkdir -p "$TRANSFER_STATE" \
        && jq -n --arg state "$2" --arg message "$3" --arg time "$(date -u +%Y-%m-%dT%H:%M:%SZ)" --arg items "${4:-}" --arg users "${5:-}" \
            --argjson pid "$$" --argjson start "$start" \
            'def number: if . == "" then null else tonumber end;
             {state: $state, message: (if $message == "" then null else $message[:300] end), items: ($items | number),
              users: ($users | number), time: $time, pid: $pid, start: $start}' \
            > "$file.new" \
        && chmod 0644 "$file.new" \
        && mv -f "$file.new" "$file" \
        || echo "warning: the $1 state is not written" >&2
}

# The web host restarts during an import, so both actions run in a unit of their own, like the update.
start_app_transfer() {
    local kind="$1" unit="squirrel-app-$1" password="$TRANSFER/$1-password"
    # A unit that wrote its last state is about to end: a new request must not get lost on it.
    for _ in $(seq 100); do
        if ! systemctl is-active --quiet "$unit" || [ "$(jq -r .state "$TRANSFER_STATE/$kind-state.json" 2>/dev/null)" = running ]; then break; fi
        sleep 0.1
    done
    if systemctl is-active --quiet "$unit"; then
        rm -f -- "$password"
        log "An $kind already runs: nothing started"
        return 0
    fi
    if start_unit "$unit" "$TRANSFER_STATE/$kind-state.json" "app-$kind"; then return 0; fi
    rm -f -- "$password"
    write_transfer_state "$kind" failed "the $kind could not start: see journalctl -u $unit"
    return 1
}

# Takes the password that the web host left. Its folder belongs to the web host: a link there is not followed.
take_password() {
    local file="$TRANSFER/$1-password"
    TRANSFER_PASSWORD="$(timeout 10 dd if="$file" iflag=nofollow,nonblock bs=8192 count=1 status=none 2>/dev/null)" || TRANSFER_PASSWORD=""
    rm -f -- "$file"
}

first_error() { { sed -n 's/^error: //p' <<< "$1" || true; } | head -n 1; }

# The export is made where only root writes and then moved: a move replaces a link of the web host and never follows it.
cmd_app_export() {
    local work="$TRANSFER_WORK/export" output rc=0
    take_password export
    write_transfer_state export running ""
    rm -rf "$work"
    trap 'rm -rf "$TRANSFER_WORK/export"' EXIT
    trap 'exit 1' HUP INT TERM
    (umask 077; mkdir -p "$work")
    output="$(printf '%s\n' "$TRANSFER_PASSWORD" | bash "${BASH_SOURCE[0]}" export "$work/export.squirrel" 2>&1)" || rc=$?
    printf '%s\n' "$output"
    if [ "$rc" = 0 ] && ! { chown squirrel:squirrel "$work/export.squirrel" && mv -fT "$work/export.squirrel" "$TRANSFER/export.squirrel"; }; then
        rc=1
    fi
    # Before the last state: who sees that state may ask for the next export at once.
    rm -rf "$work"
    if [ "$rc" = 0 ]; then
        write_transfer_state export ready ""
    else
        write_transfer_state export failed "$(first_error "$output")"
    fi
    return "$rc"
}

# A failed import keeps the upload, so the owner can try again. The setup port stays open until the browser read the result.
cmd_app_import() {
    local file="$TRANSFER/import.squirrel" output rc=0 numbers items="" users=""
    take_password import
    write_transfer_state import running ""
    trap 'exit 1' HUP INT TERM
    if [ ! -f "$file" ] || [ -L "$file" ]; then
        write_transfer_state import failed "the uploaded file is gone: upload it again"
        return 1
    fi
    output="$(printf '%s\n' "$TRANSFER_PASSWORD" | SQUIRREL_KEEP_SETUP=1 bash "${BASH_SOURCE[0]}" import "$file" 2>&1)" || rc=$?
    printf '%s\n' "$output"
    if [ "$rc" != 0 ]; then
        write_transfer_state import failed "$(first_error "$output")"
        return "$rc"
    fi
    rm -f -- "$file"
    if numbers="$(server_numbers)"; then read -r items _ users _ <<< "$numbers"; fi
    write_transfer_state import "done" "" "$items" "$users"
}

# D121: the web host has no root. An empty file of a fixed name asks for one fixed action. This runs as root in a folder that
# the web host writes: it never reads a file, never follows a link and passes nothing from the folder to an action.
cmd_requests() {
    local file name failed=0
    remove_stale_export
    shopt -s nullglob dotglob
    for file in "$REQUESTS"/*; do
        name="${file##*/}"
        case "$name" in
            update)
                if [ -f "$file" ] && [ ! -L "$file" ]; then
                    log "Request $name"
                    start_app_update || failed=1
                    rm -f -- "$file"
                    continue
                fi ;;
            export | import)
                if [ -f "$file" ] && [ ! -L "$file" ]; then
                    log "Request $name"
                    start_app_transfer "$name" || failed=1
                    rm -f -- "$file"
                    continue
                fi ;;
            whisper-model | close-setup | set-proxy | try-proxy | keep-proxy)
                if [ -f "$file" ] && [ ! -L "$file" ]; then
                    rm -f -- "$file"
                    log "Request $name"
                    # A process of its own, so a failed action stops at its error and the other requests still run.
                    bash "${BASH_SOURCE[0]}" "$name" || failed=1
                    continue
                fi ;;
        esac
        printf 'warning: request %q deleted, no action\n' "$name" >&2
        rm -rf -- "$file"
    done
    return "$failed"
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
    # shellcheck disable=SC2086 # one service name per word
    systemctl restart $SERVICES >/dev/null
}

# Stop web and worker first, then restart postgresql. The caller starts them after it.
restart_postgresql_alone() {
    # shellcheck disable=SC2086 # one service name per word
    systemctl stop $SERVICES >/dev/null
    systemctl restart postgresql
}

now_utc() { date -u +%Y-%m-%dT%H:%M:%S; }

# 200 from /health on loopback (the detailed answer, SEC-6) with a worker heartbeat in a later second than $1, the UTC time (%Y-%m-%dT%H:%M:%S)
# taken before the restart. The old worker's last beat is at most 30 s old, so "worker":"healthy" alone proves nothing.
# shortcut: compares whole seconds as text (fixed-width ISO times sort in time order); upgrade if the /health time format changes.
wait_healthy() {
    local since="$1" beat
    # "|| true": curl fails while the web host starts, and `squirrel.sh wait-healthy` runs under set -e (no || around it).
    for _ in $(seq 1 45); do
        beat="$(curl -fs "http://127.0.0.1:${SQUIRREL_PORT:-8080}/health" 2>/dev/null | sed -n 's/.*"worker":{"lastBeatAt":"\([^"]*\)".*/\1/p' || true)"
        if [ -n "$beat" ] && [ "${beat%%.*}" \> "$since" ]; then return 0; fi
        sleep 2
    done
    curl -sS "http://127.0.0.1:${SQUIRREL_PORT:-8080}/health" >&2 || true
    echo >&2
    return 1
}

# Waits up to $1 seconds until no job runs (0 = check once). A job runs while its lease is live: the lease columns of
# PostgresProcessingQueue. Waiting, poisoned and expired-lease jobs do not count: they survive an update.
# The age is the time since the job was queued (the table has no claim time).
# Returns 0 quiet, 1 still busy, 2 the check failed (so no die here: it exits 1).
cmd_wait_quiet() {
    local seconds="${1:-}" deadline running
    case "$seconds" in "" | *[!0-9]*) echo "usage: squirrel.sh wait-quiet <seconds>" >&2; return 2 ;; esac
    deadline=$((SECONDS + 10#$seconds))
    while :; do
        if ! running="$(su -s /bin/sh postgres -c "psql -XtAq -v ON_ERROR_STOP=1 -d squirrel" <<'SQL'
SELECT 'running: ' || coalesce(kind, 'pipeline') || ' job, queued ' || floor(extract(epoch FROM now() - enqueued_at))::bigint || ' s ago'
FROM queue_jobs WHERE lease_token IS NOT NULL AND visible_at > now() AND poisoned_at IS NULL ORDER BY enqueued_at, id;
SQL
        )"; then
            echo "error: cannot read the job queue" >&2
            return 2
        fi
        if [ -z "$running" ]; then return 0; fi
        if [ "$SECONDS" -ge "$deadline" ]; then
            printf '%s\n' "$running"
            return 1
        fi
        sleep 1
    done
}

# The migration bundle runs as the database owner role (INST-2). Its connection string is in a root-only file.
# migrate <release> [<database>]
migrate() {
    local release="$1" database="${2:-squirrel}" connection
    [ -r "$MIGRATE_ENV" ] || die "$MIGRATE_ENV is missing. Run squirrel-install.sh first."
    connection="$(sed -n "s/^Postgres__ConnectionString_Owner='\(.*\)'$/\1/p" "$MIGRATE_ENV")"
    [ -n "$connection" ] || die "$MIGRATE_ENV has no Postgres__ConnectionString_Owner"
    connection="${connection/Database=squirrel;/Database=$database;}"
    # In the environment, not argv: any user can read /proc/<pid>/cmdline. The design-time factory reads this variable.
    Postgres__ConnectionString="$connection" "$ROOT/releases/$release/efbundle"
}

squirrel_as_postgres() { su -s /bin/sh postgres -c "psql -q -v ON_ERROR_STOP=1 -d squirrel"; }

# The services' role squirrel_app gets data access only: no DDL, and the migration history is read-only (INST-2).
# Runs after every migration, so new tables are covered. Without arguments as postgres on "squirrel", else with the given psql.
grant_app_role() {
    "${@:-squirrel_as_postgres}" <<'SQL'
GRANT USAGE ON SCHEMA public TO squirrel_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO squirrel_app;
GRANT USAGE, SELECT, UPDATE ON ALL SEQUENCES IN SCHEMA public TO squirrel_app;
REVOKE INSERT, UPDATE, DELETE ON "__EFMigrationsHistory" FROM squirrel_app;
SQL
}

# Row counts of every table in the public schema of database $1, one "table:count" line each.
table_counts() {
    su -s /bin/sh postgres -c "psql -q -v ON_ERROR_STOP=1 -tA -d '$1'" <<'SQL'
SELECT table_name || ':' || (xpath('/row/c/text()', query_to_xml(format('SELECT count(*) AS c FROM public.%I', table_name), false, true, '')))[1]::text
FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE' ORDER BY 1;
SQL
}

# Dump the SQL_ASCII database, restore it into a new UTF8 one and compare the row counts. Runs in "if", so errors return.
convert_database() {
    local dump="$BACKUP_DIR/squirrel-sqlascii.dump"
    su -s /bin/sh postgres -c "dropdb --if-exists squirrel_utf8" || return 1
    su -s /bin/sh postgres -c "pg_dump --format=custom --file='$dump' squirrel" || return 1
    su -s /bin/sh postgres -c "createdb -O squirrel -E UTF8 -T template0 --locale=C.UTF-8 squirrel_utf8" || return 1
    # The dump is SQL_ASCII text, so the server skips the UTF-8 check on restore: check the bytes here.
    su -s /bin/sh postgres -c "pg_restore -f - '$dump' | iconv -f UTF-8 -t UTF-8 >/dev/null" || { echo "error: the data holds bytes that are not valid UTF-8" >&2; return 1; }
    su -s /bin/sh postgres -c "pg_restore --exit-on-error --no-owner --role=squirrel -d squirrel_utf8 '$dump'" || return 1
    [ "$(table_counts squirrel)" = "$(table_counts squirrel_utf8)" ] || { echo "error: the row counts differ" >&2; return 1; }
}

# #429: a database that was created as SQL_ASCII (guests before this change) is converted once to UTF8 (C.UTF-8).
# The old database stays as squirrel_sqlascii_<date>; a later release may drop it (expand/contract).
# On a failure the old database keeps its name, the services start and the update stops.
ensure_utf8_database() {
    local encoding old
    encoding="$(su -s /bin/sh postgres -c "psql -tA -c \"SELECT pg_encoding_to_char(encoding) FROM pg_database WHERE datname = 'squirrel'\"")"
    if [ -z "$encoding" ] || [ "$encoding" = UTF8 ]; then return 0; fi
    old="squirrel_sqlascii_$(date +%Y%m%d-%H%M%S)"
    log "Converting the database from $encoding to UTF8 (the old one stays as $old)"
    # shellcheck disable=SC2086 # one service name per word
    systemctl stop $SERVICES >/dev/null
    if cmd_backup && convert_database \
        && su -s /bin/sh postgres -c "psql -q -v ON_ERROR_STOP=1 -d postgres -c 'ALTER DATABASE squirrel RENAME TO \"$old\"' -c 'ALTER DATABASE squirrel_utf8 RENAME TO squirrel' -c 'REVOKE ALL ON DATABASE squirrel FROM PUBLIC' -c 'GRANT CONNECT ON DATABASE squirrel TO squirrel_app'"; then
        rm -f "$BACKUP_DIR/squirrel-sqlascii.dump"
        # shellcheck disable=SC2086
        systemctl start $SERVICES >/dev/null || true
        return 0
    fi
    # A half-done rename (the first ALTER worked, the second did not) goes back; otherwise this fails harmlessly.
    su -s /bin/sh postgres -c "psql -q -d postgres -c 'ALTER DATABASE \"$old\" RENAME TO squirrel'" 2>/dev/null || true
    su -s /bin/sh postgres -c "dropdb --if-exists squirrel_utf8" || true
    rm -f "$BACKUP_DIR/squirrel-sqlascii.dump"
    # shellcheck disable=SC2086
    systemctl start $SERVICES >/dev/null || true
    die "the conversion of the database to UTF8 failed. The old database is still 'squirrel'. Fix the cause (bytes that are not UTF-8?) and run squirrel-update again."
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
    release_options "$@"
    [ -n "$OPT_FROM" ] || [ -n "$OPT_TAG" ] || die "usage: squirrel.sh fetch (--version <tag> | --from <tarball>) --to <folder>"
    [ -n "$OPT_FROM" ] || [ -d "$OPT_TO" ] || die "--to <folder> is required with --version"
    if [ -z "$OPT_FROM" ]; then need_tools; fi
    get_release "$OPT_TO" "$OPT_FROM" "$OPT_TAG" "$OPT_SKIP"
    log "Release $RELEASE_VERSION passed the checks"
}

# Sends the output to the terminal and to the log. tee ignores a closed terminal and goes on writing the log.
start_update_log() {
    mkdir -p "$(dirname "$UPDATE_LOG")"
    LOG_FROM="$(stat -c %s "$UPDATE_LOG" 2>/dev/null || echo 0)"
    exec 7>&1
    exec > >(trap '' HUP INT; exec tee --output-error=warn -a "$UPDATE_LOG" 2>/dev/null) 2>&1
    LOG_PID=$!
}

# The EXIT trap of cmd_update. It waits for tee, so the output is complete when the command returns.
# A signal such as SIGTERM also runs it, with the status 0 of the last command: only UPDATE_DONE says that the update is done.
end_update() {
    # systemctl stop signals each new process of the unit too: the commands that write the state inherit the ignore.
    trap '' HUP INT TERM
    if [ -n "$STATE_FROM" ]; then
        if [ -n "$UPDATE_DONE" ]; then
            write_state "done" "$STATE_FROM" "$STATE_TO" ""
        else
            write_state failed "$STATE_FROM" "$STATE_TO" "${DIE_MESSAGE:-the update failed: see $UPDATE_LOG}"
        fi
    fi
    [ -z "${DOWNLOAD_PID:-}" ] || kill "$DOWNLOAD_PID" 2>/dev/null || true
    rm -rf "${WORK:-}"
    rm -f "${BACKUP_TMP:-}"
    [ -z "$TTY_STATE" ] || { stty "$TTY_STATE" < /dev/tty; } 2>/dev/null || true
    exec >&7 2>&7
    wait "$LOG_PID" || true
    if [ -n "$UPDATE_DONE" ] && [ -z "${SQUIRREL_NO_VERDICT:-}" ]; then
        { echo; cmd_verdict Updated "$UPDATE_LOG" "$LOG_FROM"; } | tee -a "$UPDATE_LOG" || true
    fi
}

notice() {
    case "$1" in
        "warning: yt-dlp is not installed yet"*)
            if [ "$2" = 0 ]; then echo "yt-dlp is missing, so videos wait. Nothing to do: the nightly job retries."; fi ;;
        "warning: yt-dlp is not refreshed"*)
            if [ "$2" = 0 ]; then echo "yt-dlp was not refreshed, the installed version stays. Nothing to do: the nightly job retries."; fi ;;
        *squirrel-ytdlp-update:\ No\ such\ file*) if [ "$2" = 0 ]; then echo "$1"; fi ;;
        "warning: no Chrome for Testing build for "*) echo "No browser fallback: there is no Chrome for this processor. Nothing to do." ;;
        "warning: no Claude Code token"*) echo "No Claude Code token, so summaries wait: set it in Squirrel under Settings." ;;
        "warning: --skip-provenance:"*) echo "Provenance not checked (--skip-provenance). Nothing to do if that was meant." ;;
        "WARNING: You have not turned on protection against thin pools"* | "WARNING: Sum of all thin volume sizes"* | "WARNING: Set activation/thin_pool_autoextend_"*)
            echo "Proxmox thin pool can run full: check the host storage (not Squirrel)." ;;
        "WARN: Systemd "*nesting* | "perl: warning:"* | *"Failed executing DbCommand"*) ;;
        "E: Could not get lock "* | "E: Unable to lock "* | "E: Unable to acquire the dpkg "*) ;;
        "error: download of SHA2-256SUMS"* | "error: download of yt-dlp_linux"*) ;;
        "warning: "* | "error: "* | WARN:* | "WARN "* | WARNING:* | "WARNING "* | "Warning: "* | "Error: "* | "W: "* | "E: "* | "Failed "* | *": line "[0-9]*": "*) echo "$1" ;;
    esac
}

cmd_verdict() {
    local word="$1" log="$2" from="$3" extra="${4:-}" clean line text ytdlp=0 count
    local -a list=()
    local -A shown=()
    clean="$(tail -c "+$((from + 1))" "$log" | sed -e 's/\x1b\[[0-9;]*[A-Za-z]//g' -e 's/\r$//')"
    if grep -qE '^yt-dlp [^ ]+ (is current|-> [^ ]+)$' <<< "$clean"; then ytdlp=1; fi
    if [ -n "$extra" ]; then list+=("$extra"); fi
    while read -r line; do
        text="$(notice "$line" "$ytdlp")"
        if [ -z "$text" ] || [ -n "${shown[$text]:-}" ]; then continue; fi
        shown[$text]=1
        list+=("$text")
    done <<< "$clean"
    count=${#list[@]}
    if [ "$count" = 0 ]; then
        echo "Everything went well."
    else
        if [ "$count" = 1 ]; then echo "$word. 1 thing to know:"; else echo "$word. $count things to know:"; fi
        printf -- '- %s\n' "${list[@]}"
    fi
    echo "Log: $log"
}

# require_quiet <seconds>: stops the update when a job still runs after that time, or when the check fails.
require_quiet() {
    local rc=0
    cmd_wait_quiet "$1" || rc=$?
    case "$rc" in
        0) ;;
        1) die "a job still runs (named above): nothing changed. Run update again later" ;;
        *) die "cannot check for running jobs: nothing changed" ;;
    esac
}

cmd_update() {
    local tag="" new old backup=""
    release_options "$@"
    [ -z "$OPT_TO" ] || die "update has no --to option"
    [ "$(id -u)" = 0 ] || die "only root can update Squirrel: run it as root"
    exec 8> "$UPDATE_LOCK"
    flock -n 8 || die "another update is running: nothing changed"
    # PIPE: a write that nobody reads fails instead of killing the script.
    trap '' PIPE
    trap 'echo "error: the terminal closed: nothing changed" >&2; exit 1' HUP
    start_update_log
    WORK="" BACKUP_TMP="" TTY_STATE="" STATE_FROM="" STATE_TO="" DIE_MESSAGE="" UPDATE_DONE=""
    STARTED_AT="$(utc_time)" STEP="" STEPS="" DL_BYTES="" DL_SIZE="" DOWNLOAD_PID=""
    trap end_update EXIT
    load_env
    old="$(current_version)"
    # A first install has no release and no web host to tell.
    STATE_FROM="$old"
    if [ -n "$old" ]; then write_state running "$old" "" ""; fi
    WORK="$(mktemp -d)"
    if [ -z "$OPT_FROM" ]; then
        step download
        need_tools
        tag="$OPT_TAG"
        if [ -z "$tag" ]; then find_latest_tag "$WORK"; tag="$LATEST_TAG"; fi
        STATE_TO="${tag#v}"
        if [ -n "$old" ]; then write_state running "$old" "$STATE_TO" ""; fi
        echo "release: ${old:-none} -> ${tag#v}"
        if [ "${tag#v}" = "$old" ]; then
            log "Squirrel $old is already the current release ($tag)"
            UPDATE_DONE=1
            return 0
        fi
    fi
    get_release "$WORK" "$OPT_FROM" "$tag" "$OPT_SKIP"

    mkdir "$WORK/release"
    tar -xzf "$TARBALL" -C "$WORK/release"
    new="$(cat "$WORK/release/VERSION")"
    [ "$new" = "$RELEASE_VERSION" ] || die "VERSION changed during the update"
    if [ -n "$OPT_FROM" ]; then
        STATE_TO="$new"
        if [ -n "$old" ]; then write_state running "$old" "$new" ""; fi
        echo "release: ${old:-none} -> $new"
        if [ "$new" = "$old" ]; then
            log "Squirrel $new is already the current release"
            UPDATE_DONE=1
            return 0
        fi
    fi

    # The first install has no release, no tables and no data yet.
    if [ -n "$old" ]; then
        log "Waiting until no job runs (up to $QUIET_WAIT s)"
        step quiet
        require_quiet "$QUIET_WAIT"
        step backup
        cmd_backup || die "the backup failed: nothing changed"
        backup="$BACKUP_FILE"
        require_quiet 0
    fi
    # From here on the update goes to its end. The empty line stops it now when nobody reads the output.
    trap '' HUP
    printf '\n' >&7 2>/dev/null || die "nobody reads the output: nothing changed"
    # su catches SIGINT even when this script ignores it, so the terminal must not send it: no Ctrl-C until the end.
    if TTY_STATE="$( { stty -g < /dev/tty; } 2>/dev/null)"; then { stty -isig < /dev/tty; } 2>/dev/null || true; fi

    step install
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
    step database
    ensure_utf8_database
    log "Applying database migrations"
    if [ -z "$old" ]; then
        echo "    A first install: a \"Failed executing DbCommand\" about __EFMigrationsHistory below is expected. The database is new."
    fi
    migrate "$new"
    grant_app_role

    step restart
    switch_to "$new"
    restart_at="$(now_utc)"
    restart_services || echo "warning: a service did not restart" >&2
    step check
    if wait_healthy "$restart_at"; then
        if [ -n "$old" ]; then echo "$old" > "$ROOT/previous"; fi
        prune_releases
        log "Squirrel $new is running and healthy"
        if [ -n "$old" ]; then
            echo "backup:  $backup"
            echo "go back: /usr/local/bin/squirrel-rollback"
        fi
        UPDATE_DONE=1
        return 0
    fi
    if [ -n "$old" ]; then
        echo "error: release $new is not healthy, switching back to $old" >&2
        step back
        switch_to "$old"
        # The tools of the old release may not know the timer's action, so the port closes now.
        (close_setup) || echo "warning: the setup port is still open" >&2
        match_claude_env "$ROOT/releases/$old"
        # The new tools and init scripts stay installed: the old release installs its own again (CQ-12-23).
        bash "$ROOT/releases/$old/deploy/proxmox/install/squirrel.sh" tools "$ROOT/releases/$old" || echo "warning: the tools of release $old were not restored" >&2
        restart_at="$(now_utc)"
        restart_services || echo "warning: a service did not restart" >&2
        # Not "back": the app must not say that the old release runs well.
        wait_healthy "$restart_at" || { echo "error: release $old is not healthy either" >&2; STEP=check; }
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
    log "Squirrel $target is running and healthy (run /usr/local/bin/squirrel-rollback again to return to $old)"
}

cmd_status() {
    load_env
    echo "release:  $(current_version) (previous: $(cat "$ROOT/previous" 2>/dev/null || echo none))"
    echo "releases: $(ls -1 "$ROOT/releases" 2>/dev/null | tr '\n' ' ')"
    for service in $SERVICES postgresql; do echo "$service: $(systemctl is-active "$service" || true)"; done
    echo "health:   $(curl -sS "http://127.0.0.1:${SQUIRREL_PORT:-8080}/health" || echo unreachable)"
    echo "backup:   $(ls -1t "$BACKUP_DIR" 2>/dev/null | head -n 1)"
    echo "OAuth callbacks: https://${SQUIRREL_HOSTNAME:-<host>}/signin-oidc and https://${SQUIRREL_HOSTNAME:-<host>}/signin-github"
    open_items
}

open_items() {
    local items=""
    [ -x "$LIB_DIR/ytdlp/yt-dlp" ] || items+="open:     yt-dlp is not installed, so videos wait: the nightly job retries, or run squirrel-ytdlp-update"$'\n'
    if [ "$(uname -m)" = x86_64 ] && [ ! -x "$BROWSER_DIR/chrome" ]; then
        items+="open:     the browser is not installed: run bash $LIB_DIR/squirrel.sh browser"$'\n'
    fi
    if [ -e "$MODEL_DIR/ggml-small.bin.failed" ]; then
        items+="open:     the whisper model is missing ($(head -n 1 "$MODEL_DIR/ggml-small.bin.failed")): the nightly job retries"$'\n'
    fi
    printf '%s' "${items:-open:     nothing$'\n'}"
}

dump_in_unit() { PATH="/usr/local/bin:$PATH" runuser -s /bin/sh postgres -c "$1"; }

# Nightly pg_dump (D37). The dumps hold the cookie keys: mode 0600, folder 0700. Owner postgres (it can read all the
# data anyway), so the restore runs as postgres (deploy/proxmox/README.md) and the service users cannot read them.
# Sets BACKUP_FILE. Each step returns on its own: a caller with || or && turns set -e off.
cmd_backup() {
    local file database="${1:-squirrel}"
    # The parent folder must stay 0755, so postgres can reach its own folder.
    mkdir -p "$(dirname "$BACKUP_DIR")" "$BACKUP_DIR" || return 1
    chown postgres:postgres "$BACKUP_DIR" || return 1
    chmod 0700 "$BACKUP_DIR" || return 1
    file="${2:-$BACKUP_DIR/squirrel-$(date +%Y%m%d-%H%M%S).dump}"
    BACKUP_TMP="$file.tmp"
    if ! (umask 077; dump_in_unit "pg_dump --format=custom --file='$file.tmp' $database"); then
        rm -f "$file.tmp"
        return 1
    fi
    chmod 0600 "$file.tmp" || return 1
    mv "$file.tmp" "$file" || return 1
    ls -1t "$BACKUP_DIR"/squirrel-*.dump | tail -n +$((KEEP_BACKUPS + 1)) | xargs -r rm -f
    BACKUP_FILE="$file"
    log "Backup $file"
}

# Nightly OS update (D33, D54). apt restarts nothing that Squirrel needs, so restart the services here.
# Claude Code is a pinned binary (#375), so apt upgrade does not touch it.
cmd_os_upgrade() {
    local before after
    retry_whisper_model
    before="$(dpkg-query -W | md5sum)"
    ensure_runtime
    apt_get update
    apt_get upgrade
    after="$(dpkg-query -W | md5sum)"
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

EXPORT_TMP=/var/tmp
EXPORT_MIN_PASSWORD=12

file_value() { sed -n "s/^$2=//p" "$1" | tail -n 1 | sed "s/^'\(.*\)'\$/\1/;s/^\"\(.*\)\"\$/\1/"; }

export_values() {
    local name file value
    while read -r name file; do
        value="$(file_value "$file" "$name")"
        if [ -n "$value" ]; then printf "%s='%s'\n" "$name" "$value"; fi
    done <<EOF
SQUIRREL_HOSTNAME $ENV_FILE
Auth__Microsoft__ClientId $ENV_FILE
Auth__Microsoft__ClientSecret $ENV_FILE
Auth__Microsoft__Accounts $ENV_FILE
Auth__GitHub__ClientId $ENV_FILE
Auth__GitHub__ClientSecret $ENV_FILE
Auth__AllowedUsers $ENV_FILE
Auth__ExtensionOrigins $ENV_FILE
Knowledge__Owner $WORKER_ENV
CLAUDE_CODE_OAUTH_TOKEN $CLAUDE_ENV
Media__Enabled $WORKER_ENV
Media__Transcriber $WORKER_ENV
Media__AzureSpeech__Endpoint $WORKER_ENV
Media__AzureSpeech__Key $WORKER_ENV
EOF
    value="$(file_value "$WORKER_ENV" OneDrive__ClientId)"
    value="${value:-$(file_value "$ENV_FILE" OneDrive__ClientId)}"
    if [ -n "$value" ]; then printf "OneDrive__ClientId='%s'\n" "$value"; fi
}

# read_password [open]: "open" asks once, for a file that exists.
read_password() {
    local LC_ALL=C.UTF-8 again="" prompt="Password for the export (at least $EXPORT_MIN_PASSWORD characters): "
    if [ "${1:-}" = open ]; then prompt="Password of the export: "; fi
    if [ -t 0 ]; then
        IFS= read -r -s -p "$prompt" EXPORT_PASSWORD || die "no password"
        echo >&2
    else
        IFS= read -r EXPORT_PASSWORD || [ -n "$EXPORT_PASSWORD" ] || die "no password on standard input"
    fi
    if [ "${1:-}" = open ]; then return 0; fi
    [ "${#EXPORT_PASSWORD}" -ge "$EXPORT_MIN_PASSWORD" ] || die "the password must have at least $EXPORT_MIN_PASSWORD characters"
    if [ -t 0 ]; then
        IFS= read -r -s -p "The same password again: " again || die "no password"
        echo >&2
        [ "$again" = "$EXPORT_PASSWORD" ] || die "the two passwords differ"
    fi
}

dump_data() { pg_restore --data-only --table="$2" -f - "$1" | awk 'copy && $0 == "\\." { copy = 0 } copy { print } /^COPY / { copy = 1 }'; }

free_bytes() { df -PB1 "$1" | awk 'NR == 2 { print $4 }'; }

check_space() {
    local need="$1" dir="$2" folder
    if [ "$(stat -c %d "$EXPORT_TMP")" = "$(stat -c %d "$dir")" ]; then need=$((need * 2)); fi
    for folder in "$EXPORT_TMP" "$dir"; do
        [ "$(free_bytes "$folder")" -ge "$need" ] || die "not enough free disk space in $folder: $((need / 1048576 + 1)) MB needed"
    done
}

end_export() {
    trap '' HUP INT TERM
    if [ -n "$EXPORT_WORK" ]; then
        timeout 5 gpgconf --homedir "$EXPORT_WORK/gnupg" --kill all 2>/dev/null || true
        rm -rf "$EXPORT_WORK"
    fi
    rm -f "${EXPORT_PART:-}"
}

cmd_export() {
    local file dir parts size items topics users research migration version source
    case "${1:-}" in -*) die "usage: squirrel-export [<file>]" ;; esac
    [ $# -le 1 ] || die "usage: squirrel-export [<file>]"
    [ "$(id -u)" = 0 ] || die "only root can export Squirrel: run it as root"
    file="$(realpath -ms -- "${1:-/root/squirrel-$(date +%Y%m%d-%H%M%S).squirrel}")"
    dir="$(dirname "$file")"
    [ -d "$dir" ] || die "$dir is not a folder"
    if [ -e "$file" ] || [ -L "$file" ]; then die "$file exists: nothing is overwritten"; fi
    for source in "$ENV_FILE" "$WORKER_ENV" "$CLAUDE_ENV" "$SETTINGS_KEY"; do
        [ -r "$source" ] || die "$source is missing: the export would not be complete"
    done
    version="$(current_version)"
    size="$(su -s /bin/sh postgres -c "psql -XtAq -v ON_ERROR_STOP=1 -d squirrel -c \"SELECT pg_database_size('squirrel')\"")" \
        || die "cannot read the database: is PostgreSQL running? (systemctl status postgresql)"
    check_space "$size" "$dir"
    EXPORT_WORK="" EXPORT_PART=""
    trap end_export EXIT
    trap 'echo "error: interrupted: no export was made" >&2; exit 1' HUP INT TERM
    unset EXPORT_PASSWORD
    read_password
    umask 077
    EXPORT_WORK="$(mktemp -d "$EXPORT_TMP/squirrel-export.XXXXXX")"
    parts="$EXPORT_WORK/parts"
    mkdir "$parts" "$EXPORT_WORK/gnupg"

    log "Dumping the database"
    # The OneDrive connections stay behind: the new server asks for a new sign-in (docs/pipeline-contract.md "Vault sync").
    dump_in_unit "pg_dump --format=custom --exclude-table-data=public.onedrive_connections squirrel" > "$parts/database.dump" \
        || die "the database dump failed"
    cp "$SETTINGS_KEY" "$parts/settings.key"
    export_values > "$parts/files.env"
    items="$(dump_data "$parts/database.dump" captures | wc -l)"
    topics="$(dump_data "$parts/database.dump" topics | wc -l)"
    users="$(dump_data "$parts/database.dump" users | wc -l)"
    research="$(dump_data "$parts/database.dump" researches | wc -l)"
    migration="$(dump_data "$parts/database.dump" __EFMigrationsHistory | cut -f 1 | LC_ALL=C sort | tail -n 1)"
    jq -n --arg version "$version" --arg migration "$migration" --arg time "$(date -u +%Y-%m-%dT%H:%M:%SZ)" \
        --argjson items "$items" --argjson topics "$topics" --argjson users "$users" --argjson research "$research" \
        '{format: 1, version: $version, lastMigration: $migration, time: $time, items: $items, topics: $topics, users: $users, research: $research}' \
        > "$parts/manifest.json"

    log "Encrypting"
    EXPORT_PART="$(mktemp "$dir/.squirrel-export.XXXXXX")"
    tar -C "$parts" -cf - manifest.json database.dump settings.key files.env \
        | gpg --homedir "$EXPORT_WORK/gnupg" --batch --quiet --no-symkey-cache --pinentry-mode loopback --passphrase-fd 3 \
            --symmetric --cipher-algo AES256 --s2k-digest-algo SHA512 --compress-algo none 3< <(printf '%s\n' "$EXPORT_PASSWORD") > "$EXPORT_PART" \
        || die "cannot write the export: no file was made"
    ln "$EXPORT_PART" "$file" || die "cannot create $file: nothing is overwritten"

    cat <<EOF

Export:   $file ($(stat -c %s "$file" | numfmt --to=iec))
Squirrel: $version
Items:    $items
Topics:   $topics
Users:    $users
Research: $research

To copy it to the Proxmox host, run on the host:
pct pull <ctid> $(printf '%q %q' "$file" "$file")

The file holds secrets: all data, the settings key, the logins and the Claude token.
Keep the file and the password safe, and delete each copy after the move.
EOF
}

IMPORT_SAVE_DIR=/var/backups/squirrel-import
KEEP_IMPORT_SAVES=5
IMPORT_PARTS="database.dump files.env manifest.json settings.key"
# The names of files.env (D880), by the env file that holds them on this server.
IMPORT_WEB_NAMES="SQUIRREL_HOSTNAME|Auth__Microsoft__ClientId|Auth__Microsoft__ClientSecret|Auth__Microsoft__Accounts|Auth__GitHub__ClientId|Auth__GitHub__ClientSecret|Auth__AllowedUsers|Auth__ExtensionOrigins"
IMPORT_WORKER_NAMES="Knowledge__Owner|Media__Enabled|Media__Transcriber|Media__AzureSpeech__Endpoint|Media__AzureSpeech__Key"
IMPORT_CLAUDE_NAMES="CLAUDE_CODE_OAUTH_TOKEN"
# Goes to both env files. An export without it leaves the own id of this server.
IMPORT_SHARED_NAMES="OneDrive__ClientId"

postgres_sql() { su -s /bin/sh postgres -c "psql -XtAq -v ON_ERROR_STOP=1 -d ${2:-postgres}" <<< "$1"; }

# The owner role squirrel, never postgres: the database of an export can hold SQL. Needs OWNER_PASSWORD.
owner_psql() { PGPASSWORD="$OWNER_PASSWORD" psql -h 127.0.0.1 -U squirrel -X -q -t -A -v ON_ERROR_STOP=1 -d "$1"; }

# pg_dump puts a random token in its \restrict lines.
schema_of() { PGPASSWORD="$OWNER_PASSWORD" pg_dump -h 127.0.0.1 -U squirrel --schema-only "$1" | sed '/^\\\(un\)\{0,1\}restrict /d'; }

drop_database() { su -s /bin/sh postgres -c "PGOPTIONS='-c client_min_messages=warning' dropdb --if-exists --force $1"; }

create_database() {
    drop_database "$1"
    su -s /bin/sh postgres -c "createdb -O squirrel -E UTF8 -T template0 --locale=C.UTF-8 $1"
    postgres_sql "REVOKE ALL ON DATABASE $1 FROM PUBLIC; GRANT CONNECT ON DATABASE $1 TO squirrel_app"
}

# "items topics users research admins" of this server.
server_numbers() {
    postgres_sql "SELECT concat_ws(' ', (SELECT count(*) FROM captures), (SELECT count(*) FROM topics), (SELECT count(*) FROM users),
        (SELECT count(*) FROM researches), (SELECT count(*) FROM users WHERE role = 'admin'))" squirrel
}

# Decrypts <file> into <work>/parts. The tar is read by these four names only: tar writes no path of its own.
open_export() {
    local file="$1" work="$2" tar="$2/export.tar" name
    mkdir "$work/parts" "$work/gnupg"
    gpg --homedir "$work/gnupg" --batch --quiet --no-symkey-cache --pinentry-mode loopback --passphrase-fd 3 --decrypt "$file" \
        3< <(printf '%s\n' "$EXPORT_PASSWORD") > "$tar" 2>/dev/null \
        || die "cannot open $file: the password is wrong or the file is damaged. Nothing was changed"
    if [ "$(tar -tf "$tar" 2>/dev/null | LC_ALL=C sort | tr '\n' ' ')" != "$IMPORT_PARTS " ] \
        || [ "$(tar -tvf "$tar" 2>/dev/null | cut -c 1 | tr -d '\n')" != ---- ]; then
        die "$file is not a Squirrel export: it must hold the files $IMPORT_PARTS and nothing else. Nothing was changed"
    fi
    for name in $IMPORT_PARTS; do
        tar -xOf "$tar" "$name" > "$work/parts/$name" || die "cannot read $name of $file. Nothing was changed"
    done
    rm -f "$tar"
}

# The version of this release is older than $1. A pre-release is older than its release.
is_newer_release() {
    local theirs="${1//-/\~}" ours="${2//-/\~}"
    [ "$theirs" != "$ours" ] && [ "$(printf '%s\n%s\n' "$theirs" "$ours" | sort -V | tail -n 1)" = "$theirs" ]
}

# Checks the manifest, the key and the values. Sets IMPORT_VERSION and IMPORT_NUMBERS ("items topics users research").
check_export() {
    local parts="$1" format migration ours line name value seen=" "
    format="$(jq -r '.format' "$parts/manifest.json" 2>/dev/null)" || die "the manifest of the export cannot be read. Nothing was changed"
    [ "$format" = 1 ] || die "the export has another format than this Squirrel reads (1). Run: update, then import again. Nothing was changed"
    jq -e '(.version | type == "string" and test("^[A-Za-z0-9._+-]+$")) and (.lastMigration | type == "string" and test("^[0-9]+_[A-Za-z0-9_]+$"))
        and ([.items, .topics, .users, .research] | all(type == "number" and . >= 0 and . == floor))' "$parts/manifest.json" >/dev/null 2>&1 \
        || die "the manifest of the export is not complete. Nothing was changed"
    IMPORT_VERSION="$(jq -r .version "$parts/manifest.json")"
    IMPORT_NUMBERS="$(jq -r '"\(.items) \(.topics) \(.users) \(.research)"' "$parts/manifest.json")"
    migration="$(jq -r .lastMigration "$parts/manifest.json")"
    ours="$(postgres_sql 'SELECT max(migration_id COLLATE "C") FROM "__EFMigrationsHistory"' squirrel)"
    if is_newer_release "$IMPORT_VERSION" "$(current_version)" || [[ "$migration" > "$ours" ]]; then
        die "the export is from a newer Squirrel ($IMPORT_VERSION, this server has $(current_version)): update this server first. Run: update. Nothing was changed"
    fi
    [ "$(stat -c %s "$parts/settings.key")" = 32 ] || die "the settings key of the export is not 32 bytes. Nothing was changed"
    # The values are data: the env files are sourced, so only what the installer accepts goes in.
    while IFS= read -r line || [ -n "$line" ]; do
        [[ "$line" =~ ^([A-Za-z_]+)=\'([^\'[:cntrl:]]*)\'$ ]] || die "files.env of the export has a line that is not NAME='value'. Nothing was changed"
        name="${BASH_REMATCH[1]}" value="${BASH_REMATCH[2]}"
        [[ "|$IMPORT_WEB_NAMES|$IMPORT_WORKER_NAMES|$IMPORT_CLAUDE_NAMES|$IMPORT_SHARED_NAMES|" == *"|$name|"* && "$seen" != *" $name "* ]] \
            || die "files.env of the export has an unknown or repeated name ($name). Nothing was changed"
        seen="$seen$name "
        case "$name" in
            SQUIRREL_HOSTNAME) [[ "$value" =~ ^[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?$ ]] || die "SQUIRREL_HOSTNAME of the export is not a host name. Nothing was changed" ;;
            OneDrive__ClientId) [[ "$value" =~ ^[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$ ]] || die "OneDrive__ClientId of the export is not a GUID. Nothing was changed" ;;
            Auth__Microsoft__Accounts) [[ "$value" =~ ^(all|personal)$ ]] || die "Auth__Microsoft__Accounts of the export must be all or personal. Nothing was changed" ;;
            Media__Enabled) [[ "$value" =~ ^(true|false)$ ]] || die "Media__Enabled of the export must be true or false. Nothing was changed" ;;
        esac
    done < "$parts/files.env"
}

show_numbers() {
    local version="$1" here_version="$2" items topics users research here_items here_topics here_users here_research
    read -r items topics users research <<< "$3"
    read -r here_items here_topics here_users here_research _ <<< "$4"
    echo
    printf '%-10s %-20s %s\n' "" "In the export" "On this server" \
        Squirrel "$version" "$here_version" Items "$items" "$here_items" Topics "$topics" "$here_topics" \
        Users "$users" "$here_users" Research "$research" "$here_research"
    echo
}

# import_migrate <release> <database> <log>: the output of the bundle only on a failure.
import_migrate() {
    if ! migrate "$1" "$2" > "$3" 2>&1; then
        tail -n 20 "$3" >&2
        die "the database migrations failed. Nothing was changed"
    fi
}

# Makes the new database next to the one in use, with the schema of a fresh install of this release.
prepare_database() {
    local parts="$1" work="$2" release numbers
    release="$(current_version)"
    log "Restoring into a new database (the old one stays in use)"
    create_database squirrel_import
    PGPASSWORD="$OWNER_PASSWORD" pg_restore -h 127.0.0.1 -U squirrel --no-owner --no-privileges --exit-on-error -d squirrel_import "$parts/database.dump" \
        || die "the database of the export cannot be restored. Nothing was changed"
    log "Applying database migrations"
    import_migrate "$release" squirrel_import "$work/migrate.log"
    grant_app_role owner_psql squirrel_import
    create_database squirrel_schema
    import_migrate "$release" squirrel_schema "$work/migrate.log"
    grant_app_role owner_psql squirrel_schema
    schema_of squirrel_schema > "$work/schema.expected"
    schema_of squirrel_import > "$work/schema.import"
    if ! diff "$work/schema.expected" "$work/schema.import" > "$work/schema.diff"; then
        head -n 20 "$work/schema.diff" >&2
        die "the database of the export differs from a fresh install of this release. Nothing was changed"
    fi
    drop_database squirrel_schema
    numbers="$(owner_psql squirrel_import <<< "SELECT concat_ws(' ', (SELECT count(*) FROM captures), (SELECT count(*) FROM topics),
        (SELECT count(*) FROM users), (SELECT count(*) FROM researches))")"
    [ "$numbers" = "$IMPORT_NUMBERS" ] \
        || die "the restored database holds other numbers ($numbers) than the manifest ($IMPORT_NUMBERS). Nothing was changed"
    # A job that ran on the old server starts again. Its workers and an open setup stay behind.
    owner_psql squirrel_import <<'SQL'
UPDATE queue_jobs SET lease_token = NULL, visible_at = now() WHERE lease_token IS NOT NULL AND poisoned_at IS NULL;
DELETE FROM worker_heartbeats;
UPDATE setup_state SET key_hash = NULL, key_expires_at = NULL, epoch = NULL, reopened = FALSE;
SQL
}

# stage_env <env file> <names> (stdin: the new lines): writes <env file>.import with the owner and mode of the file.
stage_env() {
    cp -p "$1" "$1.import"
    { grep -vE "^($2)=" "$1" || true; cat; } > "$1.import"
}

# Writes the line NAME='value' of <target> when files.env holds <name>.
take() { local value; value="$(file_value "$1" "$2")"; if [ -n "$value" ]; then printf "%s='%s'\n" "${3:-$2}" "$value"; fi; }

# The new env files and key, next to the live ones. The nginx address, the port, the passwords and the paths stay.
stage_files() {
    local parts="$1" values="$1/files.env" host name shared=""
    if [ -n "$(file_value "$values" OneDrive__ClientId)" ]; then shared="|$IMPORT_SHARED_NAMES"; fi
    host="$(file_value "$values" SQUIRREL_HOSTNAME)"
    {
        take "$values" SQUIRREL_HOSTNAME
        if [ -n "$host" ]; then echo "AllowedHosts='$host;localhost;127.0.0.1'"; else echo "AllowedHosts='*'"; fi
        for name in Microsoft__ClientId:MS_CLIENT_ID Microsoft__ClientSecret:MS_CLIENT_SECRET Microsoft__Accounts:MS_ACCOUNTS GitHub__ClientId:GH_CLIENT_ID \
            GitHub__ClientSecret:GH_CLIENT_SECRET AllowedUsers:ALLOWED_USERS ExtensionOrigins:EXTENSION_ORIGINS; do
            take "$values" "Auth__${name%:*}" "SQUIRREL_${name#*:}"
            take "$values" "Auth__${name%:*}"
        done
        take "$values" OneDrive__ClientId
    } | stage_env "$ENV_FILE" "$IMPORT_WEB_NAMES$shared|AllowedHosts|SQUIRREL_(MS_CLIENT_ID|MS_CLIENT_SECRET|MS_ACCOUNTS|GH_CLIENT_ID|GH_CLIENT_SECRET|ALLOWED_USERS|EXTENSION_ORIGINS)"
    {
        for name in ${IMPORT_WORKER_NAMES//|/ } OneDrive__ClientId; do take "$values" "$name"; done
        # As the installer: whisper needs its paths when media is on without Azure Speech.
        if [ "$(file_value "$values" Media__Enabled)" = true ] && [ -z "$(file_value "$values" Media__AzureSpeech__Key)" ]; then
            grep -q '^Media__WhisperPath=' "$WORKER_ENV" || echo "Media__WhisperPath='/opt/squirrel/current/whisper/whisper-cli'"
            grep -q '^Media__WhisperModelPath=' "$WORKER_ENV" || echo "Media__WhisperModelPath='$MODEL_DIR/ggml-small.bin'"
        fi
    } | stage_env "$WORKER_ENV" "$IMPORT_WORKER_NAMES$shared"
    take "$values" CLAUDE_CODE_OAUTH_TOKEN | stage_env "$CLAUDE_ENV" "$IMPORT_CLAUDE_NAMES"
    cp -p "$SETTINGS_KEY" "$SETTINGS_KEY.import"
    cat "$parts/settings.key" > "$SETTINGS_KEY.import"
}

end_sessions() {
    postgres_sql "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname IN ('squirrel', '$1') AND pid <> pg_backend_pid()" >/dev/null
}

rename_back() {
    local try
    for try in 1 2 3; do
        end_sessions "$IMPORT_OLD"
        ! postgres_sql "BEGIN; ALTER DATABASE squirrel RENAME TO squirrel_import; ALTER DATABASE $IMPORT_OLD RENAME TO squirrel; COMMIT;" || return 0
        [ "$try" = 3 ] || sleep 2
    done
    return 1
}

# The way back, after any failure from the moment the services stop.
revert_import() {
    local file since
    # su catches SIGINT even when this script ignores it: no Ctrl-C on the way back.
    { stty -isig < /dev/tty; } 2>/dev/null || true
    echo "error: the import failed: putting the old data and settings back" >&2
    # shellcheck disable=SC2086 # one service name per word
    systemctl stop $SERVICES >/dev/null
    if [ "$(postgres_sql "SELECT count(*) FROM pg_database WHERE datname = '$IMPORT_OLD'")" != 0 ]; then
        rename_back \
            || { echo "error: cannot rename the database back: the services are stopped. The old data is in the database $IMPORT_OLD, the old files are in $IMPORT_SAVED" >&2; return 1; }
    fi
    for file in "$ENV_FILE" "$WORKER_ENV" "$CLAUDE_ENV" "$SETTINGS_KEY"; do
        if ! cp -p "$IMPORT_SAVED/$(basename "$file")" "$file.import" || ! mv -f "$file.import" "$file"; then
            echo "error: cannot put $file back: copy it from $IMPORT_SAVED" >&2
            return 1
        fi
    done
    rm -f /run/squirrel-claude/token
    since="$(now_utc)"
    # shellcheck disable=SC2086
    systemctl reset-failed $SERVICES 2>/dev/null
    # shellcheck disable=SC2086
    systemctl start $SERVICES >/dev/null
    if wait_healthy "$since"; then
        echo "The old data and settings run again. Nothing was changed." >&2
    else
        echo "error: the old data and settings are back, but Squirrel is not healthy. Logs: /var/log/squirrel/web.log, /var/log/squirrel/worker.log" >&2
        return 1
    fi
}

end_import() {
    set +e
    trap '' HUP INT TERM PIPE
    if [ "$IMPORT_STATE" = swapping ]; then revert_import && rm -rf "$IMPORT_SAVED"; fi
    if [ "$IMPORT_STATE" = prepare ]; then rm -rf "$IMPORT_SAVED"; fi
    if [ -n "$IMPORT_STATE" ]; then
        drop_database squirrel_import
        drop_database squirrel_schema
    fi
    rm -f "${BACKUP_TMP:-}" "$ENV_FILE.import" "$WORKER_ENV.import" "$CLAUDE_ENV.import" "$SETTINGS_KEY.import"
    if [ -n "$EXPORT_WORK" ]; then
        timeout 5 gpgconf --homedir "$EXPORT_WORK/gnupg" --kill all 2>/dev/null
        rm -rf "$EXPORT_WORK"
    fi
    [ -z "$TTY_STATE" ] || { stty "$TTY_STATE" < /dev/tty; } 2>/dev/null
}

swap_in() {
    local since file
    log "Stopping the services and putting the export in place"
    IMPORT_STATE=swapping
    # shellcheck disable=SC2086 # one service name per word
    systemctl stop $SERVICES >/dev/null || die "a service did not stop"
    end_sessions squirrel_import
    postgres_sql "BEGIN; ALTER DATABASE squirrel RENAME TO $IMPORT_OLD; ALTER DATABASE squirrel_import RENAME TO squirrel; COMMIT;" \
        || die "cannot swap the databases"
    for file in "$ENV_FILE" "$WORKER_ENV" "$CLAUDE_ENV" "$SETTINGS_KEY"; do mv -f "$file.import" "$file"; done
    # D122: the token that the old data stored. The worker writes the new one.
    rm -f /run/squirrel-claude/token
    since="$(now_utc)"
    # shellcheck disable=SC2086
    systemctl reset-failed $SERVICES 2>/dev/null || true
    # shellcheck disable=SC2086
    systemctl start $SERVICES >/dev/null || die "a service did not start"
    wait_healthy "$since" || die "Squirrel is not healthy with the data of the export"
    IMPORT_STATE="done"
}

cmd_import() {
    local file="" replace=0 arg here items topics users research admins answer address numbers source
    for arg; do
        case "$arg" in
            --replace) replace=1 ;;
            -*) die "usage: squirrel-import [--replace] <file>" ;;
            *) [ -z "$file" ] || die "usage: squirrel-import [--replace] <file>"; file="$arg" ;;
        esac
    done
    [ -n "$file" ] || die "usage: squirrel-import [--replace] <file>"
    [ "$(id -u)" = 0 ] || die "only root can import into Squirrel: run it as root"
    [ -f "$file" ] || die "$file does not exist"
    for source in "$ENV_FILE" "$WORKER_ENV" "$CLAUDE_ENV" "$SETTINGS_KEY" "$MIGRATE_ENV"; do
        [ -r "$source" ] || die "$source is missing: install Squirrel on this server first"
    done
    exec 8> "$UPDATE_LOCK"
    flock -n 8 || die "an update or another import is running: nothing changed"
    load_env
    here="$(server_numbers)" || die "cannot read the database: is PostgreSQL running? (systemctl status postgresql)"
    OWNER_PASSWORD="$(sed -n "s/^Postgres__ConnectionString_Owner='.*Password=\([^;']*\).*/\1/p" "$MIGRATE_ENV")"
    [ -n "$OWNER_PASSWORD" ] || die "$MIGRATE_ENV has no owner password"
    EXPORT_WORK="" BACKUP_TMP="" IMPORT_STATE="" IMPORT_SAVED="" TTY_STATE=""
    TTY_STATE="$( { stty -g < /dev/tty; } 2>/dev/null)" || TTY_STATE=""
    trap end_import EXIT
    trap 'echo "error: interrupted" >&2; exit 1' HUP INT TERM
    trap '' PIPE
    unset EXPORT_PASSWORD
    read_password open
    umask 077
    EXPORT_WORK="$(mktemp -d "$EXPORT_TMP/squirrel-import.XXXXXX")"

    log "Opening the export"
    open_export "$file" "$EXPORT_WORK"
    check_export "$EXPORT_WORK/parts"
    show_numbers "$IMPORT_VERSION" "$(current_version)" "$IMPORT_NUMBERS" "$here"
    read -r items _ _ _ admins <<< "$here"
    if [ "$items" != 0 ] || [ "$admins" != 0 ]; then
        [ "$replace" = 1 ] || die "this server already has items or an admin. Nothing was changed. To replace them, run: squirrel-import --replace $(printf '%q' "$file")"
        answer=""
        if [ -t 0 ]; then
            read -r -p "Type replace to replace everything on this server with the export: " answer || answer=""
        else
            IFS= read -r answer || true
        fi
        [ "$answer" = replace ] || die "not confirmed: nothing was changed"
    fi

    cmd_backup || die "the backup failed: nothing changed"
    IMPORT_STATE=prepare
    mkdir -p "$IMPORT_SAVE_DIR"
    chmod 0700 "$IMPORT_SAVE_DIR"
    IMPORT_SAVED="$(mktemp -d "$IMPORT_SAVE_DIR/$(date +%Y%m%d-%H%M%S).XXXXXX")"
    cp -p "$SETTINGS_KEY" "$ENV_FILE" "$WORKER_ENV" "$CLAUDE_ENV" "$MIGRATE_ENV" "$IMPORT_SAVED/"

    IMPORT_OLD="squirrel_before_import_$(date +%Y%m%d_%H%M%S)"
    prepare_database "$EXPORT_WORK/parts" "$EXPORT_WORK"
    stage_files "$EXPORT_WORK/parts"
    swap_in
    trap '' HUP INT TERM

    # The import is done: nothing below may undo it.
    if cmd_backup "$IMPORT_OLD" "$BACKUP_FILE"; then
        drop_database "$IMPORT_OLD" || echo "warning: the old database $IMPORT_OLD is still there" >&2
    else
        echo "warning: cannot back up the old database: it is kept as $IMPORT_OLD" >&2
    fi
    find "$IMPORT_SAVE_DIR" -mindepth 1 -maxdepth 1 -type d | sort -r | tail -n +$((KEEP_IMPORT_SAVES + 1)) | xargs -r rm -rf
    numbers="$(server_numbers)" || numbers="$IMPORT_NUMBERS 0"
    read -r _ _ _ _ admins <<< "$numbers"
    if [ "$admins" != 0 ] && [ -z "${SQUIRREL_KEEP_SETUP:-}" ]; then (close_setup) || echo "warning: the setup port is still open" >&2; fi
    address="$(ip -4 -o addr show dev eth0 scope global | awk 'NR == 1 { sub(/\/.*/, "", $4); print $4 }')"
    read -r items topics users research _ <<< "$numbers"
    cat <<EOF

Import done: Squirrel $(current_version) is healthy with the data of the export.
Items:    $items
Topics:   $topics
Users:    $users
Research: $research
Before:   $BACKUP_FILE
          $IMPORT_SAVED

Left to do:
1. Stop the old server, so that only one server runs the jobs.
2. Point nginx to http://${address:-<address>}:${SQUIRREL_PORT:-8080}
3. Only when the public address changes: set it in the settings of Squirrel, and change the callback address of the login.
4. Delete each copy of the export file.
EOF
    if [ "$admins" = 0 ]; then echo "The export has no admin. To make one, run: /usr/local/bin/squirrel-setup"; fi
}

cmd_try() {
    local rc=0 json="" resume="" had_resume="" cases="" step="" args=()
    [ "$(id -u)" = 0 ] || die "only root can run squirrel-try"
    [ -r "$WORKER_ENV" ] || die "$WORKER_ENV is missing. Run squirrel-install.sh first."
    TRY_DIR="$(mktemp -d "${SQUIRREL_TRY_TMP:-/run}/squirrel-try.XXXXXX")"
    trap 'rm -rf "$TRY_DIR"' EXIT
    while [ $# -gt 0 ]; do
        case "$1" in
            --prompt)
                [ -f "${2:-}" ] || die "there is no prompt file ${2:-}"
                cp -- "$2" "$TRY_DIR/"
                args+=("$1" "$TRY_DIR/$(basename -- "$2")")
                shift 2
                ;;
            --json)
                json="$(realpath -ms -- "${2:?--json needs a file}")"
                if [ -d "$json" ]; then die "--json needs a file, $2 is a folder"; fi
                if [ ! -d "$(dirname -- "$json")" ] || [ ! -w "$(dirname -- "$json")" ]; then die "cannot write $2: the folder $(dirname -- "$json") is missing or not writable"; fi
                args+=("$1" "$TRY_DIR/result.json")
                shift 2
                ;;
            --resume)
                resume="$(realpath -ms -- "${2:?--resume needs a file}")"
                if [ -d "$resume" ]; then die "--resume needs a file, $2 is a folder"; fi
                if [ ! -d "$(dirname -- "$resume")" ] || [ ! -w "$(dirname -- "$resume")" ]; then die "cannot write $2: the folder $(dirname -- "$resume") is missing or not writable"; fi
                if [ -f "$resume" ]; then cp -- "$resume" "$TRY_DIR/resume.json"; had_resume=1; fi
                args+=("$1" "$TRY_DIR/resume.json")
                shift 2
                ;;
            --cases) cases=1; args+=("$1"); shift ;;
            --item | --items | --runs | --against | --owner) args+=("${@:1:2}"); shift; [ $# = 0 ] || shift ;;
            --yes | --no-wait | --fetch) args+=("$1"); shift ;;
            -*) die "'$1' is not known. squirrel-try without arguments shows the usage." ;;
            *) step="$1"; args+=("$1"); shift ;;
        esac
    done
    if [ -n "$cases" ]; then
        [ -z "$step" ] || die "'$step' is not known: --cases takes no step."
        export SQUIRREL_CASES_DIR="${SQUIRREL_CASES_DIR:-/var/lib/squirrel/cases}"
        mkdir -p "$SQUIRREL_CASES_DIR"
        chmod 0700 "$SQUIRREL_CASES_DIR"
        chown -R squirrel-worker:squirrel-worker "$SQUIRREL_CASES_DIR"
    fi
    chown -R squirrel-worker:squirrel-worker "$TRY_DIR"
    (
        set -a
        # shellcheck source=/dev/null
        . "$WORKER_ENV"
        set +a
        cd "$ROOT/current/worker" && runuser -u squirrel-worker -- dotnet Squirrel.Worker.dll try "${args[@]}"
    ) || rc=$?
    if [ -n "$json" ] && [ -f "$TRY_DIR/result.json" ]; then install -m 0600 -- "$TRY_DIR/result.json" "$json"; fi
    if [ -n "$resume" ]; then
        if [ -f "$TRY_DIR/resume.json" ]; then
            install -m 0600 -- "$TRY_DIR/resume.json" "$resume"
        elif [ -n "$had_resume" ]; then
            rm -f -- "$resume"
        fi
    fi
    return "$rc"
}

# check_arguments <name> <command> [args]: before anything else. --help and -h show the help of a command of
# COMMAND_TABLE and end the script; a command without arguments ends it with exit 2 when it gets one.
check_arguments() {
    local name="$1" cmd="$2" entry arguments text arg
    shift 2
    for entry in "${COMMAND_TABLE[@]}"; do
        [ "${entry%%;*}" = "$cmd" ] || continue
        IFS=';' read -r _ arguments text <<< "$entry"
        for arg; do
            case "$arg" in --help | -h) printf 'usage: %s%s\n%s\n' "$name" "${arguments:+ $arguments}" "$text"; exit 0 ;; esac
        done
        if [ -z "$arguments" ] && [ $# -gt 0 ]; then
            printf 'error: %s takes no argument: %s\nusage: %s\n' "$name" "$1" "$name" >&2
            exit 2
        fi
    done
}

main() {
    local cmd name stamp
    name="$(basename "$0")"
    case "$name" in
        squirrel-*) cmd="${name#squirrel-}" ;;
        update) cmd=update ;;
        *) cmd="${1:-}"; shift || true; name="squirrel.sh $cmd" ;;
    esac
    check_arguments "$name" "$cmd" "$@"
    case "$cmd" in
        update) cmd_update "$@" ;;
        fetch) cmd_fetch "$@" ;;
        # The update of v0.16.1 and older calls only `tools` and `runtime` of this script, so the UTF8 conversion (#433) runs here too.
        # Without a running PostgreSQL (CI image, first install before the package starts) there is nothing to convert.
        runtime) stamp="$(pg_stamp)"; ensure_runtime; settle_postgresql "$stamp"; ensure_media; if ! (ensure_browser); then echo "warning: the browser is not installed, run squirrel.sh browser to see why" >&2; fi; if pg_running; then ensure_utf8_database; fi; ensure_settings ;;
        utf8) ensure_utf8_database ;;
        media) ensure_media ;;
        apt) apt_get "$@" ;;
        browser) ensure_browser ;;
        children) ensure_children ;;
        whisper-model) ensure_whisper_model ;;
        tools) install_tools "${1:?usage: squirrel.sh tools <release-dir>}"; ensure_settings; ensure_console ;;
        requests) cmd_requests ;;
        app-export) cmd_app_export ;;
        app-import) cmd_app_import ;;
        setup) cmd_setup "$@" ;;
        close-setup) close_setup ;;
        setup-expire) with_proxy_lock expire_proxy; expire_setup ;;
        set-proxy) with_proxy_lock cmd_proxy set ;;
        try-proxy) with_proxy_lock cmd_proxy try ;;
        keep-proxy) with_proxy_lock keep_proxy ;;
        rollback) cmd_rollback ;;
        status) cmd_status ;;
        verdict) cmd_verdict "$@" ;;
        backup) cmd_backup ;;
        export) cmd_export "$@" ;;
        import) cmd_import "$@" ;;
        try) cmd_try "$@" ;;
        os-upgrade) cmd_os_upgrade ;;
        ytdlp-update | media-selftest | browser-selftest) exec bash "$LIB_DIR/squirrel-$cmd.sh" ;;
        wait-quiet) cmd_wait_quiet "${1:-}" ;;
        wait-healthy) wait_healthy "${1:?usage: squirrel.sh wait-healthy <utc-time-before-restart>}" ;;
        *) die "usage: squirrel.sh <${COMMANDS// /|}> [args]" ;;
    esac
}

main "$@"
