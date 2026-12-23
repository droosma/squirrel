#!/usr/bin/env bash
# Squirrel: Proxmox VE host script (DESIGN.md D32-D34, D37). Creates an unprivileged Ubuntu 24.04 LXC and installs Squirrel in it.
# Run on the Proxmox host as root. Same UX as the community-scripts ct/*.sh helpers (var_* defaults), but standalone code.
#
#   squirrel.sh [--version <tag>] [--tarball <file>] [--skip-provenance] [--yes] [--dry-run]   create a container and install
#   squirrel.sh --update <ctid> [--version <tag> | --tarball <file>] [--skip-provenance]   update the release in a container
#
# The host needs only what a Proxmox VE host has: bash, curl, coreutils, pct, pveam and pvesh. No GitHub CLI.
# pveam has no Ubuntu template for arm64: there the script also uses pvesm, tar, xz and zstd (canonical_template).
# The container gets the release and checks it (INST-1, D55), with the same code for the install and every update
# (deploy/proxmox/install/squirrel.sh): the .sha256 checksum, the version, and the build provenance with cosign against
# the Sigstore bundle (<file>.sigstore.json) of this repository's release workflow at the release tag.
# A failed check stops the install before any package is installed, so no app runs.
# On a terminal, without --update: the script first lists the running containers with the tag squirrel that have Squirrel,
# and offers update (default), new or cancel. Without a terminal there is no menu: an install needs --yes, an update --update.
# Without --version, an install with --tarball takes the tag from the file name. Without --tarball it takes RELEASE_TAG,
# else the newest GitHub Release.
# Install: the container downloads the GitHub Release with this tag, or gets --tarball (a local
# squirrel-<version>-linux-<x64|arm64>.tar.gz with its .sha256 and .sigstore.json next to it). The two install scripts come
# from the same tag on raw.githubusercontent.com, like this script, or from ../install next to this file.
# Update: squirrel-update in the container. Without --version and --tarball, it installs the latest release.
# --skip-provenance skips only the provenance check, for a tarball that you checked yourself (deploy/proxmox/README.md).
# --dry-run prints every pct/pveam/pvesh command instead of running it.
# The release file squirrel-lxc.sh (deploy/build-ct.sh) is this script with its release tag in RELEASE_TAG.
set -euo pipefail

APP="Squirrel"
var_tags="${var_tags:-squirrel}"
var_cpu="${var_cpu:-2}"
var_ram="${var_ram:-4096}"
var_swap="${var_swap:-512}"
var_disk="${var_disk:-8}"
var_os="${var_os:-ubuntu}"
var_version="${var_version:-24.04}"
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
RELEASE_TAG=""   # build-ct.sh writes the tag here in the release file; empty in the repository

DRY_RUN=0
ASSUME_YES=0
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
    echo "usage: squirrel.sh [--version <tag>] [--tarball <file>] [--skip-provenance] [--yes] [--dry-run]"
    echo "       squirrel.sh --update <ctid> [--version <tag> | --tarball <file>] [--skip-provenance] [--dry-run]"
    echo "Overrides: var_cpu var_ram var_disk var_version var_storage var_bridge var_net var_gateway var_ctid var_backup ..."
    exit "${1:-0}"
}

parse_args() {
    while [ $# -gt 0 ]; do
        case "$1" in
            --dry-run) DRY_RUN=1; shift ;;
            --yes) ASSUME_YES=1; shift ;;
            --skip-provenance) SKIP_PROVENANCE=1; shift ;;
            --tarball) TARBALL="${2:?--tarball needs a file}"; shift 2 ;;
            --version) TAG="${2:?--version needs a tag}"; shift 2 ;;
            --update) UPDATE_CTID="${2:?--update needs a container id}"; shift 2 ;;
            -h | --help) usage ;;
            *) echo "unknown option: $1" >&2; usage 1 ;;
        esac
    done
    [ "$var_os" = ubuntu ] || die "var_os must be ubuntu (D87)"
    if [ -n "$UPDATE_CTID" ] && [ -n "$TAG" ] && [ -n "$TARBALL" ]; then die "--update takes --version or --tarball, not both"; fi
    if [ -n "$TARBALL" ]; then check_tarball; fi
}

# A local tarball goes into the container with its .sha256 and .sigstore.json. The container checks all three.
check_tarball() {
    [ -f "$TARBALL" ] || die "$TARBALL does not exist"
    [ -f "$TARBALL.sha256" ] || die "$TARBALL.sha256 is missing: the checksum cannot be checked"
    if [ "$SKIP_PROVENANCE" = 0 ] && [ ! -f "$TARBALL.sigstore.json" ]; then
        die "$TARBALL.sigstore.json is missing: the build provenance cannot be checked (download it from the same release)"
    fi
}

# The release tag in the file name of a local tarball, so the install scripts come from the same release.
tarball_tag() {
    local name="${TARBALL##*/}"
    [[ "$name" =~ ^squirrel-([0-9]+\.[0-9]+\.[0-9]+)-linux-(x64|arm64)\.tar\.gz$ ]] \
        || die "$name is not named squirrel-<version>-linux-<x64|arm64>.tar.gz: give --version <tag>"
    echo "v${BASH_REMATCH[1]}"
}

# The tag of the newest GitHub Release. The host has no jq.
latest_tag() {
    local url="https://api.github.com/repos/$SQUIRREL_REPO/releases/latest" json tag
    json="$(curl -fsSL --max-time 30 "$url")" || die "no answer from $url: try again, or give --version <tag>"
    tag="$(sed -n 's/.*"tag_name": *"\([^"]*\)".*/\1/p' <<<"$json")"
    [[ "$tag" =~ ^v[0-9]+\.[0-9]+\.[0-9]+$ ]] || die "$url names no release tag: give --version <tag>"
    echo "$tag"
}

# One line "<ctid> <name> <release>" per running container with the tag squirrel and /opt/squirrel/current.
# A stopped container with the tag cannot be checked: its pct start command goes to stderr, and $WORK/stopped is made.
# Each pct call reads /dev/null: pct exec would take the answers that the operator types.
find_squirrel() {
    local list ctid status name tags release
    command -v pct >/dev/null || return 0 # --dry-run on a machine without Proxmox
    list="$(pct list </dev/null)" || die "pct list failed"
    while read -r ctid status name; do
        tags="$(pct config "$ctid" </dev/null | sed -n 's/^tags: *//p')" || continue
        [[ ";${tags//[, ]/;};" == *";squirrel;"* ]] || continue
        if [ "$status" != running ]; then
            echo "LXC $ctid ($name) has the tag squirrel but is $status. To update it, run 'pct start $ctid' first." >&2
            : > "$WORK/stopped"
            continue
        fi
        pct exec "$ctid" -- test -e /opt/squirrel/current </dev/null || continue
        release="$(pct exec "$ctid" -- cat /opt/squirrel/current/VERSION </dev/null | tr -cd 'A-Za-z0-9._+-')" || release=""
        echo "$ctid $name ${release:+v}${release:-unknown}"
    done < <(awk 'NR > 1 {print $1, $2, $NF}' <<<"$list") # the Lock column can be empty: the name is the last one
}

cancel() { msg "Cancelled: nothing changed"; exit 0; }

# Offers an update of a Squirrel that is already on this host. Sets UPDATE_CTID, or returns for a new install, or exits 0.
offer_existing() {
    local found ctid name release answer ids=()
    found="$(find_squirrel)"
    if [ -z "$found" ]; then
        [ -e "$WORK/stopped" ] || return 0
        while :; do # no default: Enter must not install a second Squirrel
            read -r -p "[n]ew install or [c]ancel: " answer || cancel
            case "$answer" in
                n | N) return 0 ;;
                c | C) cancel ;;
            esac
        done
    fi
    msg "$APP is already on this host:"
    while read -r ctid name release; do
        echo "    LXC $ctid  $name  $release"
        ids+=("$ctid")
    done <<<"$found"
    while :; do
        read -r -p "[U]pdate (default), [n]ew install or [c]ancel: " answer || cancel
        case "$answer" in
            "" | u | U) break ;;
            n | N) return 0 ;;
            c | C) cancel ;;
        esac
    done
    while [ "${#ids[@]}" -gt 1 ]; do
        read -r -p "Container to update [${ids[0]}]: " answer || cancel
        for ctid in "${ids[@]}"; do
            if [ "${answer:-${ids[0]}}" = "$ctid" ]; then UPDATE_CTID="$ctid"; return 0; fi
        done
    done
    UPDATE_CTID="${ids[0]}"
}

# The two install scripts that run first in the container. They check the release, so they must not come from the
# release under check: they come from ../install next to this file, or from the same tag as this script.
get_scripts() {
    local here="" script
    if [ -n "${BASH_SOURCE[0]:-}" ] && [ -f "${BASH_SOURCE[0]}" ]; then
        here="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/install"
    fi
    if [ -n "$here" ] && [ -f "$here/squirrel.sh" ] && [ -f "$here/squirrel-install.sh" ]; then
        msg "Using the install scripts in $here"
        cp "$here/squirrel.sh" "$here/squirrel-install.sh" "$WORK/"
        return
    fi
    msg "Downloading the install scripts of $TAG"
    for script in squirrel.sh squirrel-install.sh; do
        curl -fsSL -o "$WORK/$script" "https://raw.githubusercontent.com/$SQUIRREL_REPO/$TAG/deploy/proxmox/install/$script" \
            || die "cannot download deploy/proxmox/install/$script of $TAG"
    done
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
    prompt SQUIRREL_MEDIA "Media (reels, podcasts, transcripts): on or off (empty: keep the current answer, off on a new install)"
    prompt SQUIRREL_CLAUDE_TOKEN "Claude Code token from 'claude setup-token' (empty: summaries wait as blocked-auth)" "" secret
    if [ -z "$SQUIRREL_HOSTNAME" ] || [ -z "$SQUIRREL_NGINX_IP" ]; then die "SQUIRREL_HOSTNAME and SQUIRREL_NGINX_IP are required"; fi
    (
        umask 077
        for var in SQUIRREL_HOSTNAME SQUIRREL_NGINX_IP SQUIRREL_PORT SQUIRREL_ALLOWED_USERS SQUIRREL_MS_CLIENT_ID \
            SQUIRREL_MS_CLIENT_SECRET SQUIRREL_GH_CLIENT_ID SQUIRREL_GH_CLIENT_SECRET SQUIRREL_CLAUDE_TOKEN SQUIRREL_CLAUDE_VERSION SQUIRREL_AZURE_SPEECH_ENDPOINT SQUIRREL_AZURE_SPEECH_KEY SQUIRREL_MEDIA \
            SQUIRREL_EXTENSION_ORIGINS; do
            printf "%s=%q\n" "$var" "${!var:-}"
        done > "$WORK/answers"
    )
}

# pveam lists Ubuntu templates for amd64 only. On arm64, the template is made from the root file system of Canonical's
# Ubuntu cloud image, checked against the SHA256SUMS of the same HTTPS folder. The dev/* entries are removed: an
# unprivileged container cannot create device nodes ("tar: dev/console: Cannot mknod"). Sets TEMPLATE.
canonical_template() {
    local image="ubuntu-$var_version-server-cloudimg-arm64-root.tar.xz"
    local url="https://cloud-images.ubuntu.com/releases/$var_version/release"
    local path sum
    TEMPLATE="ubuntu-$var_version-standard_$var_version-canonical_arm64.tar.zst"
    msg "pveam has no Ubuntu $var_version template for arm64: making $TEMPLATE from $url/$image"
    pve curl -fsSL -o "$WORK/$image" "$url/$image" || die "cannot download $url/$image"
    pve curl -fsSL -o "$WORK/SHA256SUMS" "$url/SHA256SUMS" || die "cannot download $url/SHA256SUMS"
    if [ "$DRY_RUN" = 1 ]; then return; fi
    sum="$(awk -v name="*$image" '$2 == name {print $1}' "$WORK/SHA256SUMS")"
    echo "$sum  $WORK/$image" | sha256sum --check --status || die "the SHA-256 of $image does not match $url/SHA256SUMS"
    path="$(pvesm path "$var_template_storage:vztmpl/$TEMPLATE")"
    mkdir -p "$(dirname "$path")"
    if ! xz -dc "$WORK/$image" | tar --delete --wildcards -f - 'dev/*' | zstd -q -f -o "$path.part"; then
        rm -f "$path.part"
        die "cannot repack $image into $path"
    fi
    mv "$path.part" "$path"
    rm -f "$WORK/$image"
}

# The newest Ubuntu $var_version template for this host's architecture (dpkg: amd64 or arm64): already on the storage,
# else downloaded with pveam, else (arm64) made by canonical_template. A template of another architecture would not run the release of this host.
select_template() {
    local arch; arch="$(dpkg --print-architecture 2>/dev/null || echo amd64)"
    if [ "$DRY_RUN" = 1 ]; then
        pve pveam update
        pve pveam available --section system
        if [ "$arch" = arm64 ]; then canonical_template; return; fi
        TEMPLATE="ubuntu-$var_version-standard_<date>_$arch.tar.zst"
        pve pveam download "$var_template_storage" "$TEMPLATE"
        return
    fi
    TEMPLATE="$(pveam list "$var_template_storage" | grep -oE "ubuntu-$var_version-standard_[^ ]+_$arch\.tar\.[a-z]+" | sort -V | tail -n 1 || true)"
    if [ -z "$TEMPLATE" ]; then
        pveam update >/dev/null
        TEMPLATE="$(pveam available --section system | awk '{print $2}' | grep -E "^ubuntu-$var_version-standard_.*_$arch\.tar" | sort -V | tail -n 1 || true)"
        if [ -z "$TEMPLATE" ]; then
            if [ "$arch" = arm64 ]; then canonical_template; return; fi
            die "no Ubuntu $var_version template for $arch: put one in the template cache of storage $var_template_storage as ubuntu-$var_version-standard_<any>_$arch.tar.zst"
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
        --ostype ubuntu --onboot 1 --timezone host --tags "$var_tags"
    pve pct start "$CTID"
    msg "Waiting for the network"
    for i in $(seq 1 30); do
        if pve pct exec "$CTID" -- sh -c 'getent hosts archive.ubuntu.com >/dev/null 2>&1'; then break; fi
        [ "$i" = 30 ] && die "LXC $CTID has no network"
        sleep 2
    done
}

# Pushes a local tarball with its .sha256 and .sigstore.json into a folder in the container. Sets RELEASE_ARGS.
push_tarball() {
    local dir="$1" file
    RELEASE_ARGS=(--from "$dir/$(basename "$TARBALL")")
    for file in "$TARBALL" "$TARBALL.sha256" "$TARBALL.sigstore.json"; do
        if [ -f "$file" ]; then pve pct push "$CTID" "$file" "$dir/$(basename "$file")" --perms 0600; fi
    done
}

# Runs the installer in the new container. The installer gets the release (--version) or uses the pushed tarball (--from),
# and checks it before it installs anything (D55). File names go to sh as arguments, never into the command text (INST-4).
install_in_container() {
    local dir=/root/squirrel-setup
    RELEASE_ARGS=(--version "$TAG")
    pve pct exec "$CTID" -- mkdir -p -m 0700 "$dir"
    pve pct push "$CTID" "$WORK/squirrel.sh" "$dir/squirrel.sh" --perms 0700
    pve pct push "$CTID" "$WORK/squirrel-install.sh" "$dir/squirrel-install.sh" --perms 0700
    pve pct push "$CTID" "$WORK/answers" "$dir/answers" --perms 0600
    if [ -n "$TARBALL" ]; then push_tarball "$dir"; fi
    if [ "$SKIP_PROVENANCE" = 1 ]; then RELEASE_ARGS+=(--skip-provenance); fi
    # shellcheck disable=SC2016 # $1, $@ and $? expand in the container's sh
    if ! pve pct exec "$CTID" -- sh -c 'dir="$1"; shift; bash "$dir/squirrel-install.sh" --answers "$dir/answers" "$@"; rc=$?; rm -rf "$dir"; exit $rc' \
        sh "$dir" "${RELEASE_ARGS[@]}"; then
        die "the install in LXC $CTID failed (see above). Look inside with 'pct enter $CTID', or remove it with 'pct stop $CTID && pct destroy $CTID'"
    fi
}

# squirrel-update in the container gets, checks and installs the release: the latest, --version or the pushed --tarball.
update_container() {
    local dir=/root/squirrel-update
    RELEASE_ARGS=()
    if [ -n "$TAG" ]; then RELEASE_ARGS=(--version "$TAG"); fi
    if [ -n "$TARBALL" ]; then
        pve pct exec "$CTID" -- mkdir -p -m 0700 "$dir"
        push_tarball "$dir"
    fi
    if [ "$SKIP_PROVENANCE" = 1 ]; then RELEASE_ARGS+=(--skip-provenance); fi
    # shellcheck disable=SC2016 # $1, $@ and $? expand in the container's sh
    pve pct exec "$CTID" -- sh -c 'dir="$1"; shift; /usr/local/bin/squirrel-update "$@"; rc=$?; rm -rf "$dir"; exit $rc' sh "$dir" "${RELEASE_ARGS[@]}"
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
    # --dry-run changes nothing, so it needs no --yes.
    if [ -z "$UPDATE_CTID" ] && [ ! -t 0 ] && [ "$ASSUME_YES" = 0 ] && [ "$DRY_RUN" = 0 ]; then
        die "no terminal: give --yes to install a new container, or --update <ctid> to update one"
    fi
    [ "$DRY_RUN" = 1 ] || { command -v pct >/dev/null || die "run this on a Proxmox VE host"; [ "$(id -u)" = 0 ] || die "run as root"; }
    if [ -z "$UPDATE_CTID" ] && [ -t 0 ]; then
        offer_existing
        # squirrel-update takes --version or --from, not both: the tarball is what gets installed.
        if [ -n "$UPDATE_CTID" ] && [ -n "$TARBALL" ]; then TAG=""; fi
    fi
    if [ -n "$UPDATE_CTID" ]; then
        CTID="$UPDATE_CTID"
        msg "Updating $APP in LXC $CTID"
        update_container
        return
    fi
    # Not for an update: without --version, squirrel-update installs the latest release.
    if [ -z "$TAG" ] && [ -n "$TARBALL" ]; then TAG="$(tarball_tag)"; fi
    TAG="${TAG:-$RELEASE_TAG}"
    if [ -z "$TAG" ]; then TAG="$(latest_tag)"; fi
    get_scripts
    ask_config
    select_template
    build_container
    msg "Installing $APP in LXC $CTID"
    install_in_container
    backup_job
    msg "$APP is installed in LXC $CTID. Shell: pct enter $CTID. Status: pct exec $CTID -- /usr/local/bin/squirrel-status"
    echo "    Point nginx at the container address, port ${SQUIRREL_PORT}. See deploy/proxmox/README.md."
}

parse_args "$@"
start
