#!/usr/bin/env bash
# Squirrel: Proxmox VE host script (DESIGN.md D32-D34, D37). Creates an unprivileged Ubuntu 24.04 LXC and installs Squirrel in it.
# Run on the Proxmox host as root. Same UX as the community-scripts ct/*.sh helpers (var_* defaults), but standalone code.
#
#   squirrel.sh [--version <tag>] [--tarball <file>] [--skip-provenance] [--yes] [--dry-run]   create a container and install
#   squirrel.sh --update <ctid> [--version <tag> | --tarball <file>] [--skip-provenance] [--yes]   update the release in a container
#
# The host needs only what a Proxmox VE host has: bash, curl, coreutils, pct, pveam, pvesh and pvesm. No GitHub CLI.
# pveam has no Ubuntu template for arm64: there the script also uses tar, xz and zstd (canonical_template).
# The container gets the release and checks it (INST-1, D55), with the same code for the install and every update
# (deploy/proxmox/install/squirrel.sh): the .sha256 checksum, the version, and the build provenance with cosign against
# the Sigstore bundle (<file>.sigstore.json) of this repository's release workflow at the release tag.
# A failed check stops the install before any package is installed, so no app runs.
# On a terminal, without --update: the script first lists the running containers that have Squirrel, whatever their tags,
# and offers update (default), new or cancel. Without a terminal there is no menu: an install needs --yes, an update --update.
# A new install asks for the container id, the storage, the network, the nginx address, the port and the backup job, when
# no variable gives them. It checks every value (also one from a variable), prints a summary without secrets and asks
# "Continue? [y/N]" before it changes anything. --yes skips that question. The host name, the logins, the allowed users and
# the Claude token come from the SQUIRREL_* variables, else the install ends with a setup address and key for the browser.
# Without --version, an install with --tarball takes the tag from the file name. Without --tarball it takes RELEASE_TAG,
# else the newest GitHub Release.
# Install: the container downloads the GitHub Release with this tag, or gets --tarball (a local
# squirrel-<version>-linux-<x64|arm64>.tar.gz with its .sha256 and .sigstore.json next to it). The two install scripts come
# from the same tag on raw.githubusercontent.com, like this script, or from ../install next to this file.
# Update (D132): without --version and --tarball, the latest release. Nothing to do when the container has it. Else the old
# and new release and "Continue? [y/N]", then: wait up to 500 s until no job runs, squirrel-backup, check for jobs again,
# pct snapshot, squirrel-update in the container. The snapshot is deleted after a good update and kept after a failed one.
# --skip-provenance skips only the provenance check, for a tarball that you checked yourself (deploy/proxmox/README.md).
# --dry-run prints every command that changes something instead of running it. It still reads: it lists containers, asks
# pvesh and pvesm to check the answers, and downloads the install scripts.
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
var_storage="${var_storage:-}"                    # root disk; empty: ask, default local-lvm
var_template_storage="${var_template_storage:-local}"
var_bridge="${var_bridge:-vmbr0}"
var_net="${var_net:-}"                            # dhcp (default) or a static address, for example 192.168.1.50/24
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
PUSHED_DIR=""   # a folder in the container to remove when an update stops before the release step
SNAPSHOT=""     # the snapshot of the running update
UPDATING=0      # 1: squirrel-update has started in the container; 2: it succeeded
NEW_TAG=""
WORK="$(mktemp -d)"
cleanup() {
    if [ -n "$PUSHED_DIR" ]; then pve pct exec "$CTID" -- rm -rf "$PUSHED_DIR" </dev/null >/dev/null 2>&1 || true; fi
    rm -rf "$WORK"
}
trap cleanup EXIT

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
    echo "       squirrel.sh --update <ctid> [--version <tag> | --tarball <file>] [--skip-provenance] [--yes] [--dry-run]"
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

# The release in a running container, without the leading v.
release_of() { pct exec "$1" -- cat /opt/squirrel/current/VERSION </dev/null | tr -cd 'A-Za-z0-9._+-'; }

# has_squirrel_tag <tags>: the tags, separated by ; , or a space, hold squirrel.
has_squirrel_tag() { [[ ";${1//[, ]/;};" == *";squirrel;"* ]]; }

# One line "<ctid> <name> <release>" per running container with /opt/squirrel/current. Its tags do not matter.
# A stopped container with the tag cannot be checked: its pct start command goes to stderr, and $WORK/stopped is made.
# Each pct call reads /dev/null: pct exec would take the answers that the operator types.
find_squirrel() {
    local list ctid status name tags release
    command -v pct >/dev/null || return 0 # --dry-run on a machine without Proxmox
    list="$(pct list </dev/null)" || die "pct list failed"
    while read -r ctid status name; do
        if [ "$status" != running ]; then
            tags="$(pct config "$ctid" </dev/null | sed -n 's/^tags: *//p')" || continue
            has_squirrel_tag "$tags" || continue
            echo "LXC $ctid ($name) has the tag squirrel but is $status. To update it, run 'pct start $ctid' first." >&2
            : > "$WORK/stopped"
            continue
        fi
        pct exec "$ctid" -- test -e /opt/squirrel/current </dev/null || continue
        release="$(release_of "$ctid")" || release=""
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

# A check takes one value. It returns 0, or prints the reason and returns 1. A reason never holds the value: it can be a secret.
reason() { echo "$1"; return 1; }

valid_ipv4() {
    local octet='(25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])'
    [[ "$1" =~ ^$octet(\.$octet){3}$ ]] || reason "must be an IPv4 address, for example 192.168.1.10"
}

valid_net() {
    [ "$1" = dhcp ] && return
    if [[ "$1" =~ ^([0-9.]+)/([1-9]|[12][0-9]|3[0-2])$ ]] && valid_ipv4 "${BASH_REMATCH[1]}" >/dev/null; then return; fi
    reason "must be dhcp or a static address with its prefix, for example 192.168.1.50/24"
}

valid_host() {
    [[ "$1" =~ ^[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?$ && "$1" != *..* ]] \
        || reason "must be a host name without https:// or a path, for example squirrel.example.com"
}

valid_port() {
    if [[ "$1" =~ ^[1-9][0-9]{0,4}$ ]] && [ "$1" -le 65535 ]; then return; fi
    reason "must be a number from 1 to 65535"
}

# The ids of the allow-list are immutable (D35): aad:<tenant id>:<object id>, aad:<sub> or github:<number>. Empty is allowed.
valid_users() {
    local entry='(github:[0-9]+|aad:[A-Za-z0-9_-]+(:[A-Za-z0-9-]+)?)'
    [[ -z "$1" || "$1" =~ ^$entry(\ *,\ *$entry)*$ ]] \
        || reason "must be comma-separated ids such as github:12345678 or aad:<tenant id>:<object id>, not a name or an email address"
}

valid_onoff() { [[ "$1" =~ ^(on|off)?$ ]] || reason "must be on or off"; }

valid_backup() { [[ "$1" =~ ^([yYnN]|yes|no)$ ]] || reason "must be yes or no"; }

# var_backup can also be ask, the default. A typed answer cannot.
valid_backup_var() { [ "$1" = ask ] || valid_backup "$1"; }

valid_count() { [[ "$1" =~ ^[1-9][0-9]{0,8}$ ]] || reason "must be a whole number of 1 or more, without a unit"; }

valid_swap() { [[ "$1" =~ ^(0|[1-9][0-9]{0,8})$ ]] || reason "must be a whole number of MB, without a unit"; }

valid_flag() { [[ "$1" =~ ^[01]$ ]] || reason "must be 0 or 1"; }

valid_release() { [[ "$1" =~ ^[0-9]{2}\.[0-9]{2}$ ]] || reason "must be an Ubuntu version such as 24.04"; }

valid_tags() {
    local tag='[A-Za-z0-9_][A-Za-z0-9_+.-]*'
    [[ "$1" =~ ^$tag([\;, ]$tag)*$ ]] || reason "must be Proxmox tags separated by ;"
}

valid_bridge() { [[ "$1" =~ ^[A-Za-z][A-Za-z0-9_.-]{0,14}$ ]] || reason "must be a network bridge name such as vmbr0"; }

valid_storage_name() { [[ "$1" =~ ^[A-Za-z][A-Za-z0-9._-]*$ ]] || reason "must be a storage name"; }

# A Proxmox calendar event: a keyword, or weekdays, a date and a time, of which at least one is given.
valid_schedule() {
    local day='(mon|tue|wed|thu|fri|sat|sun)' num='(\*|[0-9]+)((\.\.|/|,)[0-9]+)*'
    local days="$day((\\.\\.|,)$day)*" date="($num-)?$num-$num" time="$num(:$num){0,2}"
    local event="^(minutely|hourly|daily|weekly|monthly|quarterly|semiannually|yearly|annually|$days( $date)?( $time)?|$date( $time)?|$time)$"
    [[ "${1,,}" =~ $event ]] || reason "must be a Proxmox schedule such as 03:00 or sat 02:00"
}

# The installer refuses these characters in a value (squirrel-install.sh, ask).
valid_text() { [[ "$1" != *"'"* && "$1" != *$'\n'* ]] || reason "must not contain a single quote or a line break"; }

valid_secret() { [ -n "$1" ] || { reason "is required with a client id"; return 1; }; valid_text "$1"; }

valid_token() { [[ ! "$1" =~ [[:space:]\'] ]] || reason "must not contain a space or a single quote"; }

# A container id of Proxmox that no VM or container has. Empty: the next free id (a dry run without Proxmox).
valid_ctid() {
    [ -n "$1" ] || return 0
    [[ "$1" =~ ^[1-9][0-9]{2,8}$ ]] || { reason "must be a number from 100 to 999999999"; return 1; }
    command -v pvesh >/dev/null || return 0
    pvesh get /cluster/nextid --vmid "$1" >/dev/null 2>&1 </dev/null || reason "is the id of an existing VM or container"
}

# STORAGES holds the active storages for a container disk (choose_storage). Empty: a dry run without Proxmox.
valid_storage() {
    valid_storage_name "$1" || return 1
    [ -z "$STORAGES" ] || grep -q "^$1 " <<<"$STORAGES" || reason "is not an active storage for containers"
}

# check_valid NAME VALUE CHECK: a value from a variable. A bad one stops the script.
check_valid() {
    local why
    why="$("$3" "$2")" || die "$1 $why"
}

# prompt_valid NAME "question" "default" CHECK [secret]: a value from the variable NAME is checked. Else, on a terminal,
# the question returns with the reason until the answer passes. Without a terminal the default is checked and taken.
prompt_valid() {
    local var="$1" value="${!1:-}" why
    if [ -z "$value" ] && [ -t 0 ]; then
        while :; do
            if [ -n "${5:-}" ]; then
                read -r -s -p "$2: " value || cancel
                echo
            else
                read -r -p "$2${3:+ [$3]}: " value || cancel
            fi
            value="${value:-$3}"
            why="$("$4" "$value")" || { echo "    $why"; continue; }
            break
        done
    else
        value="${value:-$3}"
        check_valid "$var" "$value" "$4"
    fi
    printf -v "$var" '%s' "$value"
}

# Checks the format of every variable that is set. Without a terminal, this runs before the first Proxmox command; on a
# terminal, after the menu for an installed Squirrel. What needs Proxmox, ask_config checks.
check_env() {
    local pair name
    for pair in var_net:valid_net var_gateway:valid_ipv4 var_backup:valid_backup_var \
        var_cpu:valid_count var_ram:valid_count var_swap:valid_swap var_disk:valid_count var_unprivileged:valid_flag \
        var_version:valid_release var_hostname:valid_host var_bridge:valid_bridge var_tags:valid_tags \
        var_template_storage:valid_storage_name var_backup_storage:valid_storage_name var_backup_schedule:valid_schedule \
        SQUIRREL_HOSTNAME:valid_host SQUIRREL_NGINX_IP:valid_ipv4 SQUIRREL_PORT:valid_port \
        SQUIRREL_ALLOWED_USERS:valid_users SQUIRREL_MEDIA:valid_onoff SQUIRREL_CLAUDE_TOKEN:valid_token \
        SQUIRREL_MS_CLIENT_ID:valid_text SQUIRREL_MS_CLIENT_SECRET:valid_text \
        SQUIRREL_GH_CLIENT_ID:valid_text SQUIRREL_GH_CLIENT_SECRET:valid_text \
        SQUIRREL_CLAUDE_VERSION:valid_text SQUIRREL_AZURE_SPEECH_ENDPOINT:valid_text \
        SQUIRREL_AZURE_SPEECH_KEY:valid_text SQUIRREL_EXTENSION_ORIGINS:valid_text; do
        name="${pair%:*}"
        [ -z "${!name:-}" ] || check_valid "$name" "${!name}" "${pair#*:}"
    done
}

# Without a terminal nothing can be asked: names everything that an install still needs.
check_required() {
    local missing=()
    [ -n "${SQUIRREL_NGINX_IP:-}" ] || missing+=(SQUIRREL_NGINX_IP)
    if [ -n "${SQUIRREL_MS_CLIENT_ID:-}" ] && [ -z "${SQUIRREL_MS_CLIENT_SECRET:-}" ]; then missing+=(SQUIRREL_MS_CLIENT_SECRET); fi
    if [ -n "${SQUIRREL_GH_CLIENT_ID:-}" ] && [ -z "${SQUIRREL_GH_CLIENT_SECRET:-}" ]; then missing+=(SQUIRREL_GH_CLIENT_SECRET); fi
    if [ "${var_net:-dhcp}" != dhcp ] && [ -z "$var_gateway" ]; then missing+=(var_gateway); fi
    # --dry-run changes nothing, so it needs no --yes.
    if [ "$ASSUME_YES" = 0 ] && [ "$DRY_RUN" = 0 ]; then
        missing+=(--yes)
        die "no terminal: give --yes to install a new container, or --update <ctid> to update one. Missing: ${missing[*]}"
    fi
    [ "${#missing[@]}" = 0 ] || die "no terminal: set the missing variables. Missing: ${missing[*]}"
}

# The active storages that can hold a container disk, with their free space. pvesm gives KiB.
choose_storage() {
    local default=local-lvm
    STORAGES=""
    if command -v pvesm >/dev/null; then
        STORAGES="$(pvesm status --content rootdir </dev/null | awk 'NR > 1 && $3 == "active" {print $1, $6}')" || die "pvesm status failed"
        [ -n "$STORAGES" ] || die "no active storage for containers: enable the content 'Container' on a storage"
        grep -q "^$default " <<<"$STORAGES" || default="${STORAGES%% *}"
        if [ -z "$var_storage" ] && [ -t 0 ]; then
            echo "Storages for the container disk:"
            awk '{printf "    %s  %.1f GB free\n", $1, $2 / 1048576}' <<<"$STORAGES"
        fi
    fi
    prompt_valid var_storage "Storage" "$default" valid_storage
}

# check_content NAME CONTENT: the storage in the variable NAME is active and holds CONTENT. Without Proxmox: no check.
check_content() {
    local list
    command -v pvesm >/dev/null || return 0
    list="$(pvesm status --content "$2" </dev/null)" || die "pvesm status failed"
    awk -v name="${!1}" 'NR > 1 && $1 == name && $3 == "active" {found = 1} END {exit !found}' <<<"$list" \
        || die "$1 is not an active storage with the content $2"
}

# Asks for the config on the host and writes it to an answers file (0600) for squirrel-install.sh.
ask_config() {
    local next=""
    msg "Configuration (environment variables with the same names skip the questions)"
    if command -v pvesh >/dev/null; then next="$(pvesh get /cluster/nextid </dev/null)" || die "pvesh get /cluster/nextid failed"; fi
    prompt_valid var_ctid "Container id" "$next" valid_ctid
    choose_storage
    check_content var_template_storage vztmpl
    prompt_valid var_net "Network: dhcp or a static address such as 192.168.1.50/24" dhcp valid_net
    # Without a terminal, check_required has asked for the gateway of a static address.
    if [ "$var_net" != dhcp ]; then prompt_valid var_gateway "Gateway" "" valid_ipv4; fi
    prompt_valid SQUIRREL_NGINX_IP "nginx IP address (the only source the firewall lets in)" "" valid_ipv4
    prompt_valid SQUIRREL_PORT "App port" 8080 valid_port
    # Only a client id from a variable asks for its secret: everything else is set in the setup page.
    if [ -n "${SQUIRREL_MS_CLIENT_ID:-}" ]; then prompt_valid SQUIRREL_MS_CLIENT_SECRET "Microsoft client secret" "" valid_secret secret; fi
    if [ -n "${SQUIRREL_GH_CLIENT_ID:-}" ]; then prompt_valid SQUIRREL_GH_CLIENT_SECRET "GitHub client secret" "" valid_secret secret; fi
    if [ "$var_backup" = ask ]; then var_backup=""; fi
    prompt_valid var_backup "Daily vzdump backup job ($var_backup_schedule, storage $var_backup_storage): yes or no" no valid_backup
    case "$var_backup" in y | Y | yes) check_content var_backup_storage backup ;; esac
    (
        umask 077
        for var in SQUIRREL_HOSTNAME SQUIRREL_NGINX_IP SQUIRREL_PORT SQUIRREL_ALLOWED_USERS SQUIRREL_MS_CLIENT_ID \
            SQUIRREL_MS_CLIENT_SECRET SQUIRREL_GH_CLIENT_ID SQUIRREL_GH_CLIENT_SECRET SQUIRREL_CLAUDE_TOKEN SQUIRREL_CLAUDE_VERSION SQUIRREL_AZURE_SPEECH_ENDPOINT SQUIRREL_AZURE_SPEECH_KEY SQUIRREL_MEDIA \
            SQUIRREL_EXTENSION_ORIGINS; do
            printf "%s=%q\n" "$var" "${!var:-}"
        done > "$WORK/answers"
    )
}

# The rule of needs_setup in squirrel-install.sh: no complete login with an allowed user.
needs_setup() {
    [ -z "${SQUIRREL_ALLOWED_USERS:-}" ] && return 0
    { [ -z "${SQUIRREL_MS_CLIENT_ID:-}" ] || [ -z "${SQUIRREL_MS_CLIENT_SECRET:-}" ]; } \
        && { [ -z "${SQUIRREL_GH_CLIENT_ID:-}" ] || [ -z "${SQUIRREL_GH_CLIENT_SECRET:-}" ]; }
}

# What the install will do. A secret shows only as set or not set.
summary() {
    local net="$var_net" name
    if [ -n "$var_gateway" ]; then net="$net, gateway $var_gateway"; fi
    msg "Summary"
    row() { printf '    %-18s %s\n' "$1" "$2"; }
    row "Release" "$TAG"
    row "Container id" "${var_ctid:-next free}"
    row "Resources" "$var_cpu CPU, $var_ram MB RAM, $var_disk GB disk on $var_storage"
    row "Network" "$net"
    row "Public host name" "${SQUIRREL_HOSTNAME:-not set}"
    row "nginx address" "$SQUIRREL_NGINX_IP"
    row "App port" "$SQUIRREL_PORT"
    for name in MS:Microsoft GH:GitHub; do
        local id="SQUIRREL_${name%:*}_CLIENT_ID" secret="SQUIRREL_${name%:*}_CLIENT_SECRET"
        if [ -n "${!id:-}" ]; then row "${name#*:} login" "client id ${!id}, secret ${!secret:+set}"; fi
    done
    if [ -n "${SQUIRREL_ALLOWED_USERS:-}" ]; then row "Allowed users" "$SQUIRREL_ALLOWED_USERS"; fi
    row "Media" "${SQUIRREL_MEDIA:-off}"
    if [ -n "${SQUIRREL_CLAUDE_TOKEN:-}" ]; then row "Claude token" set; fi
    row "Setup page" "$(needs_setup && echo "yes: the install ends with its address and key" || echo "no: login and allowed users are given")"
    if [ -n "${SQUIRREL_AZURE_SPEECH_KEY:-}" ]; then row "Azure Speech key" set; fi
    case "$var_backup" in
        y | Y | yes) row "Backup job" "daily at $var_backup_schedule on $var_backup_storage" ;;
        *) row "Backup job" "none" ;;
    esac
}

# Nothing is created before this. --yes skips the question; without a terminal, start has asked for --yes.
confirm() {
    local answer
    if [ "$ASSUME_YES" = 1 ] || [ ! -t 0 ]; then return 0; fi
    read -r -p "Continue? [y/N]: " answer || cancel
    case "$answer" in
        y | Y | yes) ;;
        *) cancel ;;
    esac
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
    local net="name=eth0,bridge=$var_bridge,ip=$var_net" tags="$var_tags" i
    # find_squirrel knows a stopped container only by this tag.
    has_squirrel_tag "$tags" || tags="$tags;squirrel"
    if [ -n "$var_gateway" ]; then net="$net,gw=$var_gateway"; fi
    if [ -z "$var_ctid" ]; then
        if [ "$DRY_RUN" = 1 ]; then pve pvesh get /cluster/nextid; var_ctid="<ctid>"; else var_ctid="$(pvesh get /cluster/nextid)"; fi
    fi
    CTID="$var_ctid"
    msg "Creating LXC $CTID ($var_cpu CPU, $var_ram MB RAM, $var_disk GB disk, unprivileged=$var_unprivileged, no nesting)"
    pve pct create "$CTID" "$var_template_storage:vztmpl/$TEMPLATE" \
        --hostname "$var_hostname" --cores "$var_cpu" --memory "$var_ram" --swap "$var_swap" \
        --rootfs "$var_storage:$var_disk" --net0 "$net" --unprivileged "$var_unprivileged" --features nesting=0 \
        --ostype ubuntu --onboot 1 --timezone host --tags "$tags"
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

# Update (D132): squirrel-update in the container gets, checks and installs the release. Nothing is written in the
# container before the operator confirms, and nothing at all when it already has the release.
update_container() {
    local old="" version
    if [ "$DRY_RUN" = 1 ]; then
        pve pct exec "$CTID" -- test -e /opt/squirrel/current
    else
        pct exec "$CTID" -- test -e /opt/squirrel/current </dev/null \
            || die "LXC $CTID has no Squirrel (/opt/squirrel/current): check the id, and that the container runs"
        old="$(release_of "$CTID")" || old=""
    fi
    NEW_TAG="$TAG"
    if [ -n "$TARBALL" ]; then
        version="$(tar -xzf "$TARBALL" -O VERSION 2>/dev/null)" || die "$TARBALL has no VERSION file"
        [[ "$version" =~ ^[A-Za-z0-9._+-]+$ ]] || die "$TARBALL has an invalid VERSION file"
        NEW_TAG="v$version"
    fi
    if [ -z "$NEW_TAG" ]; then NEW_TAG="$(latest_tag)"; fi
    if [ "v$old" = "$NEW_TAG" ]; then
        msg "$APP $NEW_TAG is already the current release in LXC $CTID: nothing to do"
        return 0
    fi
    msg "Updating $APP in LXC $CTID: ${old:+v}${old:-unknown} -> $NEW_TAG"
    confirm
    safe_update "$NEW_TAG"
}

# Exit 0 of wait-quiet: no job runs. 1: still busy. Else the check failed. Both stop the update.
wait_quiet() {
    local rc=0
    grep -q 'wait-quiet)' "$WORK/squirrel.sh" 2>/dev/null || return 0 # safe_update has warned
    pve pct exec "$CTID" -- bash "$PUSHED_DIR/squirrel.sh" wait-quiet "$1" </dev/null || rc=$?
    case "$rc" in
        0) ;;
        1) die "LXC $CTID is still busy: not updated. Run the update again when the jobs are done" ;;
        *) die "cannot check the job queue of LXC $CTID (see above): not updated" ;;
    esac
}

# What to do after an update that failed or was interrupted.
release_guidance() {
    echo "The update of LXC $CTID to $NEW_TAG failed or was interrupted. Check which release runs and that it is healthy"
    echo "(after a failure squirrel-update switches back to the old release by itself):"
    echo "    pct exec $CTID -- /usr/local/bin/squirrel-status"
    if [ -n "$SNAPSHOT" ]; then
        echo "If Squirrel is healthy, delete the snapshot:"
        echo "    pct delsnapshot $CTID $SNAPSHOT"
        echo "If not, go back to the container as it was before the update (what was saved since then is lost):"
        echo "    pct rollback $CTID $SNAPSHOT && pct start $CTID"
    else
        echo "There is no snapshot. The database backup from before the update is in /var/backups/squirrel in the container."
    fi
}

# INT or TERM during an update: interrupted <exit status>.
interrupted() {
    trap '' INT TERM
    if [ "$UPDATING" = 2 ]; then
        echo "Interrupted: the update succeeded, $APP $NEW_TAG runs in LXC $CTID." >&2
        if [ -n "$SNAPSHOT" ]; then echo "If 'pct listsnapshot $CTID' shows it, delete the snapshot: pct delsnapshot $CTID $SNAPSHOT" >&2; fi
    elif [ "$UPDATING" = 1 ]; then
        release_guidance >&2
    else
        echo "Interrupted: the update did not start." >&2
        if [ -n "$SNAPSHOT" ]; then echo "If 'pct listsnapshot $CTID' shows it, delete the snapshot: pct delsnapshot $CTID $SNAPSHOT" >&2; fi
    fi
    exit "$1"
}

# safe_update <new tag>: quiet wait, backup, quiet check, snapshot, update. The wait-quiet command comes with the install
# scripts of the new release (get_scripts), because the installed release can be too old to have it. A local tarball
# also updates a host without internet: when the scripts cannot be fetched, the update goes on without the wait.
safe_update() {
    local dir=/root/squirrel-update name
    TAG="$1"
    if [ -z "$TARBALL" ]; then
        get_scripts
    elif ! (get_scripts); then # in a subshell, so its die does not stop the update
        rm -f "$WORK/squirrel.sh"
    fi
    trap 'interrupted 130' INT
    trap 'interrupted 143' TERM
    PUSHED_DIR="$dir"
    pve pct exec "$CTID" -- mkdir -p -m 0700 "$dir" </dev/null
    if [ -f "$WORK/squirrel.sh" ]; then pve pct push "$CTID" "$WORK/squirrel.sh" "$dir/squirrel.sh" --perms 0700; fi
    RELEASE_ARGS=(--version "$1")
    if [ -n "$TARBALL" ]; then push_tarball "$dir"; fi
    if [ "$SKIP_PROVENANCE" = 1 ]; then RELEASE_ARGS+=(--skip-provenance); fi

    if [ ! -f "$WORK/squirrel.sh" ]; then
        echo "warning: no install scripts of $1: the update does not wait for running jobs" >&2
    elif grep -q 'wait-quiet)' "$WORK/squirrel.sh"; then
        msg "Waiting up to 500 s until no job runs"
    else
        echo "warning: $1 has no wait-quiet command: the update does not wait for running jobs" >&2
    fi
    wait_quiet 500
    msg "Backing up the database"
    pve pct exec "$CTID" -- /usr/local/bin/squirrel-backup </dev/null || die "the backup in LXC $CTID failed: not updated"
    wait_quiet 0

    name="squirrel_$(date +%Y%m%d%H%M%S)"
    SNAPSHOT="$name"
    msg "Taking the snapshot $name"
    if ! pve pct snapshot "$CTID" "$name" </dev/null 2>"$WORK/snapshot.err"; then
        cat "$WORK/snapshot.err" >&2
        SNAPSHOT=""
        # The text of PVE::AbstractConfig. Any other failure (a locked container, a full storage) stops the update.
        grep -q 'snapshot feature is not available' "$WORK/snapshot.err" || die "cannot take a snapshot of LXC $CTID (see above): not updated"
        echo "warning: the storage of LXC $CTID has no snapshots: going on, the database backup exists" >&2
    fi

    UPDATING=1
    PUSHED_DIR="" # from here the container removes the folder itself
    # shellcheck disable=SC2016 # $1, $@ and $? expand in the container's sh
    if ! pve pct exec "$CTID" -- sh -c 'dir="$1"; shift; /usr/local/bin/squirrel-update "$@"; rc=$?; rm -rf "$dir"; exit $rc' \
        sh "$dir" "${RELEASE_ARGS[@]}" </dev/null; then
        release_guidance >&2
        exit 1
    fi
    UPDATING=2
    if [ -n "$SNAPSHOT" ]; then
        pve pct delsnapshot "$CTID" "$SNAPSHOT" </dev/null \
            || echo "warning: the snapshot stays. Delete it: pct delsnapshot $CTID $SNAPSHOT" >&2
    fi
    trap - INT TERM
    msg "$APP $1 runs in LXC $CTID"
}

# A Proxmox backup job for the container (D37). The backups hold secrets: keep them on trusted storage.
backup_job() {
    case "$var_backup" in
        y | Y | yes)
            pve pvesh create /cluster/backup --vmid "$CTID" --schedule "$var_backup_schedule" --storage "$var_backup_storage" \
                --mode snapshot --compress zstd --prune-backups "keep-daily=7,keep-weekly=4" --enabled 1 --comment "$APP LXC $CTID" ;;
        *) echo "No backup job. Create one later in Datacenter > Backup (D37)." ;;
    esac
}

start() {
    if [ -z "$UPDATE_CTID" ] && [ ! -t 0 ]; then
        check_env
        check_required
    fi
    [ "$DRY_RUN" = 1 ] || { command -v pct >/dev/null || die "run this on a Proxmox VE host"; [ "$(id -u)" = 0 ] || die "run as root"; }
    if [ -z "$UPDATE_CTID" ] && [ -t 0 ]; then
        offer_existing
        # squirrel-update takes --version or --from, not both: the tarball is what gets installed.
        if [ -n "$UPDATE_CTID" ] && [ -n "$TARBALL" ]; then TAG=""; fi
    fi
    if [ -n "$UPDATE_CTID" ]; then
        CTID="$UPDATE_CTID"
        update_container
        return
    fi
    if [ -t 0 ]; then check_env; fi
    # Not for an update: without --version, squirrel-update installs the latest release.
    if [ -z "$TAG" ] && [ -n "$TARBALL" ]; then TAG="$(tarball_tag)"; fi
    TAG="${TAG:-$RELEASE_TAG}"
    if [ -z "$TAG" ]; then TAG="$(latest_tag)"; fi
    get_scripts
    ask_config
    summary
    confirm
    select_template
    build_container
    msg "Installing $APP in LXC $CTID"
    install_in_container
    backup_job
    msg "$APP is installed in LXC $CTID. Shell: pct enter $CTID. Status: pct exec $CTID -- /usr/local/bin/squirrel-status"
    echo "    Point nginx at the container address, port ${SQUIRREL_PORT}. See deploy/proxmox/README.md."
    if needs_setup; then
        echo "    Finish in the browser: open the setup address above and enter the key. A new key: pct exec $CTID -- /usr/local/bin/squirrel-setup"
    fi
}

parse_args "$@"
start
