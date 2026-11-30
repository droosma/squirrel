#!/usr/bin/env bash
# Squirrel: Proxmox VE host script (DESIGN.md D32-D34, D37). Creates an unprivileged Alpine LXC and installs Squirrel in it.
# Run on the Proxmox host as root. Same UX as the community-scripts ct/*.sh helpers (var_* defaults), but standalone code.
#
#   squirrel.sh (--version <tag> | --tarball <file>) [--skip-provenance] [--dry-run]    create a container and install
#   squirrel.sh --update <ctid> (--version <tag> | --tarball <file>) [--skip-provenance]  update the release in a container
#
# Release source (INST-1): a download of the GitHub release with this exact tag (no "latest"), or --tarball (a local
# squirrel-<version>-linux-musl-x64.tar.gz). Both need the .sha256 file; a missing or wrong checksum stops the script.
# The build provenance is checked with `gh attestation verify` (GitHub CLI 2.49 or later). Without gh, the script stops,
# unless --skip-provenance says that you checked the tarball on another machine. A private repository needs
# GITHUB_TOKEN (read access to contents) for the download and the check.
# --dry-run prints every pct/pveam/pvesh command instead of running it.
set -euo pipefail

APP="Squirrel"
var_tags="${var_tags:-squirrel}"
var_cpu="${var_cpu:-2}"
var_ram="${var_ram:-4096}"
var_swap="${var_swap:-512}"
var_disk="${var_disk:-8}"
var_os="${var_os:-alpine}"
var_version="${var_version:-3.23}"
var_unprivileged="${var_unprivileged:-1}"
var_hostname="${var_hostname:-squirrel}"
var_ctid="${var_ctid:-}"                          # empty: the next free id
var_storage="${var_storage:-local-lvm}"           # root disk
var_template_storage="${var_template_storage:-local}"
var_bridge="${var_bridge:-vmbr0}"
var_net="${var_net:-dhcp}"                        # or a static address, for example 192.168.1.50/24
var_gateway="${var_gateway:-}"
var_backup="${var_backup:-ask}"                   # yes | no | ask: a vzdump job for the container (D37)
var_backup_storage="${var_backup_storage:-local}"
var_backup_schedule="${var_backup_schedule:-03:00}"
SQUIRREL_REPO="${SQUIRREL_REPO:-droosma/squirrel}"

DRY_RUN=0
SKIP_PROVENANCE=0
TARBALL=""
TAG=""
UPDATE_CTID=""
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

msg() { echo -e "\e[1;32m==>\e[0m $*"; }
die() { echo -e "\e[1;31merror:\e[0m $*" >&2; exit 1; }

# Runs a Proxmox command, or prints it with --dry-run.
pve() {
    if [ "$DRY_RUN" = 1 ]; then
        printf '+'
        printf ' %q' "$@"
        printf '\n'
    else
        "$@"
    fi
}

usage() {
    echo "usage: squirrel.sh (--version <tag> | --tarball <file>) [--skip-provenance] [--dry-run]"
    echo "       squirrel.sh --update <ctid> (--version <tag> | --tarball <file>) [--skip-provenance] [--dry-run]"
    echo "Overrides: var_cpu var_ram var_disk var_version var_storage var_bridge var_net var_gateway var_ctid var_backup ..."
    exit "${1:-0}"
}

parse_args() {
    while [ $# -gt 0 ]; do
        case "$1" in
            --dry-run) DRY_RUN=1; shift ;;
            --skip-provenance) SKIP_PROVENANCE=1; shift ;;
            --tarball) TARBALL="${2:?--tarball needs a file}"; shift 2 ;;
            --version) TAG="${2:?--version needs a tag}"; shift 2 ;;
            --update) UPDATE_CTID="${2:?--update needs a container id}"; shift 2 ;;
            -h | --help) usage ;;
            *) echo "unknown option: $1" >&2; usage 1 ;;
        esac
    done
    [ "$var_os" = alpine ] || die "var_os must be alpine (D32)"
    [ -n "$TAG$TARBALL" ] || die "give --version <tag> (for example --version v0.1.0) or --tarball <file>"
}

# Downloads the release tarball and its .sha256 from GitHub into $WORK. The same logic as squirrel-update.
download_release() {
    local url="https://api.github.com/repos/$SQUIRREL_REPO/releases/tags/$TAG" name auth=()
    if [ -n "${GITHUB_TOKEN:-}" ]; then auth=(-H "Authorization: Bearer $GITHUB_TOKEN"); fi
    msg "Downloading $APP release $TAG from $SQUIRREL_REPO"
    curl -fsSL "${auth[@]}" -H "Accept: application/vnd.github+json" "$url" > "$WORK/release.json" \
        || die "cannot read release '$TAG' (private repository: export GITHUB_TOKEN, or use --tarball)"
    grep -oE '"(url|name)": *"[^"]*"' "$WORK/release.json" | sed -E 's/"(url|name)": *"([^"]*)"/\1 \2/' \
        | awk '$1 == "url" { u = $2 } $1 == "name" && u ~ /\/releases\/assets\// { print u, $2; u = "" }' \
        | grep -E ' squirrel-.*-linux-musl-x64\.tar\.gz(\.sha256)?$' > "$WORK/assets" || die "release '$TAG' has no linux-musl-x64 tarball"
    while read -r url name; do
        curl -fsSL "${auth[@]}" -H "Accept: application/octet-stream" -o "$WORK/$name" "$url"
    done < "$WORK/assets"
    TARBALL="$(find "$WORK" -name 'squirrel-*.tar.gz' | head -n 1)"
}

get_release() {
    if [ -z "$TARBALL" ]; then
        if [ "$DRY_RUN" = 1 ]; then TARBALL="$WORK/squirrel-<version>-linux-musl-x64.tar.gz"; echo "(dry run: release $TAG not downloaded)"; return; fi
        download_release
    fi
    [ -f "$TARBALL" ] || die "$TARBALL does not exist"
    [ -f "$TARBALL.sha256" ] || die "$TARBALL.sha256 is missing: the checksum cannot be checked"
    (cd "$(dirname "$TARBALL")" && sha256sum -c "$(basename "$TARBALL").sha256" >/dev/null) || die "checksum mismatch for $TARBALL"
    verify_provenance
    tar -xzf "$TARBALL" -C "$WORK" deploy/proxmox/install/squirrel-install.sh
}

# The tarball must come from this repository's release workflow (a GitHub build provenance attestation, INST-1).
# The checksum file comes from the same release, so only the attestation proves where the tarball was built.
verify_provenance() {
    if [ "$SKIP_PROVENANCE" = 1 ]; then
        echo "warning: --skip-provenance: the build provenance of $TARBALL is not checked here" >&2
        return
    fi
    if ! command -v gh >/dev/null || ! gh attestation verify --help >/dev/null 2>&1; then
        die "GitHub CLI 2.49+ is missing: install it, or run 'gh attestation verify <tarball> --repo $SQUIRREL_REPO' on another machine and add --skip-provenance"
    fi
    msg "Checking the build provenance of $(basename "$TARBALL")"
    GH_TOKEN="${GITHUB_TOKEN:-${GH_TOKEN:-}}" gh attestation verify "$TARBALL" --repo "$SQUIRREL_REPO" >/dev/null \
        || die "$TARBALL has no valid build provenance attestation from $SQUIRREL_REPO"
}

# prompt VAR "question" [default] [secret]: env value wins, then the answer, then the default.
prompt() {
    local var="$1" value="${!1:-}"
    if [ -z "$value" ] && [ -t 0 ]; then
        if [ -n "${4:-}" ]; then read -r -s -p "$2: " value; echo; else read -r -p "$2${3:+ [$3]}: " value; fi
    fi
    printf -v "$var" '%s' "${value:-${3:-}}"
}

# Asks for the config on the host and writes it to an answers file (0600) for squirrel-install.sh.
ask_config() {
    msg "Configuration (environment variables with the same names skip the questions)"
    prompt SQUIRREL_HOSTNAME "Public host name (for example squirrel.example.com)"
    prompt SQUIRREL_NGINX_IP "nginx IP address (the only source the firewall lets in)"
    prompt SQUIRREL_PORT "App port" 8080
    prompt SQUIRREL_ALLOWED_USERS "Allowed users, provider:userId comma-separated (empty: set it after the first login)"
    prompt SQUIRREL_MS_CLIENT_ID "Microsoft client id (empty: no Microsoft login)"
    if [ -n "$SQUIRREL_MS_CLIENT_ID" ]; then prompt SQUIRREL_MS_CLIENT_SECRET "Microsoft client secret" "" secret; fi
    prompt SQUIRREL_GH_CLIENT_ID "GitHub client id (empty: no GitHub login)"
    if [ -n "$SQUIRREL_GH_CLIENT_ID" ]; then prompt SQUIRREL_GH_CLIENT_SECRET "GitHub client secret" "" secret; fi
    prompt SQUIRREL_CLAUDE_TOKEN "Claude Code token from 'claude setup-token' (empty: summaries wait as blocked-auth)" "" secret
    if [ -z "$SQUIRREL_HOSTNAME" ] || [ -z "$SQUIRREL_NGINX_IP" ]; then die "SQUIRREL_HOSTNAME and SQUIRREL_NGINX_IP are required"; fi
    (
        umask 077
        for var in SQUIRREL_HOSTNAME SQUIRREL_NGINX_IP SQUIRREL_PORT SQUIRREL_ALLOWED_USERS SQUIRREL_MS_CLIENT_ID \
            SQUIRREL_MS_CLIENT_SECRET SQUIRREL_GH_CLIENT_ID SQUIRREL_GH_CLIENT_SECRET SQUIRREL_CLAUDE_TOKEN SQUIRREL_CLAUDE_VERSION; do
            printf "%s=%q\n" "$var" "${!var:-}"
        done > "$WORK/answers"
    )
}

# The newest Alpine $var_version template: already on the storage, else downloaded with pveam.
select_template() {
    if [ "$DRY_RUN" = 1 ]; then
        pve pveam update
        pve pveam available --section system
        TEMPLATE="alpine-$var_version-default_<date>_amd64.tar.xz"
        pve pveam download "$var_template_storage" "$TEMPLATE"
        return
    fi
    TEMPLATE="$(pveam list "$var_template_storage" | grep -oE "alpine-$var_version-default_[^ ]+" | sort -V | tail -n 1 || true)"
    if [ -z "$TEMPLATE" ]; then
        pveam update >/dev/null
        TEMPLATE="$(pveam available --section system | awk '{print $2}' | grep -E "^alpine-$var_version-" | sort -V | tail -n 1 || true)"
        if [ -z "$TEMPLATE" ]; then
            TEMPLATE="$(pveam available --section system | awk '{print $2}' | grep -E '^alpine-' | sort -V | tail -n 1 || true)"
            [ -n "$TEMPLATE" ] || die "no Alpine template available"
            echo "warning: no Alpine $var_version template, using $TEMPLATE" >&2
        fi
        msg "Downloading template $TEMPLATE"
        pveam download "$var_template_storage" "$TEMPLATE"
    fi
}

build_container() {
    local net="name=eth0,bridge=$var_bridge,ip=$var_net" i
    if [ -n "$var_gateway" ]; then net="$net,gw=$var_gateway"; fi
    if [ -z "$var_ctid" ]; then
        if [ "$DRY_RUN" = 1 ]; then pve pvesh get /cluster/nextid; var_ctid="<ctid>"; else var_ctid="$(pvesh get /cluster/nextid)"; fi
    fi
    CTID="$var_ctid"
    msg "Creating LXC $CTID ($var_cpu CPU, $var_ram MB RAM, $var_disk GB disk, unprivileged=$var_unprivileged, no nesting)"
    pve pct create "$CTID" "$var_template_storage:vztmpl/$TEMPLATE" \
        --hostname "$var_hostname" --cores "$var_cpu" --memory "$var_ram" --swap "$var_swap" \
        --rootfs "$var_storage:$var_disk" --net0 "$net" --unprivileged "$var_unprivileged" --features nesting=0 \
        --ostype alpine --onboot 1 --timezone host --tags "$var_tags"
    pve pct start "$CTID"
    msg "Waiting for the network"
    for i in $(seq 1 30); do
        if pve pct exec "$CTID" -- sh -c 'nslookup dl-cdn.alpinelinux.org >/dev/null 2>&1'; then break; fi
        [ "$i" = 30 ] && die "LXC $CTID has no network"
        sleep 2
    done
}

# Pushes the tarball, its checksum (and the installer) into the container and runs the installer or squirrel-update.
# The file names go to sh as arguments ($1), never into the command text (INST-4).
install_in_container() {
    local tarball
    tarball="/root/$(basename "$TARBALL")"
    pve pct push "$CTID" "$TARBALL" "$tarball" --perms 0600
    pve pct push "$CTID" "$TARBALL.sha256" "$tarball.sha256" --perms 0600
    if [ -n "$UPDATE_CTID" ]; then
        # shellcheck disable=SC2016 # $1 and $? expand in the container's sh
        pve pct exec "$CTID" -- sh -c 'squirrel-update --from "$1"; rc=$?; rm -f "$1" "$1.sha256"; exit $rc' sh "$tarball"
        return
    fi
    pve pct push "$CTID" "$WORK/deploy/proxmox/install/squirrel-install.sh" /root/squirrel-install.sh --perms 0700
    pve pct push "$CTID" "$WORK/answers" /root/squirrel.answers --perms 0600
    # shellcheck disable=SC2016 # $1 and $? expand in the container's sh
    pve pct exec "$CTID" -- sh -c 'apk add -q --no-cache bash && bash /root/squirrel-install.sh --from "$1" --answers /root/squirrel.answers; rc=$?; rm -f "$1" "$1.sha256" /root/squirrel-install.sh /root/squirrel.answers; exit $rc' sh "$tarball"
}

# A Proxmox backup job for the container (D37). The backups hold secrets: keep them on trusted storage.
backup_job() {
    local answer="$var_backup"
    if [ "$answer" = ask ]; then
        answer=no
        if [ -t 0 ]; then read -r -p "Create a daily vzdump backup job ($var_backup_schedule, storage $var_backup_storage)? [y/N]: " answer; fi
    fi
    case "$answer" in
        y | Y | yes)
            pve pvesh create /cluster/backup --vmid "$CTID" --schedule "$var_backup_schedule" --storage "$var_backup_storage" \
                --mode snapshot --compress zstd --prune-backups "keep-daily=7,keep-weekly=4" --enabled 1 --comment "$APP LXC $CTID" ;;
        *) echo "No backup job. Create one later in Datacenter > Backup (D37)." ;;
    esac
}

start() {
    [ "$DRY_RUN" = 1 ] || { command -v pct >/dev/null || die "run this on a Proxmox VE host"; [ "$(id -u)" = 0 ] || die "run as root"; }
    if [ -n "$UPDATE_CTID" ]; then
        CTID="$UPDATE_CTID"
        get_release
        msg "Updating $APP in LXC $CTID"
        install_in_container
        return
    fi
    get_release
    ask_config
    select_template
    build_container
    msg "Installing $APP in LXC $CTID"
    install_in_container
    backup_job
    msg "$APP is installed in LXC $CTID. Shell: pct enter $CTID. Status: pct exec $CTID -- squirrel-status"
    echo "    Point nginx at the container address, port ${SQUIRREL_PORT}. See deploy/proxmox/README.md."
}

parse_args "$@"
start
