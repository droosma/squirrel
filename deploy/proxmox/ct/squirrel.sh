#!/usr/bin/env bash
# Squirrel: Proxmox VE host script (DESIGN.md D32-D34, D37). Creates an unprivileged Ubuntu 24.04 LXC and installs Squirrel in it.
# Run on the Proxmox host as root. Same UX as the community-scripts ct/*.sh helpers (var_* defaults), but standalone code.
#
#   squirrel.sh [--version <tag>] [--tarball <file>] [--skip-provenance] [--yes] [--dry-run]   create a container and install
#
# It only installs (D876). The update is the command update inside the container. --update changes nothing, names that way
# and exits 1, so that a saved command does not start an install.
#
# The host needs only what a Proxmox VE host has: bash, curl, coreutils, pct, pveam, pvesh and pvesm. No GitHub CLI.
# pveam has no Ubuntu template for arm64: there the script also uses tar, xz and zstd (canonical_template).
# The container gets the release and checks it (INST-1, D55), with the same code as for every update
# (deploy/proxmox/install/squirrel.sh): the .sha256 checksum, the version, and the build provenance with cosign against
# the Sigstore bundle (<file>.sigstore.json) of this repository's release workflow at the release tag.
# A failed check stops the install before any package is installed, so no app runs.
# On a terminal, the script first lists the running containers that have Squirrel, whatever their tags, and the stopped
# ones with the tag squirrel, names how to update each, and offers cancel (default) or a second install. Without a terminal
# there is no menu: an install needs --yes.
# A new install finds its own defaults (find_defaults) and, on a terminal with cursor control of 60 by 18 or more, shows
# them in a menu of its own (guided_install, D895): Install, Change or Cancel. Every other terminal gets text questions and
# "Continue? [y/N]". Both check every value (also one from a variable) and change nothing before the answer. --yes skips
# that question. The menu needs only bash, stty and, when it is there, tput. The host name, the logins, the allowed users and
# the Claude token come from the SQUIRREL_* variables, else the install ends with a setup link for the browser.
# Without --version, an install with --tarball takes the tag from the file name. Without --tarball it takes RELEASE_TAG,
# else the newest GitHub Release.
# Install: the container downloads the GitHub Release with this tag, or gets --tarball (a local
# squirrel-<version>-linux-<x64|arm64>.tar.gz with its .sha256 and .sigstore.json next to it). The two install scripts come
# from the same tag on raw.githubusercontent.com, like this script, or from ../install next to this file.
# --skip-provenance skips only the provenance check, for a tarball that you checked yourself (deploy/proxmox/README.md).
# --dry-run prints every command that changes something instead of running it. It still reads: it lists containers, asks
# pvesh and pvesm to check the answers, and downloads the install scripts.
# The release file squirrel-lxc.sh (deploy/build-ct.sh) is this script with its release tag in RELEASE_TAG.
set -euo pipefail

APP="Squirrel"
var_tags="${var_tags:-squirrel}"
var_cpu="${var_cpu:-2}"
var_ram="${var_ram:-3072}"
var_swap="${var_swap:-1024}"
var_disk="${var_disk:-16}"
var_os="${var_os:-ubuntu}"
var_version="${var_version:-24.04}"
var_unprivileged="${var_unprivileged:-1}"
var_hostname="${var_hostname:-squirrel}"
var_ctid="${var_ctid:-}"                          # empty: the next free id
var_storage="${var_storage:-}"                    # root disk; empty: local-lvm, else the storage with the most room
var_template_storage="${var_template_storage:-local}"
var_bridge="${var_bridge:-vmbr0}"
var_net="${var_net:-}"                            # dhcp (default) or a static address, for example 192.168.1.50/24
var_gateway="${var_gateway:-}"
var_backup="${var_backup:-ask}"                   # yes | no | ask: a vzdump job for the container (D37)
var_backup_storage="${var_backup_storage:-}"     # empty: a Proxmox Backup Server storage, else local
var_backup_schedule="${var_backup_schedule:-03:00}"
SQUIRREL_REPO="${SQUIRREL_REPO:-droosma/squirrel}"
RELEASE_TAG=""   # build-ct.sh writes the tag here in the release file; empty in the repository

DRY_RUN=0
ASSUME_YES=0
SKIP_PROVENANCE=0
TARBALL=""
TAG=""
WORK="$(mktemp -d)"
UI_OPEN=0      # the menu owns the terminal
UI_RESIZED=0
UI_READING=0   # bash read puts the terminal back after a trap: a signal waits until the read is over
UI_SIGNAL=""
UI_ESC_WAIT=0.7   # an arrow key can arrive in parts on a slow line
CHANGING=0     # the host is being changed
PROGRESS=0     # the output goes to the log
CTID=""
LOG=""
TICKER=""
END_TEXT=""    # set when the install is done: leaving then prints it
BACKUP_MISSING=0
TEXT_LOG=""

# tint <SGR> <text>: the text in that colour, plain with NO_COLOR.
tint() { if [ -n "${NO_COLOR:-}" ]; then printf '%s' "$2"; else printf '\e[%sm%s\e[0m' "$1" "$2"; fi; }
msg() { echo "$(tint "1;32" "==>") $*"; }
die() {
    if [ "$PROGRESS" != 1 ]; then ui_close; fi
    echo "$(tint "1;31" "error:") $*" >&2
    exit 1
}

# Runs a Proxmox command, or prints it with --dry-run.
pve() {
    if [ "$DRY_RUN" = 1 ]; then
        printf '+'
        printf ' %q' "$@"
        printf '\n'
    else
        LC_ALL=C.UTF-8 "$@"
    fi
}

usage() {
    echo "usage: squirrel.sh [--version <tag>] [--tarball <file>] [--skip-provenance] [--yes] [--dry-run]"
    echo "Overrides: var_cpu var_ram var_disk var_version var_storage var_bridge var_net var_gateway var_ctid var_backup ..."
    exit "${1:-0}"
}

# How to update the Squirrel in container <ctid>. A release from before the command update has only squirrel-update.
update_help() {
    echo "Update Squirrel inside its container:  pct enter $1   then type: update"
    echo "Command not found? When no job runs, type once:  /usr/local/bin/squirrel-backup   then: /usr/local/bin/squirrel-update"
}

parse_args() {
    local update_ctid=""
    while [ $# -gt 0 ]; do
        case "$1" in
            --dry-run) DRY_RUN=1; shift ;;
            --yes) ASSUME_YES=1; shift ;;
            --skip-provenance) SKIP_PROVENANCE=1; shift ;;
            --tarball) TARBALL="${2:?--tarball needs a file}"; shift 2 ;;
            --version) TAG="${2:?--version needs a tag}"; shift 2 ;;
            --update) update_ctid="${2:?--update needs a container id}"; shift 2 ;;
            -h | --help) usage ;;
            *) echo "unknown option: $1" >&2; usage 1 ;;
        esac
    done
    if [ -n "$update_ctid" ]; then
        update_help "$update_ctid"
        exit 1
    fi
    [ "$var_os" = ubuntu ] || die "var_os must be ubuntu (D87)"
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

# github_head <url> [curl options]: a HEAD request, no request to the GitHub API (#1176). Sets HTTP_STATUS and writes the
# headers to $WORK/headers. It stops the script when GitHub gives no answer or refuses. Call it without $(...).
github_head() {
    local url="$1" wait minutes again="later"
    shift
    HTTP_STATUS="$(curl -sSI --max-time 30 -o "$WORK/headers" -w '%{http_code}' "$@" "$url")" \
        || die "no answer from $url: try again later. Nothing was made on this host"
    case "$HTTP_STATUS" in
        403 | 429)
            wait="$(sed -n 's/^retry-after: *\([0-9]\{1,6\}\)\r*$/\1/Ip' "$WORK/headers" | tail -n 1)"
            if [ -n "$wait" ]; then
                minutes=$(((10#$wait + 59) / 60))
                again="in $minutes minutes"
                if [ "$minutes" -le 1 ]; then again="in 1 minute"; fi
            fi
            die "GitHub refused the request (HTTP $HTTP_STATUS): this address made too many requests. Try again $again. Nothing was made on this host" ;;
    esac
}

# Sets TAG from the redirect of releases/latest to the page of the newest release.
find_latest_tag() {
    local url="https://github.com/$SQUIRREL_REPO/releases/latest"
    github_head "$url"
    TAG="$(sed -n 's|^location: .*/releases/tag/\(v[0-9]\{1,9\}\.[0-9]\{1,9\}\.[0-9]\{1,9\}\)\r*$|\1|Ip' "$WORK/headers")"
    [ -n "$TAG" ] || die "$url names no release (HTTP $HTTP_STATUS): give --version <tag>. Nothing was made on this host"
}

# Before anything is made on the host: GitHub gives the release file for this processor.
check_release() {
    local rid url
    case "$(uname -m)" in
        x86_64) rid=linux-x64 ;;
        aarch64 | arm64) rid=linux-arm64 ;;
        *) die "no Squirrel release for $(uname -m)" ;;
    esac
    url="https://github.com/$SQUIRREL_REPO/releases/download/$TAG/squirrel-${TAG#v}-$rid.tar.gz"
    if [ "$DRY_RUN" = 1 ]; then pve curl -fsSIL "$url"; return; fi
    github_head "$url" -L
    case "$HTTP_STATUS" in
        200) ;;
        404) die "release $TAG has no file for $rid (HTTP 404), or there is no release $TAG. Nothing was made on this host" ;;
        *) die "cannot get $url (HTTP $HTTP_STATUS). Nothing was made on this host" ;;
    esac
}

# The release in a running container, without the leading v.
release_of() { pct exec "$1" -- cat /opt/squirrel/current/VERSION </dev/null | tr -cd 'A-Za-z0-9._+-'; }

# has_squirrel_tag <tags>: the tags, separated by ; , or a space, hold squirrel.
has_squirrel_tag() { [[ ";${1//[, ]/;};" == *";squirrel;"* ]]; }

# One line "<ctid> <name> <release>" per running container with /opt/squirrel/current. Its tags do not matter.
# A stopped container with the tag cannot be checked: its release is "stopped".
# Each pct call reads /dev/null: pct exec would take the answers that the operator types.
find_squirrel() {
    local list ctid status name tags release
    command -v pct >/dev/null || return 0 # --dry-run on a machine without Proxmox
    list="$(pct list </dev/null)" || die "pct list failed"
    while read -r ctid status name; do
        if [ "$status" != running ]; then
            tags="$(pct config "$ctid" </dev/null | sed -n 's/^tags: *//p')" || continue
            if has_squirrel_tag "$tags"; then echo "$ctid $name stopped"; fi
            continue
        fi
        pct exec "$ctid" -- test -e /opt/squirrel/current </dev/null || continue
        release="$(release_of "$ctid")" || release=""
        echo "$ctid $name ${release:+v}${release:-unknown}"
    done < <(awk 'NR > 1 {print $1, $2, $NF}' <<<"$list") # the Lock column can be empty: the name is the last one
}

cancel() { ui_close; msg "Cancelled: nothing changed"; exit 0; }

# Names every Squirrel that is already on this host and how to update it. Returns for a second install, or exits 0.
offer_existing() {
    local found
    found="$(find_squirrel)"
    [ -n "$found" ] || return 0
    if ui_capable; then offer_existing_menu "$found"; return 0; fi
    list_existing "$found"
    local answer
    while :; do
        read -r -p "[1] cancel, [2] install a second Squirrel (Enter: 1): " answer || cancel
        case "$answer" in
            "" | 1) cancel ;;
            2) return 0 ;;
        esac
    done
}

list_existing() {
    local ctid name release
    msg "$APP is already on this host:"
    while read -r ctid name release; do
        if [ "$release" = stopped ]; then
            echo "    LXC $ctid  $name  stopped, with the tag squirrel. Start it first:  pct start $ctid"
        else
            echo "    LXC $ctid  $name  $release"
        fi
        update_help "$ctid"
    done <<<"$1"
}

offer_existing_menu() {
    local ctid name release
    ui_open
    UI_BODY=()
    UI_NOTES=("Update one inside its container: pct enter <id>, then type: update")
    while read -r ctid name release; do
        if [ "$release" = stopped ]; then release="stopped: pct start $ctid"; fi
        UI_BODY+=("LXC $ctid  $name  $release")
    done <<<"$1"
    ui_menu "$APP is already on this host" 0 "Cancel" "Install a second Squirrel" || UI_CHOICE=0
    if [ "$UI_CHOICE" = 0 ]; then
        ui_close
        list_existing "$1"
        cancel
    fi
    ui_close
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
    if [ -n "${SQUIRREL_MS_CLIENT_ID:-}" ] && [ -z "${SQUIRREL_MS_CLIENT_SECRET:-}" ]; then missing+=(SQUIRREL_MS_CLIENT_SECRET); fi
    if [ -n "${SQUIRREL_GH_CLIENT_ID:-}" ] && [ -z "${SQUIRREL_GH_CLIENT_SECRET:-}" ]; then missing+=(SQUIRREL_GH_CLIENT_SECRET); fi
    if [ "${var_net:-dhcp}" != dhcp ] && [ -z "$var_gateway" ]; then missing+=(var_gateway); fi
    # --dry-run changes nothing, so it needs no --yes.
    if [ "$ASSUME_YES" = 0 ] && [ "$DRY_RUN" = 0 ]; then
        missing+=(--yes)
        die "no terminal: give --yes to install a new container. Missing: ${missing[*]}"
    fi
    [ "${#missing[@]}" = 0 ] || die "no terminal: set the missing variables. Missing: ${missing[*]}"
}

# The active storages that can hold a container disk, with their free space. pvesm gives KiB.
find_storages() {
    STORAGES=""
    command -v pvesm >/dev/null || return 0
    STORAGES="$(pvesm status --content rootdir </dev/null | awk 'NR > 1 && $3 == "active" {print $1, $6}')" || die "pvesm status failed"
    [ -n "$STORAGES" ] || die "no active storage for containers: enable the content 'Container' on a storage"
}

# The storages with room for the disk of $1 GB.
roomy_storages() { awk -v need="$1" '$2 >= need * 1048576' <<<"$STORAGES"; }

# local-lvm, else the storage with the most free space. Without Proxmox: local-lvm.
default_storage() {
    local roomy
    if [ -z "$STORAGES" ]; then echo local-lvm; return; fi
    roomy="$(roomy_storages "$var_disk")"
    [ -n "$roomy" ] || return 1
    if grep -q '^local-lvm ' <<<"$roomy"; then echo local-lvm; else sort -k2,2 -rn <<<"$roomy" | awk 'NR == 1 {print $1}'; fi
}

gb() { awk -v kib="$1" 'BEGIN {printf "%.1f GB", kib / 1048576}'; }

# A typed storage must also have room. One from a variable wins, as long as it is active.
valid_roomy_storage() {
    valid_storage "$1" || return 1
    [ -z "$STORAGES" ] || roomy_storages "$var_disk" | grep -q "^$1 " || reason "has less than $var_disk GB free"
}

choose_storage() {
    local default check=valid_roomy_storage
    if [ -n "$var_storage" ]; then
        check=valid_storage
        default="$var_storage"
    else
        default="$(default_storage)" || die "no active storage for containers has $var_disk GB free: free some space, or set var_disk. Nothing changed"
        if [ -n "$STORAGES" ] && [ -t 0 ]; then
            echo "Storages for the container disk:"
            roomy_storages "$var_disk" | while read -r name kib; do printf '    %s  %s free\n' "$name" "$(gb "$kib")"; done
        fi
    fi
    prompt_valid var_storage "Storage" "$default" "$check"
}

# The active storages for backups: "<name> <type>" per line.
find_backup_storages() {
    BACKUP_STORAGES=""
    command -v pvesm >/dev/null || return 0
    BACKUP_STORAGES="$(pvesm status --content backup </dev/null | awk 'NR > 1 && $3 == "active" {print $1, $2}')" || die "pvesm status failed"
}

# A backup of an old guest with this id would mix with the new ones. An unreadable storage is named.
has_backups() {
    local name list
    while read -r name _; do
        [ -n "$name" ] || continue
        if ! list="$(pvesm list "$name" --content backup --vmid "$1" </dev/null 2>/dev/null)"; then
            UNREAD="$name"
            continue
        fi
        awk 'NR > 1 && $1 ~ /:/ {found = 1} END {exit !found}' <<<"$list" && return 0
    done <<<"$BACKUP_STORAGES"
    return 1
}

# Sets NEXT_ID: the next free id without backups. SKIPPED lists the free ids that have backups.
find_ctid() {
    local id tries=0
    NEXT_ID="" SKIPPED="" UNREAD=""
    command -v pvesh >/dev/null || return 0
    id="$(pvesh get /cluster/nextid </dev/null)" || die "pvesh get /cluster/nextid failed"
    id="${id//\"/}"
    while has_backups "$id"; do
        SKIPPED="${SKIPPED:+$SKIPPED, }$id"
        while :; do
            id=$((id + 1))
            tries=$((tries + 1))
            [ "$tries" -le 1000 ] || die "no free container id without backups: give var_ctid"
            pvesh get /cluster/nextid --vmid "$id" >/dev/null 2>&1 </dev/null && break
        done
    done
    NEXT_ID="$id"
}

# NGINX holds "<address> <ctid> <name>" per running container whose name or tags name nginx.
find_nginx() {
    local list ctid status name config address
    NGINX=()
    command -v pct >/dev/null || return 0
    list="$(timeout 10 pct list </dev/null)" || return 0
    while read -r ctid status name; do
        [ "$status" = running ] || continue
        config="$(timeout 5 pct config "$ctid" </dev/null)" || continue
        [[ "${name,,} $(sed -n 's/^tags: *//p' <<<"${config,,}")" == *nginx* ]] || continue
        address="$(sed -n 's/^net0:.*[ ,]ip=\([0-9.]*\)\/.*/\1/p' <<<"$config")"
        if [ -z "$address" ]; then
            address="$(timeout 5 pct exec "$ctid" -- hostname -I </dev/null 2>/dev/null)" || continue
            address="$(tr ' ' '\n' <<<"$address" | grep -m 1 -E '^[0-9]+(\.[0-9]+){3}$')" || continue
        fi
        valid_ipv4 "$address" >/dev/null || continue
        NGINX+=("$address $ctid $name")
    done < <(awk 'NR > 1 {print $1, $2, $NF}' <<<"$list")
}

# A vzdump job that names its guests one by one does not get the new container.
listed_backup_job() {
    command -v pvesh >/dev/null || return 1
    pvesh get /cluster/backup --output-format json </dev/null 2>/dev/null \
        | sed 's/"[^"]*":{[^{}]*}//g' | tr '}' '\n' | grep '"vmid":' | grep -qv '"enabled":0'
}

# Reads only. Each value that no variable gives gets its default, and a note says where it came from.
find_defaults() {
    local available
    find_storages
    find_backup_storages
    find_ctid
    if [ -t 0 ] && [ -z "${SQUIRREL_NGINX_IP:-}" ]; then find_nginx; else NGINX=(); fi
    if [ "${#NGINX[@]}" = 1 ]; then SQUIRREL_NGINX_IP="${NGINX[0]%% *}"; fi
    PBS="$(awk '$2 == "pbs" {print $1; exit}' <<<"$BACKUP_STORAGES")"
    var_backup_storage="${var_backup_storage:-${PBS:-local}}"
    # Without a terminal, only a variable makes a backup job.
    if [ "$var_backup" = ask ] && [ -t 0 ] && [ -n "$PBS" ]; then BACKUP_DEFAULT=yes; else BACKUP_DEFAULT=no; fi
    AVAILABLE_MB=""
    if command -v free >/dev/null; then
        available="$(free -k 2>/dev/null | awk '$1 == "Mem:" {print $7}')" || available=""
        if [ -n "$available" ]; then AVAILABLE_MB=$((available / 1024)); fi
    fi
    LISTED_JOB=0
    if listed_backup_job; then LISTED_JOB=1; fi
}

# What the operator should know about the proposal. Sets NOTES.
advice() {
    local address="${SQUIRREL_NGINX_IP:-}" found ip ctid name
    NOTES=()
    if [ "$var_net" = dhcp ] || [ -z "$var_net" ]; then NOTES+=("DHCP: reserve the address, nginx needs it to stay."); fi
    if [ -z "$address" ]; then NOTES+=("nginx: the setup page asks for its address."); fi
    for found in "${NGINX[@]}"; do
        read -r ip ctid name <<<"$found"
        if [ "$ip" = "$address" ]; then NOTES+=("nginx: found in LXC $ctid ($name)."); break; fi
    done
    if [ -n "$AVAILABLE_MB" ] && [[ "$var_ram" =~ ^[0-9]+$ ]] && [ "$AVAILABLE_MB" -lt "$var_ram" ]; then
        NOTES+=("This host has $AVAILABLE_MB MB memory available, less than the limit of $var_ram MB.")
    fi
    if [ "$LISTED_JOB" = 1 ]; then NOTES+=("A backup job here names its guests: it does not include Squirrel."); fi
    if [ -n "$var_ctid" ] && has_backups "$var_ctid"; then
        NOTES+=("Id $var_ctid has backups: they mix with the new ones.")
    elif [ -n "$SKIPPED" ]; then
        NOTES+=("Id $SKIPPED is free but has backups, so it is skipped.")
    fi
    if [ -n "$UNREAD" ]; then NOTES+=("The backups on storage $UNREAD could not be read."); fi
}

# check_content NAME CONTENT: the storage in the variable NAME is active and holds CONTENT. Without Proxmox: no check.
check_content() {
    local list
    command -v pvesm >/dev/null || return 0
    list="$(pvesm status --content "$2" </dev/null)" || die "pvesm status failed"
    awk -v name="${!1}" 'NR > 1 && $1 == name && $3 == "active" {found = 1} END {exit !found}' <<<"$list" \
        || die "$1 is not an active storage with the content $2"
}

# Asks for the config on the host, with text questions.
ask_config() {
    msg "Configuration (environment variables with the same names skip the questions)"
    prompt_valid var_ctid "Container id" "$NEXT_ID" valid_ctid
    choose_storage
    check_content var_template_storage vztmpl
    prompt_valid var_net "Network: dhcp or a static address such as 192.168.1.50/24" dhcp valid_net
    # Without a terminal, check_required has asked for the gateway of a static address.
    if [ "$var_net" != dhcp ]; then prompt_valid var_gateway "Gateway" "" valid_ipv4; fi
    prompt_valid SQUIRREL_PORT "App port" 8080 valid_port
    # Only a client id from a variable asks for its secret: everything else is set in the setup page.
    if [ -n "${SQUIRREL_MS_CLIENT_ID:-}" ]; then prompt_valid SQUIRREL_MS_CLIENT_SECRET "Microsoft client secret" "" valid_secret secret; fi
    if [ -n "${SQUIRREL_GH_CLIENT_ID:-}" ]; then prompt_valid SQUIRREL_GH_CLIENT_SECRET "GitHub client secret" "" valid_secret secret; fi
    if [ "$var_backup" = ask ]; then var_backup=""; fi
    prompt_valid var_backup "Daily vzdump backup job ($var_backup_schedule, storage $var_backup_storage): yes or no" "$BACKUP_DEFAULT" valid_backup
    case "$var_backup" in y | Y | yes) check_content var_backup_storage backup ;; esac
}

# The answers file (0600) for squirrel-install.sh.
write_answers() {
    local var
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
    [ -z "${SQUIRREL_NGINX_IP:-}" ] && return 0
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
    row "nginx address" "${SQUIRREL_NGINX_IP:-asked in the setup page}"
    row "App port" "$SQUIRREL_PORT"
    for name in MS:Microsoft GH:GitHub; do
        local id="SQUIRREL_${name%:*}_CLIENT_ID" secret="SQUIRREL_${name%:*}_CLIENT_SECRET"
        if [ -n "${!id:-}" ]; then row "${name#*:} login" "client id ${!id}, secret ${!secret:+set}"; fi
    done
    if [ -n "${SQUIRREL_ALLOWED_USERS:-}" ]; then row "Allowed users" "$SQUIRREL_ALLOWED_USERS"; fi
    row "Media" "${SQUIRREL_MEDIA:-off}"
    if [ -n "${SQUIRREL_CLAUDE_TOKEN:-}" ]; then row "Claude token" set; fi
    row "Setup page" "$(needs_setup && echo "yes: the install ends with its setup link" || echo "no: login and allowed users are given")"
    if [ -n "${SQUIRREL_AZURE_SPEECH_KEY:-}" ]; then row "Azure Speech key" set; fi
    case "$var_backup" in
        y | Y | yes) row "Backup job" "daily at $var_backup_schedule on $var_backup_storage" ;;
        *) row "Backup job" "none" ;;
    esac
    advice
    for name in "${NOTES[@]}"; do echo "    Note: $name"; done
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
    echo "    Proxmox may warn that this systemd needs nesting: Squirrel leaves nesting off on purpose."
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

backup_missing_text() {
    echo "The backup job was not made, the rest is installed. Add it in Datacenter > Backup (D37)."
}

installed_but_backup() {
    [ "$DRY_RUN" = 0 ] || return 0
    touch "$WORK/setup"
    END_TEXT="$(BACKUP_MISSING=1 end_text)"
    CHANGING=0
}

# A Proxmox backup job for the container (D37). The backups hold secrets: keep them on trusted storage.
backup_job() {
    case "$var_backup" in
        y | Y | yes)
            pve pvesh create /cluster/backup --vmid "$CTID" --schedule "$var_backup_schedule" --storage "$var_backup_storage" \
                --mode snapshot --compress zstd --prune-backups "keep-daily=7,keep-weekly=4" --enabled 1 --comment "$APP LXC $CTID" || { BACKUP_MISSING=1; backup_missing_text; } ;;
        *) echo "No backup job. Create one later in Datacenter > Backup (D37)." ;;
    esac
}

# --- The menu (D895): bash, ANSI codes, stty and, when it is there, tput. ---

ui_size() {
    local size
    size="$(stty size 2>/dev/null)" || size="0 0"
    read -r ROWS COLS <<<"$size"
}

# A terminal with cursor control, of 60 by 18 or more.
ui_capable() {
    [ -t 0 ] && [ -t 1 ] || return 1
    case "${TERM:-dumb}" in dumb | unknown) return 1 ;; esac
    if command -v tput >/dev/null; then tput cup 0 0 >/dev/null 2>&1 || return 1; fi
    ui_size
    [ "${COLS:-0}" -ge 60 ] && [ "${ROWS:-0}" -ge 18 ]
}

ui_theme() {
    C_OFF="" C_GREEN="" C_BROWN="" C_MARK="" C_WARN=""
    if [ -z "${NO_COLOR:-}" ]; then
        C_OFF=$'\e[0m' C_GREEN=$'\e[38;5;64m' C_BROWN=$'\e[38;5;130m' C_MARK=$'\e[1;38;5;214m' C_WARN=$'\e[38;5;166m'
    fi
    case "${LC_ALL:-${LC_CTYPE:-${LANG:-}}}" in
        *[Uu][Tt][Ff]-8* | *[Uu][Tt][Ff]8*) B_TL="╭" B_TR="╮" B_BL="╰" B_BR="╯" B_H="─" B_V="│" ;;
        *) B_TL="+" B_TR="+" B_BL="+" B_BR="+" B_H="-" B_V="|" ;;
    esac
}

ui_open() {
    [ "$UI_OPEN" = 0 ] || return 0
    UI_STTY="$(stty -g)"
    UI_OPEN=1
    exec 3>&1 4>&2 5<&0
    ui_theme
    stty -echo -icanon min 1 time 0
    printf '\e[?1049h\e[?25l' >&3
    trap 'UI_RESIZED=1' WINCH
}

# Gives the terminal back as it was. Safe to call twice, and when the terminal is gone.
ui_close() {
    [ "$UI_OPEN" = 1 ] || return 0
    UI_OPEN=0
    ticker_stop
    exec 1>&3 2>&4
    PROGRESS=0
    printf '\e[0m\e[?25h\e[?1049l' 2>/dev/null || true
    stty "$UI_STTY" <&5 2>/dev/null || true
    trap - WINCH
}

# Sets KEY: up, down, enter, esc, back, clear, resize, other or the character.
ui_key() {
    local char next rc
    while :; do
        if [ "$UI_RESIZED" = 1 ]; then UI_RESIZED=0; KEY=resize; return 0; fi
        rc=0
        UI_READING=1
        IFS= read -rsN1 -t 0.5 char || rc=$?
        UI_READING=0
        ui_signals
        [ "$rc" != 0 ] || break
        [ "$rc" -gt 128 ] || leave # no timeout: the keyboard is gone
    done
    case "$char" in
        $'\e')
            KEY=esc
            UI_READING=1
            if IFS= read -rsN1 -t "$UI_ESC_WAIT" next; then
                KEY=other
                if [[ "$next" == "[" || "$next" == O ]]; then
                    while IFS= read -rsN1 -t "$UI_ESC_WAIT" next; do [[ "$next" != [A-Za-z~] ]] || break; done
                    case "$next" in A) KEY=up ;; B) KEY=down ;; esac
                fi
            fi
            UI_READING=0
            ui_signals ;;
        $'\n' | $'\r') KEY=enter ;;
        $'\x7f' | $'\b') KEY=back ;;
        $'\x15') KEY=clear ;;
        *) KEY="$char" ;;
    esac
}

# Keys typed before a screen is there must not choose anything on it.
ui_drain() {
    local char
    UI_READING=1
    while IFS= read -rsN1 -t 0.05 char; do :; done
    UI_READING=0
    ui_signals
}

ui_line() { local text="$1"; printf '%s' "${text:0:COLS-1-${2:-0}}"; } # ui_line <text> [columns before it]

ui_rule() { # ui_rule <left> <right>
    local i line=""
    for ((i = 0; i < COLS - 4; i++)); do line+="$B_H"; done
    printf ' %s%s%s%s%s' "$C_BROWN" "$1" "$line" "$2" "$C_OFF"
}

# The title, with a small squirrel when the screen is high enough.
ui_header() { # ui_header <title> <art: 0|1>
    if [ "$2" = 1 ]; then
        FRAME+=("$C_BROWN   _  (\\_/)$C_OFF")
        FRAME+=("$C_BROWN  ((  (o.o)$C_OFF    $C_GREEN$(ui_line "$1" 16)$C_OFF")
        FRAME+=("$C_BROWN   \\__(\")(\")$C_OFF")
    else
        FRAME+=(" $C_GREEN$(ui_line "$1" 1)$C_OFF")
    fi
}

ui_box() { # ui_box <line...>
    local line width=$((COLS - 6))
    FRAME+=("$(ui_rule "$B_TL" "$B_TR")")
    for line in "$@"; do
        line="${line:0:width}"
        FRAME+=(" $C_BROWN$B_V$C_OFF $line$(printf '%*s' $((width - ${#line})) '') $C_BROWN$B_V$C_OFF")
    done
    FRAME+=("$(ui_rule "$B_BL" "$B_BR")")
}

ui_paint() { # ui_paint <keys>: FRAME, with the keys on the last line.
    local i out=$'\e[H\e[2J'
    for ((i = 0; i < ${#FRAME[@]} && i < ROWS - 1; i++)); do out+="${FRAME[i]}"$'\r\n'; done
    out+=$'\e['"$ROWS;1H $C_GREEN$(ui_line "$1")$C_OFF"
    printf '%s' "$out" >&3
}

# UI_BODY in a box, then UI_NOTES, then the choices with the marked one.
ui_menu_draw() { # ui_menu_draw <title> <marked> <item...>
    local title="$1" mark="$2" note wrapped=() art=0 box=0 used shown first=0 i
    shift 2
    local items=("$@")
    ui_size
    FRAME=()
    for note in "${UI_NOTES[@]}"; do
        while IFS= read -r i; do wrapped+=("$i"); done < <(fold -s -w $((COLS - 4)) <<<"$note")
    done
    used=$((${#UI_BODY[@]} + ${#wrapped[@]} + ${#items[@]} + 2))
    if [ "${#UI_BODY[@]}" -gt 0 ] && [ $((used + 2)) -le "$ROWS" ]; then box=1; used=$((used + 2)); fi
    if [ $((used + 4)) -le "$ROWS" ]; then art=1; used=$((used + 4)); fi
    ui_header "$title" "$art"
    if [ "$box" = 1 ]; then
        ui_box "${UI_BODY[@]}"
    else
        for i in "${UI_BODY[@]}"; do FRAME+=("  $(ui_line "$i")"); done
    fi
    shown=$((ROWS - 1 - ${#FRAME[@]}))
    if [ "${#items[@]}" -lt "$shown" ]; then shown=${#items[@]}; fi
    for i in "${wrapped[@]}"; do
        [ $((${#FRAME[@]} + shown)) -lt $((ROWS - 1)) ] || break
        FRAME+=("  $i")
    done
    if [ $((${#FRAME[@]} + shown)) -lt $((ROWS - 1)) ]; then FRAME+=(""); fi
    shown=$((ROWS - 1 - ${#FRAME[@]}))
    if [ "$mark" -ge "$shown" ]; then first=$((mark - shown + 1)); fi
    for ((i = first; i < ${#items[@]} && i < first + shown; i++)); do
        if [ "$i" = "$mark" ]; then
            FRAME+=(" $C_MARK> $(ui_line "${items[i]}" 3)$C_OFF")
        else
            FRAME+=("   $(ui_line "${items[i]}" 3)")
        fi
    done
    ui_paint "Up/Down or j/k move, letter jumps, Enter ok, Esc cancel"
}

# ui_menu <title> <marked> <item...>: sets UI_CHOICE, or returns 1 for Escape.
ui_menu() {
    local title="$1" mark="$2" i at
    shift 2
    ui_drain
    while :; do
        ui_menu_draw "$title" "$mark" "$@"
        ui_key
        case "$KEY" in
            enter) UI_CHOICE=$mark; return 0 ;;
            esc) return 1 ;;
            up | k) mark=$(((mark + $# - 1) % $#)) ;;
            down | j) mark=$(((mark + 1) % $#)) ;;
            ?)
                for ((i = 1; i <= $#; i++)); do
                    at=$(((mark + i) % $#))
                    local item="${*:at+1:1}"
                    if [ "${item:0:1}" = "${KEY^^}" ] || [ "${item:0:1}" = "${KEY,,}" ]; then mark=$at; break; fi
                done ;;
        esac
    done
}

# ui_input <title> <value> <check> [secret]: UI_NOTES says what to type. A bad value stays with the reason. Sets UI_VALUE, or
# returns 1 for Escape.
ui_input() {
    local title="$1" value="$2" check="$3" why="" shown note
    ui_drain
    while :; do
        ui_size
        FRAME=()
        ui_header "$title" 1
        for note in "${UI_NOTES[@]}"; do
            while IFS= read -r shown; do FRAME+=("  $shown"); done < <(fold -s -w $((COLS - 4)) <<<"$note")
        done
        shown="$value"
        if [ -n "${4:-}" ]; then shown="${value//?/*}"; fi
        if [ "${#shown}" -gt $((COLS - 8)) ]; then shown="${shown: -$((COLS - 8))}"; fi
        ui_box "${shown}_"
        if [ -n "$why" ]; then
            while IFS= read -r shown; do FRAME+=(" $C_WARN$shown$C_OFF"); done < <(fold -s -w $((COLS - 4)) <<<"! $why")
        fi
        ui_paint "Enter ok, Backspace or Ctrl+U erase, Esc cancel"
        ui_key
        case "$KEY" in
            esc) return 1 ;;
            enter)
                if why="$("$check" "$value")"; then UI_VALUE="$value"; return 0; fi ;;
            back) value="${value%?}" why="" ;;
            clear) value="" why="" ;;
            up | down | resize | other) ;;
            *) if [[ "$KEY" == [[:print:]] ]]; then value+="$KEY" why=""; fi ;;
        esac
    done
}

# ui_ask NAME <title> <check> <help> [secret]: a box for the variable NAME. Escape cancels.
ui_ask() {
    UI_NOTES=("$4")
    ui_input "$2" "${!1:-}" "$3" "${5:-}" || cancel
    printf -v "$1" '%s' "$UI_VALUE"
}

ui_pick() { # ui_pick <title> <current> <item...>: the first word of an item is its value. Sets UI_VALUE. Escape cancels.
    local title="$1" current="$2" i=0 mark=0 item
    shift 2
    for item in "$@"; do
        if [ "${item%% *}" = "$current" ]; then mark=$i; fi
        i=$((i + 1))
    done
    UI_BODY=()
    ui_menu "$title" "$mark" "$@" || cancel
    UI_VALUE="${*:UI_CHOICE+1:1}"
    UI_VALUE="${UI_VALUE%% *}"
}

ui_nginx() {
    local found ip ctid name items=()
    if [ "${#NGINX[@]}" -gt 1 ] || { [ "${#NGINX[@]}" = 1 ] && [ "${NGINX[0]%% *}" != "${SQUIRREL_NGINX_IP:-}" ]; }; then
        for found in "${NGINX[@]}"; do
            read -r ip ctid name <<<"$found"
            items+=("$ip  LXC $ctid  $name")
        done
        UI_NOTES=("Only this address can reach Squirrel.")
        ui_pick "Which nginx?" "${SQUIRREL_NGINX_IP:-}" "${items[@]}" "Another address"
        if [ "$UI_VALUE" != Another ]; then SQUIRREL_NGINX_IP="$UI_VALUE"; return; fi
    fi
    local help="The IP address of your nginx. Only this address can reach Squirrel."
    if [ "${#NGINX[@]}" = 0 ]; then help="No nginx container was found on this host. $help"; fi
    ui_ask SQUIRREL_NGINX_IP "nginx address" valid_ipv4 "$help"
}

# Only what cannot be found, before the proposal.
ask_missing() {
    if [ -z "$var_ctid" ]; then var_ctid="$NEXT_ID"; fi
    var_net="${var_net:-dhcp}"
    SQUIRREL_PORT="${SQUIRREL_PORT:-8080}"
    if [ "$var_backup" = ask ]; then var_backup="$BACKUP_DEFAULT"; fi
    case "$var_backup" in y | Y) var_backup=yes ;; n | N) var_backup=no ;; esac
    if [ -z "$var_storage" ]; then
        var_storage="$(default_storage)" || die "no active storage for containers has $var_disk GB free: free some space, or set var_disk. Nothing changed"
    else
        check_valid var_storage "$var_storage" valid_storage
    fi
    if [ -n "$var_ctid" ]; then check_valid var_ctid "$var_ctid" valid_ctid; fi
    if [ "$var_net" != dhcp ] && [ -z "$var_gateway" ]; then ui_ask var_gateway "Gateway" valid_ipv4 "The gateway of $var_net."; fi
    if [ -n "${SQUIRREL_MS_CLIENT_ID:-}" ] && [ -z "${SQUIRREL_MS_CLIENT_SECRET:-}" ]; then
        ui_ask SQUIRREL_MS_CLIENT_SECRET "Microsoft client secret" valid_secret "The secret of the client id that you gave." secret
    fi
    if [ -n "${SQUIRREL_GH_CLIENT_ID:-}" ] && [ -z "${SQUIRREL_GH_CLIENT_SECRET:-}" ]; then
        ui_ask SQUIRREL_GH_CLIENT_SECRET "GitHub client secret" valid_secret "The secret of the client id that you gave." secret
    fi
}

field() { printf '%-13s %s' "$1" "$2"; }

backup_text() {
    case "$var_backup" in
        yes) echo "yes, $var_backup_schedule on $var_backup_storage" ;;
        *) echo "no" ;;
    esac
}

network_text() {
    local net="$var_net"
    [ "$net" != dhcp ] || net="DHCP"
    echo "$net on $var_bridge${var_gateway:+, gw $var_gateway}"
}

proposal() {
    local name id secret
    advice
    UI_NOTES=("${NOTES[@]}")
    UI_BODY=(
        "$(field Container "${var_ctid:-next free}, named $var_hostname")"
        "$(field "CPU, memory" "$var_cpu cores, $var_ram MB, swap $var_swap MB")"
        "$(field Disk "$var_disk GB on $var_storage, template $var_template_storage")"
        "$(field Network "$(network_text)")"
        "$(field nginx "${SQUIRREL_NGINX_IP:-asked in setup}, app port $SQUIRREL_PORT")"
        "$(field "Daily backup" "$(backup_text)")"
        "$(field Release "$TAG")"
    )
    if [ -n "${SQUIRREL_HOSTNAME:-}" ]; then UI_BODY+=("$(field "Public name" "$SQUIRREL_HOSTNAME")"); fi
    for name in MS:Microsoft GH:GitHub; do
        id="SQUIRREL_${name%:*}_CLIENT_ID" secret="SQUIRREL_${name%:*}_CLIENT_SECRET"
        if [ -n "${!id:-}" ]; then UI_BODY+=("$(field "${name#*:}" "client id ${!id}, secret ${!secret:+set}")"); fi
    done
    if [ -n "${SQUIRREL_ALLOWED_USERS:-}" ]; then UI_BODY+=("$(field "Users" "$SQUIRREL_ALLOWED_USERS")"); fi
    if [ -n "${SQUIRREL_MEDIA:-}" ]; then UI_BODY+=("$(field Media "$SQUIRREL_MEDIA")"); fi
    if [ -n "${SQUIRREL_CLAUDE_TOKEN:-}" ]; then UI_BODY+=("$(field "Claude token" set)"); fi
    if [ -n "${SQUIRREL_AZURE_SPEECH_KEY:-}" ]; then UI_BODY+=("$(field "Azure key" set)"); fi
}

valid_disk() {
    valid_count "$1" || return 1
    [ -z "$STORAGES" ] || [ -n "$(roomy_storages "$1")" ] || reason "no storage has $1 GB free"
}

change_disk() {
    ui_ask var_disk "Disk" valid_disk "The size of the root disk in GB."
    [ -z "$STORAGES" ] || roomy_storages "$var_disk" | grep -q "^$var_storage " || var_storage="$(default_storage)"
}

change_storage() {
    local name kib items=()
    while read -r name kib; do
        if [ -n "$name" ]; then items+=("$name  $(gb "$kib") free"); fi
    done <<<"$(roomy_storages "$var_disk")"
    if [ "${#items[@]}" = 0 ]; then return; fi
    UI_NOTES=("Storages with $var_disk GB or more free.")
    ui_pick "Storage" "$var_storage" "${items[@]}"
    var_storage="$UI_VALUE"
}

change_templates() {
    local items=()
    command -v pvesm >/dev/null || return 0
    mapfile -t items < <(pvesm status --content vztmpl </dev/null | awk 'NR > 1 && $3 == "active" {print $1}')
    if [ "${#items[@]}" = 0 ]; then return; fi
    UI_NOTES=("The storage for the Ubuntu template.")
    ui_pick "Template storage" "$var_template_storage" "${items[@]}"
    var_template_storage="$UI_VALUE"
}

change_network() {
    ui_ask var_net "Network" valid_net "dhcp, or a static address with its prefix such as 192.168.1.50/24."
    if [ "$var_net" = dhcp ]; then var_gateway=""; else ui_ask var_gateway "Gateway" valid_ipv4 "The gateway of $var_net."; fi
}

change_backup() {
    UI_NOTES=("A vzdump job for this container, every day. The backups hold secrets.")
    ui_pick "Daily backup" "$var_backup" yes no
    var_backup="$UI_VALUE"
    if [ "$var_backup" = yes ] && [ -n "$BACKUP_STORAGES" ] && ! grep -q "^$var_backup_storage " <<<"$BACKUP_STORAGES"; then
        var_backup_storage="${BACKUP_STORAGES%% *}"
    fi
}

change_backup_storage() {
    local items=()
    if [ -z "$BACKUP_STORAGES" ]; then return; fi
    mapfile -t items <<<"$BACKUP_STORAGES"
    UI_NOTES=("The storage for the backups.")
    ui_pick "Backup storage" "$var_backup_storage" "${items[@]}"
    var_backup_storage="$UI_VALUE"
}

# The list of values: change one and come back, until Back.
change_values() {
    local mark=0 items
    while :; do
        items=(
            "$(field "Container id" "$var_ctid")"
            "$(field "Name" "$var_hostname")"
            "$(field "Disk" "$var_disk GB")"
            "$(field "Storage" "$var_storage")"
            "$(field "Templates" "$var_template_storage")"
            "$(field "Memory" "$var_ram MB")"
            "$(field "Swap" "$var_swap MB")"
            "$(field "CPU" "$var_cpu cores")"
            "$(field "Network" "$var_net")"
            "$(field "Bridge" "$var_bridge")"
            "$(field "nginx" "${SQUIRREL_NGINX_IP:-asked in setup}")"
            "$(field "Port" "$SQUIRREL_PORT")"
            "$(field "Daily backup" "$var_backup")"
            "$(field "Backup on" "$var_backup_storage")"
            "$(field "Time" "$var_backup_schedule")"
            "Back"
        )
        UI_BODY=() UI_NOTES=()
        ui_menu "Change" "$mark" "${items[@]}" || cancel
        mark=$UI_CHOICE
        case "$mark" in
            0) ui_ask var_ctid "Container id" valid_ctid "A number of 100 or more that no VM or container has." ;;
            1) ui_ask var_hostname "Name" valid_host "The host name of the container." ;;
            2) change_disk ;;
            3) change_storage ;;
            4) change_templates ;;
            5) ui_ask var_ram "Memory" valid_count "In MB. Claude Code and PostgreSQL share it." ;;
            6) ui_ask var_swap "Swap" valid_swap "In MB." ;;
            7) ui_ask var_cpu "CPU" valid_count "The number of cores." ;;
            8) change_network ;;
            9) ui_ask var_bridge "Bridge" valid_bridge "The network bridge of this host." ;;
            10) ui_nginx ;;
            11) ui_ask SQUIRREL_PORT "Port" valid_port "The port that nginx connects to." ;;
            12) change_backup ;;
            13) change_backup_storage ;;
            14) ui_ask var_backup_schedule "Backup time" valid_schedule "A Proxmox schedule such as 03:00 or sat 02:00." ;;
            *) return 0 ;;
        esac
    done
}

review() {
    while :; do
        proposal
        ui_menu "Install Squirrel: a new container with these values" 0 "Install" "Change" "Cancel" || cancel
        case "$UI_CHOICE" in
            0) return 0 ;;
            1) change_values ;;
            *) cancel ;;
        esac
    done
}

# --- Progress (screen 4): the output goes to the log, the screen shows the steps. ---

progress_draw() { # progress_draw <number of the step that runs>
    local i mark
    ui_size
    FRAME=()
    ui_header "Installing Squirrel in LXC ${CTID:-$var_ctid}" 1
    FRAME+=("")
    for i in "${!STEPS[@]}"; do
        if [ "$i" -lt "$1" ]; then mark="[done]"; elif [ "$i" = "$1" ]; then mark="[ >> ]"; else mark="[    ]"; fi
        FRAME+=("  $mark ${STEPS[i]}")
    done
    FRAME+=("" "  Log: $LOG" "")
    ui_paint "This takes some minutes. Ctrl+C stops."
}

ticker_start() {
    local row=$((${#FRAME[@]} + 1))
    (
        while sleep 1; do
            line="$(sed 's/\x1b\[[0-9;]*[A-Za-z]//g' "$LOG" | grep -a '^==> ' | tail -n 1 | tr -cd '[:print:]')" || line=""
            printf '\e[%d;1H\e[2K  %s' "$row" "${line:0:COLS-4}" >&3
        done
    ) &
    TICKER=$!
}

ticker_stop() {
    [ -n "$TICKER" ] || return 0
    kill -KILL "$TICKER" 2>/dev/null || true
    wait "$TICKER" 2>/dev/null || true
    TICKER=""
}

step() { # step <number> <command...>
    local number="$1"; shift
    ticker_stop
    progress_draw "$number"
    ticker_start
    "$@" </dev/null
}

# Keeps the lines with the setup address and key for the last screen. The key does not go to the log.
keep_key() { # keep_key [fd that gets each line as it is]
    local line key
    local -a keys=()
    while IFS= read -r line || [ -n "$line" ]; do
        line="${line%$'\r'}"
        if [ -n "${1:-}" ]; then printf '%s\n' "$line" >&"$1" || true; fi
        case "$line" in *"#key="* | *"Address: "* | *"Key: "* | *"link works"*) printf '%s\n' "$line" >> "$WORK/setup" ;; esac
        if [[ "$line" =~ (#key=|Key:\ +)([A-Za-z0-9_-]+) ]]; then keys+=("${BASH_REMATCH[2]}"); fi
        for key in "${keys[@]}"; do
            line="${line//"$key"/(the setup key)}"
        done
        case "$line" in
            *warning:* | *error:* | *WARN*) printf '%s\n' "$line" ;;
            *"#key="* | *"Key: "*) echo "    (the setup key is not written to the log)" ;;
            *) printf '%s\n' "$line" ;;
        esac
    done
}

install_keeping_key() { install_in_container 2>&1 | keep_key; }

remove_help() {
    if [ -n "$CTID" ]; then echo "Look inside with 'pct enter $CTID', or remove the container with 'pct stop $CTID; pct destroy $CTID'"; fi
}

failed() { # failed <what>: after the menu closed, the last lines of the log and the way back.
    echo "$1. The last lines of $LOG:"
    tail -n 15 "$LOG" | sed 's/^/    /'
    remove_help
}

install_with_progress() {
    new_log
    STEPS=("Get the Ubuntu template" "Create and start the container" "Install Squirrel in it" "Set the backup job")
    CHANGING=1 PROGRESS=1
    exec >>"$LOG" 2>&1
    step 0 select_template
    step 1 build_container
    step 2 install_keeping_key
    case "$var_backup" in y | Y | yes) installed_but_backup ;; esac
    step 3 backup_job
    ticker_stop
    exec 1>&3 2>&4
    PROGRESS=0 CHANGING=0
}

new_log() {
    LOG="$(mktemp "${TMPDIR:-/tmp}/squirrel-install-XXXXXX.log")"
    : > "$WORK/setup"
}

text_log_start() {
    new_log
    exec 6>&1 7>&2
    exec > >(trap '' INT HUP; keep_key 6 >> "$LOG") 2>&1
    TEXT_LOG=$!
}

text_log_stop() {
    [ -n "$TEXT_LOG" ] || return 0
    exec 1>&6 2>&7
    wait "$TEXT_LOG" || true
    TEXT_LOG=""
}

verdict() {
    local extra=""
    if [ "$BACKUP_MISSING" = 1 ]; then extra="$(backup_missing_text)"; fi
    bash "$WORK/squirrel.sh" verdict Installed "$LOG" 0 "$extra" 2>/dev/null && return
    if [ -n "$extra" ]; then echo "$extra"; fi
    echo "The messages of the install could not be read: look in the log."
    echo "Log: $LOG"
}

# The setup link, large and alone. Without a link (an installer before #896): the address and the key.
setup_link_text() {
    local link
    link="$(grep -o 'https\?://[^ ]*#key=[^ ]*' "$WORK/setup" | tail -n 1)" || link=""
    if [ -n "$link" ]; then
        echo "Open this link to set it up:"
        echo
        echo "$link"
        echo
        grep 'link works' "$WORK/setup" | sed 's/^ *//' || true
    elif grep -q 'Key: ' "$WORK/setup"; then
        echo "Open the address and enter the key to set it up:"
        echo
        sed -n 's/^ *\(Address:\|Key:\) */\1 /p' "$WORK/setup"
        echo
    fi
}

end_text() {
    echo "$APP is installed in LXC $CTID."
    echo
    verdict
    echo
    setup_link_text
    echo "Point nginx at the container address, port $SQUIRREL_PORT."
    echo "Update later:  pct enter $CTID   then type: update"
}

# Closes the menu. After an install, the last screen is printed again in the normal screen.
leave() {
    [ -n "$END_TEXT" ] || cancel
    ui_close
    printf '\n%s\n' "$END_TEXT"
    exit 0
}

end_screen() {
    END_TEXT="$(end_text)"
    if [ "$ASSUME_YES" = 0 ]; then
        ui_drain
        while :; do
            ui_size
            printf '\e[H\e[2J%s%s%s\r\n\r\n' "$C_GREEN" "Done" "$C_OFF" >&3
            printf '%s\n' "$END_TEXT" >&3
            printf '\r\nEnter closes this screen.' >&3
            ui_key
            case "$KEY" in enter | esc) break ;; esac
        done
    fi
    leave
}

run_install() {
    select_template
    build_container
    msg "Installing $APP in LXC $CTID"
    install_in_container
    case "$var_backup" in y | Y | yes) installed_but_backup ;; esac
    backup_job
}

guided_install() {
    ui_open
    ask_missing
    if [ "$ASSUME_YES" = 0 ]; then review; fi
    check_content var_template_storage vztmpl
    if [ "$var_backup" = yes ]; then check_content var_backup_storage backup; fi
    write_answers
    if [ "$DRY_RUN" = 1 ]; then
        ui_close
        summary
        run_install
        return
    fi
    install_with_progress
    end_screen
}

text_install() {
    ask_config
    write_answers
    summary
    confirm
    CHANGING=1
    if [ "$DRY_RUN" = 0 ]; then text_log_start; fi
    run_install
    text_log_stop
    msg "$APP is installed in LXC $CTID. Shell: pct enter $CTID. Status: pct exec $CTID -- /usr/local/bin/squirrel-status"
    echo "    Point nginx at the container address, port ${SQUIRREL_PORT}. See deploy/proxmox/README.md."
    if needs_setup; then
        echo "    Finish in the browser: open the setup link above. A new link: pct exec $CTID -- /usr/local/bin/squirrel-setup"
    fi
    update_help "$CTID"
    [ "$DRY_RUN" = 0 ] || return 0
    echo
    verdict
    echo
    setup_link_text
}

# Every way out ends here: the terminal comes back first.
on_exit() {
    local rc=$? menu=$UI_OPEN
    set +e
    ui_close
    text_log_stop
    if [ "$rc" != 0 ] && [ "$menu" = 1 ] && [ "$CHANGING" = 1 ]; then failed "The install failed"; fi
    rm -rf "$WORK"
}

interrupted() {
    local menu=$UI_OPEN
    [ -z "$END_TEXT" ] || leave
    ui_close
    [ "$CHANGING" = 1 ] || cancel
    CHANGING=0
    if [ "$menu" = 1 ]; then failed "Stopped"; else echo "Stopped. $(remove_help)"; fi
    exit 130
}

hung_up() {
    ui_close 2>/dev/null
    exit 129
}

# A signal that arrived during a key read.
ui_signals() {
    case "$UI_SIGNAL" in
        INT) interrupted ;;
        HUP) hung_up ;;
    esac
}

on_signal() { # on_signal <INT or HUP>
    UI_SIGNAL="$1"
    [ "$UI_READING" = 1 ] || ui_signals
}

start() {
    if [ ! -t 0 ]; then
        check_env
        check_required
    fi
    [ "$DRY_RUN" = 1 ] || { command -v pct >/dev/null || die "run this on a Proxmox VE host"; [ "$(id -u)" = 0 ] || die "run as root"; }
    if [ -t 0 ]; then
        offer_existing
        check_env
    fi
    if [ -z "$TAG" ] && [ -n "$TARBALL" ]; then TAG="$(tarball_tag)"; fi
    TAG="${TAG:-$RELEASE_TAG}"
    if [ -z "$TAG" ]; then find_latest_tag; fi
    if [ -z "$TARBALL" ]; then check_release; fi
    get_scripts
    find_defaults
    if ui_capable; then guided_install; else text_install; fi
}

trap on_exit EXIT
trap 'on_signal INT' INT TERM
trap 'on_signal HUP' HUP
parse_args "$@"
# With curl ... | bash, standard input is the script: the keys come from the terminal.
if [ ! -t 0 ] && [ -p /dev/stdin ] && [ -z "${BASH_SOURCE[0]:-}${BASH_EXECUTION_STRING:-}" ] && { : </dev/tty; } 2>/dev/null; then
    start </dev/tty
else
    start
fi
