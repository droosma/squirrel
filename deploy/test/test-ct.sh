#!/usr/bin/env bash
# Shell test for ct/squirrel.sh: select_template (pveam, pvesm, curl and dpkg stubbed), the Ubuntu-only checks and the release file
# of build-ct.sh, the menu for an installed Squirrel, and the checked questions with the summary and the confirm step
# (pct, pvesh, pvesm and curl stubbed, the terminal from util-linux script), and the update with its quiet wait, backup
# and snapshot (pct stubbed).
# No Docker, no Proxmox. On an arm64 machine it needs zstd and xz (the template repack).
# Usage: deploy/test/test-ct.sh
# shellcheck disable=SC2329,SC2317,SC2034
set -u
cd "$(dirname "$0")/../.." || exit 1
script=deploy/proxmox/ct/squirrel.sh
fail=0
ok() { echo "ok   $1"; }
bad() { echo "FAIL $1"; fail=1; }

eval "$(sed -n '/^select_template() {/,/^}/p' "$script")"
eval "$(sed -n '/^canonical_template() {/,/^}/p' "$script")"
eval "$(sed -n '/^pve() {/,/^}/p' "$script")"
msg() { :; }
die() { echo "error: $*" >&2; exit 1; }
DRY_RUN=0 var_version=24.04 var_template_storage=local
LIST=""
AVAILABLE="system ubuntu-24.04-standard_24.04-1_amd64.tar.zst
system ubuntu-24.04-standard_24.04-2_amd64.tar.zst
system ubuntu-24.04-standard_24.04-2_arm64.tar.zst
system ubuntu-22.04-standard_22.04-1_amd64.tar.zst"
ARCH=amd64
dpkg() { echo "$ARCH"; }
pveam() {
    case "$1" in
        list) echo "$LIST" ;;
        update) ;;
        available) echo "$AVAILABLE" ;;
        download) echo "download $2 $3" >> "$CALLS" ;;
    esac
}
CALLS="$(mktemp)"
trap 'rm -f "$CALLS"' EXIT
LIST="local:vztmpl/ubuntu-24.04-standard_24.04-2_amd64.tar.zst  120MB"
: > "$CALLS"; select_template
if [ "$TEMPLATE" = ubuntu-24.04-standard_24.04-2_amd64.tar.zst ] && [ ! -s "$CALLS" ]; then ok "1 on storage"; else bad "1 on storage"; fi
LIST=""
: > "$CALLS"; select_template
if [ "$TEMPLATE" = ubuntu-24.04-standard_24.04-2_amd64.tar.zst ] && [ "$(cat "$CALLS")" = "download local ubuntu-24.04-standard_24.04-2_amd64.tar.zst" ]; then ok "2 download newest"; else bad "2 download newest"; fi
ARCH=arm64
: > "$CALLS"; select_template
if [ "$TEMPLATE" = ubuntu-24.04-standard_24.04-2_arm64.tar.zst ]; then ok "3 arm64"; else bad "3 arm64"; fi
ARCH=amd64 AVAILABLE="system ubuntu-22.04-standard_22.04-1_amd64.tar.zst
system alpine-3.23-default_20250101_amd64.tar.xz"
out="$(select_template 2>&1)"; rc=$?
if [ "$rc" = 1 ] && grep -q 'no Ubuntu 24.04 template' <<<"$out"; then ok "4 no 24.04"; else bad "4 no 24.04 ($rc: $out)"; fi

# arm64: pveam lists amd64 only, so the template comes from Canonical's image (a small fake one here).
TMP="$(mktemp -d)"
trap 'rm -rf "$CALLS" "$TMP"' EXIT
mkdir -p "$TMP/root/dev" "$TMP/root/etc" "$TMP/site" "$TMP/work"
touch "$TMP/root/dev/console" "$TMP/root/dev/null" "$TMP/root/etc/os-release"
IMAGE=ubuntu-24.04-server-cloudimg-arm64-root.tar.xz
tar -C "$TMP/root" -cJf "$TMP/site/$IMAGE" dev etc
(cd "$TMP/site" && sha256sum --binary "$IMAGE" > SHA256SUMS)
curl() { # curl -fsSL -o <file> <url>
    echo "curl $4" >> "$CALLS"
    cp "$TMP/site/${4##*/}" "$3"
}
pvesm() { echo "$TMP/cache/${2##*/}"; }
WORK="$TMP/work" ARCH=arm64 AVAILABLE="system ubuntu-24.04-standard_24.04-2_amd64.tar.zst"
made=ubuntu-24.04-standard_24.04-canonical_arm64.tar.zst
: > "$CALLS"; select_template
content="$(zstd -dc "$TMP/cache/$made" | tar -t)"
if [ "$TEMPLATE" = "$made" ] && grep -qx etc/os-release <<<"$content" && ! grep -q '^dev/.' <<<"$content" \
    && grep -q "^curl https://cloud-images.ubuntu.com/releases/24.04/release/$IMAGE$" "$CALLS" && ! grep -q '^download' "$CALLS"; then
    ok "5 arm64 from Canonical"
else
    bad "5 arm64 from Canonical ($TEMPLATE: $content)"
fi
rm -rf "$TMP/cache"
echo "0000000000000000000000000000000000000000000000000000000000000000 *$IMAGE" > "$TMP/site/SHA256SUMS"
out="$(select_template 2>&1)"; rc=$?
if [ "$rc" = 1 ] && grep -q 'does not match' <<<"$out" && [ ! -e "$TMP/cache/$made" ]; then ok "6 wrong checksum refused"; else bad "6 wrong checksum ($rc: $out)"; fi
unset -f curl

out="$(var_os=alpine bash "$script" --dry-run --version v0.0.0 2>&1)"; rc=$?
if [ "$rc" = 1 ] && grep -q 'var_os must be ubuntu (D87)' <<<"$out"; then ok "7 var_os alpine refused"; else bad "7 var_os alpine refused ($rc)"; fi

out="$(SQUIRREL_HOSTNAME=s.example SQUIRREL_NGINX_IP=10.0.0.1 var_backup=no bash "$script" --dry-run --version v0.0.0 </dev/null 2>&1)"; rc=$?
if [ "$rc" = 0 ] && grep -q -- '--ostype ubuntu' <<<"$out" && grep -q 'nesting=0' <<<"$out" && grep -q 'getent.*hosts' <<<"$out" && ! grep -qi 'apk\|alpine' <<<"$out"; then ok "8 dry run"; else bad "8 dry run ($rc)"; fi

# The release file (build-ct.sh), built in a copy of the tree so the test does not write to dist/.
rel="$TMP/release"
mkdir -p "$rel/deploy/proxmox/ct" "$rel/bin"
cp deploy/build-ct.sh "$rel/deploy/"
cp "$script" "$rel/deploy/proxmox/ct/"
out="$(bash "$rel/deploy/build-ct.sh" 9.9.9 2>&1)"; rc=$?
if [ "$rc" = 0 ] && grep -qx 'RELEASE_TAG="v9.9.9"' "$rel/dist/squirrel-lxc.sh" && bash -n "$rel/dist/squirrel-lxc.sh" \
    && (cd "$rel/dist" && sha256sum --check --status squirrel-lxc.sh.sha256); then ok "9 release file"; else bad "9 release file ($rc: $out)"; fi

# Run it as the one-line install does (bash -c, no file next to it), with curl stubbed for the two install scripts.
# shellcheck disable=SC2016 # $3 expands in the stub
printf '#!/bin/sh\ncase "$*" in *api.github.com*) echo %s ;; *) touch "$3" ;; esac\n' "'{\"tag_name\": \"v7.8.9\"}'" > "$rel/bin/curl"
chmod +x "$rel/bin/curl"
release_dry() {
    PATH="$rel/bin:$PATH" SQUIRREL_HOSTNAME=s.example SQUIRREL_NGINX_IP=10.0.0.1 var_backup=no \
        bash -c "$(cat "$rel/dist/squirrel-lxc.sh")" _ --dry-run "$@" </dev/null 2>&1
}
out="$(release_dry)"; rc=$?
if [ "$rc" = 0 ] && grep -q 'install scripts of v9\.9\.9' <<<"$out" && grep -q -- '--version v9\.9\.9' <<<"$out"; then ok "10 stamped tag"; else bad "10 stamped tag ($rc: $out)"; fi
out="$(release_dry --version v1.2.3)"; rc=$?
if [ "$rc" = 0 ] && grep -q -- '--version v1\.2\.3' <<<"$out" && ! grep -q 'v9\.9\.9' <<<"$out"; then ok "11 --version wins"; else bad "11 --version wins ($rc: $out)"; fi
out="$(release_dry --update 100)"; rc=$?
if [ "$rc" = 0 ] && grep -q -- '--version v7\.8\.9' <<<"$out" && ! grep -q 'v9\.9\.9' <<<"$out"; then ok "12 update installs the latest"; else bad "12 update installs the latest ($rc: $out)"; fi

sed -i '/^RELEASE_TAG=/d' "$rel/deploy/proxmox/ct/squirrel.sh"
out="$(bash "$rel/deploy/build-ct.sh" 9.9.9 2>&1)"; rc=$?
if [ "$rc" = 1 ] && grep -q 'has no line RELEASE_TAG' <<<"$out"; then ok "14 no stamp line"; else bad "14 no stamp line ($rc: $out)"; fi

# The install without a tag, and the menu for an installed Squirrel. The stubs: pct reads "<ctid> <status> <name> <tags>
# <release or ->" lines from $PCT_FIXTURE; curl answers for api.github.com with $GITHUB_JSON (empty: no answer).
stubs="$TMP/stubs"
mkdir -p "$stubs"
cat > "$stubs/pct" <<'EOF'
#!/usr/bin/env bash
echo "pct $*" >> "$PCT_LOG"
field() { awk -v id="$1" -v n="$2" '$1 == id {print $n}' "$PCT_FIXTURE"; }
case "$1" in
    list) echo "VMID       Status     Lock         Name"; awk '{printf "%-10s %-23s %s\n", $1, $2, $3}' "$PCT_FIXTURE" ;;
    config) echo "hostname: $(field "$2" 3)"; echo "tags: $(field "$2" 4)" ;;
    exec)
        cat > /dev/null # like pct exec, it takes what is on stdin
        release="$(field "$2" 5)"
        [ "$release" != - ] || exit 1
        case "$*" in
            *" cat "*) echo "$release" ;;
            *"wait-quiet "*)
                [ -z "${PCT_SIGNAL_WAIT:-}" ] || kill -"$PCT_SIGNAL_WAIT" "$PPID"
                if [ "${*: -1}" = "${PCT_BUSY_AT:-}" ]; then echo "running: pipeline job, queued 60 s ago"; exit 1; fi
                exit "${PCT_WAIT_RC:-0}" ;;
            *squirrel-update\ *)
                [ -z "${PCT_SIGNAL_UPDATE:-}" ] || kill -"$PCT_SIGNAL_UPDATE" "$PPID"
                exit "${PCT_UPDATE_RC:-0}" ;;
            *squirrel-backup) exit "${PCT_BACKUP_RC:-0}" ;;
        esac ;;
    push) ;;
    snapshot) [ -z "${PCT_SNAPSHOT_ERROR:-}" ] || { echo "$PCT_SNAPSHOT_ERROR" >&2; exit 255; } ;;
    delsnapshot)
        [ -z "${PCT_SIGNAL_DELSNAPSHOT:-}" ] || kill -"$PCT_SIGNAL_DELSNAPSHOT" "$PPID"
        exit "${PCT_DELSNAPSHOT_RC:-0}" ;;
    *) exit 1 ;;
esac
EOF
cat > "$stubs/curl" <<'EOF'
#!/usr/bin/env bash
case "${*: -1}" in
    https://api.github.com/*) [ -n "$GITHUB_JSON" ] || exit 22; echo "$GITHUB_JSON" ;;
    https://raw.githubusercontent.com/*) [ -z "${CURL_RAW_RC:-}" ] || exit "$CURL_RAW_RC"; echo "${*: -1}" >> "$CURL_LOG"; : > "$3" ;; # curl -fsSL -o <file> <url>
    *) exit 22 ;;
esac
EOF
chmod +x "$stubs/pct" "$stubs/curl"
export PCT_FIXTURE="$TMP/pct.list" PCT_LOG="$TMP/pct.log" CURL_LOG="$TMP/curl.log"
export GITHUB_JSON='{"url": "x", "tag_name": "v7.8.9", "name": "Squirrel v7.8.9"}'
run_env=(env "PATH=$stubs:$PATH" SQUIRREL_HOSTNAME=s.example SQUIRREL_NGINX_IP=10.0.0.1 var_backup=no)

# on_terminal <answers>: a dry run on a terminal, with the typed answers. Sets out and rc.
on_terminal() {
    : > "$PCT_LOG"
    # The empty lines answer the config questions of a new install; --yes skips "Continue?".
    out="$(set -o pipefail; printf '%b\n\n\n\n\n\n\n\n\n\n\n\n' "$1" | timeout 30 "${run_env[@]}" script -qec "bash $script --dry-run --yes" /dev/null | tr -d '\r')"
    rc=$?
}
installs() { grep -q '+ pct create' <<<"$out"; }
updates() { [ "$rc" = 0 ] && grep -q "+ pct exec $1 .*squirrel-update" <<<"$out" && ! installs; }
menu() { sed -n '/already on this host/,/\[c\]ancel/p' <<<"$out" | sed 's/\(\[c\]ancel: \).*/\1/'; }
check() { # check <name> <command...>
    local name="$1"; shift
    if "$@"; then ok "$name"; else bad "$name ($rc: $out)"; fi
}

echo "101 running web web -" > "$PCT_FIXTURE"
on_terminal ""
no_menu() { [ "$rc" = 0 ] && installs && ! grep -q 'already on this host' <<<"$out"; }
check "15 no tagged container: install without a menu" no_menu
check "16 newest GitHub release" grep -q -- '--version v7\.8\.9' <<<"$out"

echo "100 running squirrel squirrel 0.18.0" > "$PCT_FIXTURE"
on_terminal ""
check "17 one container: Enter updates it" updates 100
menu
on_terminal n
new_install() { [ "$rc" = 0 ] && installs && ! grep -q squirrel-update <<<"$out"; }
check "18 n installs a new one" new_install
on_terminal c
cancelled() { [ "$rc" = 0 ] && grep -q 'Cancelled' <<<"$out" && ! installs && ! grep -q '^pct create' "$PCT_LOG"; }
check "19 c cancels" cancelled

printf '%s\n' "100 running squirrel squirrel 0.18.0" "102 running squirrel2 prod;squirrel 0.17.0" \
    "103 stopped old squirrel 0.16.0" "104 running empty squirrel -" > "$PCT_FIXTURE"
on_terminal '\n102'
check "20 two containers: the chosen one is updated" updates 102
two_listed() { grep -q 'LXC 100  squirrel  v0\.18\.0' <<<"$out" && grep -q 'LXC 102  squirrel2  v0\.17\.0' <<<"$out"; }
check "21 both listed with their release" two_listed
menu
check "22 stopped container named with pct start" grep -q "LXC 103 (old) .*pct start 103" <<<"$out"
not_offered() { ! grep -q 'LXC 104' <<<"$out"; }
check "23 no /opt/squirrel/current: not offered" not_offered

GITHUB_JSON=""
on_terminal n
no_answer() { [ "$rc" = 1 ] && grep -q 'no answer from https://api.github.com' <<<"$out" && ! installs; }
check "24 no answer from GitHub: stop before create" no_answer
GITHUB_JSON='{"tag_name": "nightly"}'
on_terminal n
bad_tag() { [ "$rc" = 1 ] && grep -q 'names no release tag' <<<"$out" && ! installs; }
check "25 a tag that is no version is refused" bad_tag

: > "$PCT_LOG"
out="$("${run_env[@]}" bash "$script" </dev/null 2>&1)"; rc=$?
needs_yes() { [ "$rc" = 1 ] && grep -q 'give --yes' <<<"$out" && [ ! -s "$PCT_LOG" ]; }
check "26 no terminal: install needs --yes" needs_yes
GITHUB_JSON='{"tag_name": "v7.8.9"}'
out="$("${run_env[@]}" bash "$script" --dry-run </dev/null 2>&1)"; rc=$?
no_terminal_menu() { [ "$rc" = 0 ] && installs && [ ! -s "$PCT_LOG" ] && ! grep -q 'give --yes\|already on this host' <<<"$out"; }
check "27 no terminal: no menu" no_terminal_menu

# id is stubbed, so the script stops at the root check, the first one after the --yes gate, also when the test runs as root.
printf '#!/bin/sh\necho 1000\n' > "$stubs/id"
chmod +x "$stubs/id"
out="$("${run_env[@]}" bash "$script" --yes </dev/null 2>&1)"; rc=$?
rm "$stubs/id"
passes_gate() { [ "$rc" = 1 ] && grep -q 'run as root' <<<"$out" && ! grep -q 'give --yes' <<<"$out"; }
check "28 no terminal: --yes passes the gate" passes_gate

# A stopped container only: no update to offer, but still the choice before a second install.
echo "103 stopped old squirrel 0.16.0" > "$PCT_FIXTURE"
on_terminal c
check "29 only a stopped container: c cancels" cancelled
on_terminal '\nn'
asked_twice() { new_install && [ "$(grep -o '\[c\]ancel: ' <<<"$out" | wc -l)" = 2 ]; }
check "30 only a stopped container: n installs, Enter does not" asked_twice

# An install with own var_tags: the next run must find that container, also from before the script added the tag.
echo "101 running web web -" > "$PCT_FIXTURE"
run_env+=(var_tags=prod)
on_terminal ""
unset 'run_env[-1]'
tags="$(sed -n 's/^+ pct create .* --tags \([^ ]*\).*/\1/p' <<<"$out" | tr -d "\\")"
check "92 own var_tags: the new container also gets the tag squirrel" test "$tags" = "prod;squirrel"
echo "105 running squirrel $tags 0.18.0" > "$PCT_FIXTURE"
on_terminal ""
check "93 installed with var_tags=prod: the next run offers the update" updates 105
echo "105 running squirrel prod 0.18.0" > "$PCT_FIXTURE"
on_terminal ""
check "94 a running Squirrel without the tag is offered too" updates 105
echo "105 stopped squirrel $tags 0.18.0" > "$PCT_FIXTURE"
on_terminal c
check "95 installed with var_tags=prod and stopped: named, c cancels" cancelled

# A copy without ../install next to it downloads the install scripts, so the URL shows the tag.
mkdir -p "$TMP/alone/ct"
cp "$script" "$TMP/alone/ct/"
# tarball_run <name>: a dry run of a new install with a local tarball and no --version, with no answer from GitHub.
tarball_run() {
    : > "$CURL_LOG"
    : > "$TMP/$1"; : > "$TMP/$1.sha256"; : > "$TMP/$1.sigstore.json"
    out="$(GITHUB_JSON="" "${run_env[@]}" bash "$TMP/alone/ct/squirrel.sh" --dry-run --tarball "$TMP/$1" </dev/null 2>&1)"; rc=$?
}
tarball_run squirrel-0.17.0-linux-x64.tar.gz
tag_from_name() { [ "$rc" = 0 ] && installs && grep -q '/v0\.17\.0/deploy/proxmox/install/' "$CURL_LOG"; }
check "31 --tarball: the tag comes from the file name" tag_from_name
tarball_run local-build.tar.gz
needs_version() { [ "$rc" = 1 ] && grep -q 'give --version' <<<"$out" && ! installs; }
check "32 --tarball with another name needs --version" needs_version

# Checked answers and variables. pvesh: the next free id is 105 and id 100 is taken. pvesm: two active storages.
pve_stubs="$TMP/pve-stubs"
mkdir -p "$pve_stubs"
cat > "$pve_stubs/pvesh" <<'EOF'
#!/bin/sh
echo "pvesh $*" >> "$PCT_LOG"
case "$*" in
    "get /cluster/nextid") echo 105 ;;
    "get /cluster/nextid --vmid 100") echo "VM 100 already exists" >&2; exit 1 ;;
esac
EOF
cat > "$pve_stubs/pvesm" <<'EOF'
#!/bin/sh
echo "pvesm $*" >> "$PCT_LOG"
echo "Name Type Status Total Used Available %"
case "$*" in *"--content vztmpl"* | *"--content backup"*) echo "local dir active 100 0 52428800 0.00%"; exit ;; esac
echo "local-lvm lvmthin active 100 0 52428800 0.00%"
echo "tank zfspool active 100 0 10485760 0.00%"
echo "old dir inactive 0 0 0 0.00%"
EOF
cat > "$pve_stubs/pveam" <<'EOF'
#!/bin/sh
echo "pveam $*" >> "$PCT_LOG"
EOF
chmod +x "$pve_stubs"/*
guided_env=(env "PATH=$pve_stubs:$stubs:$PATH")
echo "101 running web web -" > "$PCT_FIXTURE"
GITHUB_JSON='{"tag_name": "v7.8.9"}'

# guided <answer>: a new install on a terminal where every question is typed, some wrong first. The last one is "Continue?".
# The GitHub client id comes from a variable, so its secret is asked.
guided() {
    : > "$PCT_LOG"
    local answers=(100 "" old tank 192.168.1.50/33 192.168.1.50/24 192.168.1.1 10.0.0.999 10.0.0.1 80a 8081
        "" typed-secret ask yes "$1")
    out="$(set -o pipefail; printf '%s\n' "${answers[@]}" \
        | timeout 30 "${guided_env[@]}" SQUIRREL_GH_CLIENT_ID=client-id SQUIRREL_CLAUDE_TOKEN=token-value script -qec "bash $script --dry-run" /dev/null | tr -d '\r')"
    rc=$?
}
asked_again() { grep -q -- "$1" <<<"$out"; }
summary_of() { sed -n '/ Summary$/,$p' <<<"$out"; }
guided n
check "33 n at Continue: exit 0, nothing created" cancelled
check "34 a taken container id is asked again" asked_again 'is the id of an existing VM'
check "35 an inactive storage is asked again" asked_again 'is not an active storage'
free_shown() { grep -q 'local-lvm  50\.0 GB free' <<<"$out" && grep -q 'tank  10\.0 GB free' <<<"$out"; }
check "36 storages listed with their free space" free_shown
check "37 a bad network is asked again" asked_again 'must be dhcp or a static address'
check "39 address 10.0.0.999 is asked again" asked_again 'must be an IPv4 address'
check "40 port 80a is asked again" asked_again 'must be a number from 1 to 65535'
check "41 an empty client secret is asked again" asked_again 'is required with a client id'
check "53 a typed ask to the backup question is asked again" asked_again 'must be yes or no'
summary_right() {
    local sum; sum="$(summary_of)"
    grep -q 'Container id *105' <<<"$sum" && grep -q 'on tank' <<<"$sum" && grep -q '192\.168\.1\.50/24, gateway 192\.168\.1\.1' <<<"$sum" \
        && grep -q 'App port *8081' <<<"$sum" && grep -q 'GitHub login *client id client-id, secret set' <<<"$sum" \
        && grep -q 'Claude token *set' <<<"$sum" && grep -q 'Backup job *daily' <<<"$sum" \
        && ! grep -q 'typed-secret\|token-value' <<<"$sum"
}
check "43 the summary shows set for a secret, never its value" summary_right
untouched() { ! grep -q '^pveam\|^pct create' "$PCT_LOG" && ! grep -q '+ pveam\|+ pct\|+ pvesh' <<<"$out"; }
check "44 nothing before Continue: no template, no container" untouched
guided y
confirmed() { [ "$rc" = 0 ] && installs && grep -q -- '+ pct create 105 .*--rootfs tank:8' <<<"$out" && grep -q '+ pvesh create /cluster/backup' <<<"$out"; }
check "45 y at Continue creates the container" confirmed

# Without SQUIRREL_* variables: only the container, nginx, port and backup questions, and the end names the setup key.
: > "$PCT_LOG"
out="$(set -o pipefail; printf '%s\n' "" "" "" 10.0.0.1 "" "" y | timeout 30 "${guided_env[@]}" script -qec "bash $script --dry-run" /dev/null | tr -d '\r')"; rc=$?
only_container() {
    [ "$rc" = 0 ] && installs && ! grep -q 'host name (\|client id\|client secret\|Allowed users,\|on or off\|setup-token' <<<"$out" \
        && grep -q 'Setup page *yes' <<<"$out" && grep -q 'open the setup address above and enter the key' <<<"$out"
}
check "38 no login and no host name are asked, the end names the setup key" only_container
out="$("${guided_env[@]}" SQUIRREL_NGINX_IP=10.0.0.1 SQUIRREL_GH_CLIENT_ID=id SQUIRREL_GH_CLIENT_SECRET=s SQUIRREL_ALLOWED_USERS=github:42 \
    var_backup=no bash "$script" --dry-run </dev/null 2>&1)"; rc=$?
no_setup() { [ "$rc" = 0 ] && installs && grep -q 'Setup page *no' <<<"$out" && ! grep -q 'enter the key' <<<"$out"; }
check "42 a login with an allowed user: no setup" no_setup
out="$("${guided_env[@]}" SQUIRREL_NGINX_IP=10.0.0.1 SQUIRREL_GH_CLIENT_ID=id SQUIRREL_GH_CLIENT_SECRET=s var_backup=no \
    bash "$script" --dry-run </dev/null 2>&1)"; rc=$?
setup_opens() { [ "$rc" = 0 ] && grep -q 'Setup page *yes' <<<"$out" && grep -q 'enter the key' <<<"$out"; }
check "88 a login without an allowed user: setup" setup_opens
# The installer has the same rule: every combination of a login and allowed users.
rule() { # rule <file> <users> <github id> <github secret>: prints setup or none
    ( eval "$(sed -n '/^needs_setup() {/,/^}/p' "$1")"
      SQUIRREL_ALLOWED_USERS="$2" SQUIRREL_GH_CLIENT_ID="$3" SQUIRREL_GH_CLIENT_SECRET="$4" SQUIRREL_MS_CLIENT_ID="" SQUIRREL_MS_CLIENT_SECRET=""
      if needs_setup; then echo setup; else echo none; fi )
}
rules() { local f; for f in "$script" deploy/proxmox/install/squirrel-install.sh; do
    [ "$(rule "$f" "" "" "") $(rule "$f" github:42 "" "") $(rule "$f" "" id s) $(rule "$f" github:42 id "") $(rule "$f" github:42 id s)" \
        = "setup setup setup setup none" ] || return 1
done; }
check "89 setup opens unless a complete login and an allowed user are given" rules

# refused <text> <var=value...>: without a terminal, with --yes, the script stops with the text and creates nothing.
refused() {
    local text="$1"; shift
    : > "$PCT_LOG"
    out="$("${guided_env[@]}" SQUIRREL_HOSTNAME=s.example SQUIRREL_NGINX_IP=10.0.0.1 "$@" bash "$script" --dry-run --yes </dev/null 2>&1)"; rc=$?
    [ "$rc" = 1 ] && grep -q -- "$text" <<<"$out" && ! installs
}
before_proxmox() { refused 'SQUIRREL_PORT must be a number' SQUIRREL_PORT=80a && [ ! -s "$PCT_LOG" ]; }
check "46 SQUIRREL_PORT=80a: exit 1 before any Proxmox command" before_proxmox
check "47 a taken var_ctid stops" refused 'var_ctid is the id of an existing' var_ctid=100
check "48 an unknown var_storage stops" refused 'var_storage is not an active storage' var_storage=nope
check "49 a user name in the allow-list stops" refused 'SQUIRREL_ALLOWED_USERS must be' SQUIRREL_ALLOWED_USERS=me@example.com
check "50 a static address needs a gateway" refused 'Missing: var_gateway' var_net=192.168.1.50/24
secret_hidden() { refused 'SQUIRREL_CLAUDE_TOKEN must not' "SQUIRREL_CLAUDE_TOKEN=bad token" && ! grep -q 'bad token' <<<"$out"; }
check "51 a bad secret variable is not printed" secret_hidden
# bad_format <var=value> <reason>: refused before any Proxmox command.
bad_format() { refused "${1%%=*} $2" "$1" && [ ! -s "$PCT_LOG" ]; }
check "54 var_cpu=abc is refused" bad_format var_cpu=abc 'must be a whole number'
check "55 var_ram=0 is refused" bad_format var_ram=0 'must be a whole number'
check "56 var_disk=8G is refused" bad_format var_disk=8G 'must be a whole number'
check "57 var_swap=1G is refused" bad_format var_swap=1G 'must be a whole number'
check "58 a bad var_hostname is refused" bad_format var_hostname=my_box 'must be a host name'
check "59 a bad var_bridge is refused" bad_format 'var_bridge=vmbr0,tag=2' 'must be a network bridge'
check "60 a bad var_template_storage is refused" bad_format var_template_storage=a:b 'must be a storage name'
check "61 a bad var_backup_storage is refused" bad_format var_backup_storage=a/b 'must be a storage name'
check "62 a bad var_backup_schedule is refused" bad_format var_backup_schedule=nightly 'must be a Proxmox schedule'
check "63 var_unprivileged=yes is refused" bad_format var_unprivileged=yes 'must be 0 or 1'
check "64 an unknown var_template_storage stops" refused 'var_template_storage is not an active storage' var_template_storage=nope
check "65 an unknown var_backup_storage stops" refused 'var_backup_storage is not an active storage' var_backup=yes var_backup_storage=nope
# schedules <value...>: each is a valid var_backup_schedule.
schedules() {
    local s
    for s in "$@"; do
        out="$("${guided_env[@]}" SQUIRREL_HOSTNAME=s.example SQUIRREL_NGINX_IP=10.0.0.1 var_backup=yes "var_backup_schedule=$s" \
            bash "$script" --dry-run </dev/null 2>&1)"; rc=$?
        [ "$rc" = 0 ] && grep -q '+ pvesh create /cluster/backup' <<<"$out" || return 1
    done
}
check "66 Proxmox schedules are accepted" schedules 03:00 'sat 02:00' 'mon..fri 22:30' '*/30' daily '*-*-01 04:00'

: > "$PCT_LOG"
out="$("${guided_env[@]}" bash "$script" </dev/null 2>&1)"; rc=$?
all_missing() { [ "$rc" = 1 ] && grep -q 'Missing: SQUIRREL_NGINX_IP --yes' <<<"$out" && [ ! -s "$PCT_LOG" ]; }
check "52 no terminal and no --yes: the missing names are listed" all_missing

# The update (D132). The pct stub: PCT_BUSY_AT=<seconds> makes that wait-quiet call busy, PCT_WAIT_RC, PCT_BACKUP_RC
# PCT_UPDATE_RC and PCT_DELSNAPSHOT_RC set the exit status, PCT_SNAPSHOT_ERROR makes the snapshot fail with that text, PCT_SIGNAL_WAIT, PCT_SIGNAL_UPDATE and PCT_SIGNAL_DELSNAPSHOT send a signal to
# the script. id says root.
printf '#!/bin/sh\necho 0\n' > "$stubs/id"
chmod +x "$stubs/id"
echo "100 running squirrel squirrel 0.18.0" > "$PCT_FIXTURE"
GITHUB_JSON='{"tag_name": "v7.8.9"}'
no_snapshots="snapshot feature is not available"
# update [var=value...] [-- <option...>]: an update of LXC 100 without a terminal.
update() {
    local vars=()
    while [ $# -gt 0 ] && [ "$1" != -- ]; do vars+=("$1"); shift; done
    [ $# = 0 ] || shift
    : > "$PCT_LOG"
    out="$("${run_env[@]}" "${vars[@]}" bash "$script" --update 100 "$@" </dev/null 2>&1)"; rc=$?
}
# The pct commands that ran, one word or two per call.
steps() {
    sed -n -e 's/^pct exec .* test -e .*/check/p' -e 's/^pct exec .* cat .*/version/p' -e 's/^pct exec .* mkdir .*/mkdir/p' \
        -e 's/^pct push .*/push/p' -e 's/^pct exec .* wait-quiet \([0-9]*\)$/wait-\1/p' -e 's/^pct exec .*squirrel-backup$/backup/p' \
        -e 's/^pct snapshot .*/snapshot/p' -e 's/^pct exec .* sh -c .*/update/p' -e 's/^pct delsnapshot .*/delsnapshot/p' \
        -e 's/^pct exec .* rm -rf .*/rm/p' "$PCT_LOG" | tr '\n' ' '
}
ran() { [ "$(steps)" = "$1 " ]; }
before="check version mkdir push wait-500 backup wait-0 snapshot"

update
good_update() {
    [ "$rc" = 0 ] && ran "$before update delsnapshot" && grep -q 'v0\.18\.0 -> v7\.8\.9' <<<"$out" \
        && grep -Eq '^pct snapshot 100 squirrel_[0-9]{14}$' "$PCT_LOG" \
        && [ "$(awk '/^pct snapshot/ {print $4}' "$PCT_LOG")" = "$(awk '/^pct delsnapshot/ {print $4}' "$PCT_LOG")" ] \
        && grep -q -- 'squirrel-update .* --version v7\.8\.9$' "$PCT_LOG"
}
check "67 a good update: quiet, backup, quiet, snapshot, update, delsnapshot" good_update
echo "     commands of a good update:"; sed 's/^/       /' "$PCT_LOG"

update PCT_UPDATE_RC=1
failed_update() {
    [ "$rc" = 1 ] && ran "$before update" && grep -q 'squirrel-status' <<<"$out" \
        && grep -Eq 'pct rollback 100 squirrel_[0-9]{14}' <<<"$out"
}
check "68 a failed update keeps the snapshot and prints pct rollback" failed_update
echo "     commands of a failed update:"; sed 's/^/       /' "$PCT_LOG"
echo "     output of a failed update:"; printf '       %s\n' "${out//$'\n'/$'\n'       }"

update PCT_BUSY_AT=500
busy() { [ "$rc" = 1 ] && ran "check version mkdir push wait-500 rm" && grep -q 'running: pipeline job' <<<"$out"; }
check "69 busy after 500 s: no snapshot, no update" busy
update PCT_BUSY_AT=0
busy_again() { [ "$rc" = 1 ] && ran "check version mkdir push wait-500 backup wait-0 rm"; }
check "70 busy after the backup: no snapshot, no update" busy_again
update "PCT_SNAPSHOT_ERROR=$no_snapshots"
no_snapshot() { [ "$rc" = 0 ] && ran "$before update" && grep -q 'warning: the storage of LXC 100 has no snapshots' <<<"$out"; }
check "71 a storage without snapshots: warns and the update runs" no_snapshot
update "PCT_SNAPSHOT_ERROR=$no_snapshots" PCT_UPDATE_RC=1
no_rollback() { [ "$rc" = 1 ] && grep -q 'There is no snapshot' <<<"$out" && ! grep -q 'pct rollback' <<<"$out"; }
check "72 a failed update without a snapshot names the backup" no_rollback
update -- --version v0.18.0
same() { [ "$rc" = 0 ] && ran "check version" && grep -q 'already the current release' <<<"$out"; }
check "73 the same version: exit 0, nothing written in the container" same
echo "100 running squirrel squirrel -" > "$PCT_FIXTURE"
update
refused_ct() { [ "$rc" = 1 ] && ran "check" && grep -q 'has no Squirrel' <<<"$out"; }
check "74 a container without Squirrel is refused" refused_ct
echo "100 running squirrel squirrel 0.18.0" > "$PCT_FIXTURE"
update PCT_SIGNAL_WAIT=TERM
stopped_early() { [ "$rc" = 143 ] && ran "check version mkdir push wait-500 rm"; }
check "75 TERM before the update removes the pushed files" stopped_early
update PCT_SIGNAL_UPDATE=INT
stopped_late() {
    [ "$rc" = 130 ] && ran "$before update" && grep -q 'failed or was interrupted. Check which release runs' <<<"$out" \
        && grep -q 'pct rollback 100 squirrel_' <<<"$out"
}
check "76 INT during the update keeps the snapshot and prints the guidance" stopped_late

mkdir -p "$TMP/tarball"
echo 7.0.0 > "$TMP/tarball/VERSION"
local_release="$TMP/tarball/local-build.tar.gz"
tar -C "$TMP/tarball" -czf "$local_release" VERSION
: > "$local_release.sha256"
update -- --tarball "$local_release" --skip-provenance
from_tarball() {
    [ "$rc" = 0 ] && grep -q 'v0\.18\.0 -> v7\.0\.0' <<<"$out" && ran "check version mkdir push push push wait-500 backup wait-0 snapshot update delsnapshot" \
        && grep -q -- '--from /root/squirrel-update/local-build.tar.gz --skip-provenance$' "$PCT_LOG"
}
check "77 --tarball: the version comes from its VERSION file" from_tarball

# asked <answer> [option...]: an update on a terminal.
asked() {
    local answer="$1"; shift
    : > "$PCT_LOG"
    out="$(set -o pipefail; printf '%s\n' "$answer" | timeout 30 "${run_env[@]}" script -qec "bash $script --update 100 $*" /dev/null | tr -d '\r')"
    rc=$?
}
asked n
declined() { cancelled && grep -q 'Continue?' <<<"$out" && ran "check version"; }
check "78 n at Continue: nothing written in the container" declined
asked "" --yes
skipped() { [ "$rc" = 0 ] && ! grep -q 'Continue?' <<<"$out" && ran "$before update delsnapshot"; }
check "79 --yes skips Continue" skipped
update PCT_BACKUP_RC=1
no_backup() { [ "$rc" = 1 ] && ran "check version mkdir push wait-500 backup rm" && grep -q 'the backup in LXC 100 failed' <<<"$out"; }
check "80 a failed backup: no snapshot, no update" no_backup
update PCT_SIGNAL_DELSNAPSHOT=INT
stopped_after() {
    [ "$rc" = 130 ] && ran "$before update delsnapshot" && grep -q 'the update succeeded' <<<"$out" \
        && grep -q 'pct delsnapshot 100 squirrel_' <<<"$out" && ! grep -q 'failed or was interrupted\|pct rollback' <<<"$out"
}
check "81 INT during delsnapshot: the update succeeded, no rollback hint" stopped_after

# A copy without ../install next to it, on a host that cannot download the scripts.
offline_update() {
    : > "$PCT_LOG"
    out="$(CURL_RAW_RC=6 "${run_env[@]}" bash "$TMP/alone/ct/squirrel.sh" --update 100 "$@" </dev/null 2>&1)"; rc=$?
}
offline_update --tarball "$local_release" --skip-provenance
offline_tarball() {
    [ "$rc" = 0 ] && grep -q 'does not wait for running jobs' <<<"$out" \
        && ran "check version mkdir push push backup snapshot update delsnapshot"
}
check "82 --tarball without the install scripts: warns and updates without the wait" offline_tarball
offline_update
offline_release() { [ "$rc" = 1 ] && ran "check version" && grep -q 'cannot download' <<<"$out"; }
check "83 without --tarball and without the install scripts: nothing written" offline_release
update PCT_WAIT_RC=2
no_check() { [ "$rc" = 1 ] && ran "check version mkdir push wait-500 rm" && grep -q 'cannot check the job queue' <<<"$out"; }
check "84 a failed job queue check: no backup, no snapshot, no update" no_check
update "PCT_SNAPSHOT_ERROR=CT is locked (backup)"
locked() {
    [ "$rc" = 1 ] && ran "check version mkdir push wait-500 backup wait-0 snapshot rm" \
        && grep -q 'CT is locked (backup)' <<<"$out" && grep -q 'cannot take a snapshot' <<<"$out"
}
check "85 a snapshot that fails for another reason: no update" locked
# The install script of a release from before wait-quiet.
mkdir -p "$TMP/old/ct" "$TMP/old/install"
cp "$script" "$TMP/old/ct/squirrel.sh"
cp "$(dirname "$script")/../install/"* "$TMP/old/install/"
sed -i 's/wait-quiet)/wait-removed)/' "$TMP/old/install/squirrel.sh"
: > "$PCT_LOG"
out="$("${run_env[@]}" bash "$TMP/old/ct/squirrel.sh" --update 100 </dev/null 2>&1)"; rc=$?
no_wait_command() {
    [ "$rc" = 0 ] && grep -q 'has no wait-quiet command' <<<"$out" && ran "check version mkdir push backup snapshot update delsnapshot"
}
check "86 a release without wait-quiet: warns, then backup, snapshot and update" no_wait_command
update PCT_DELSNAPSHOT_RC=1
snapshot_stays() {
    [ "$rc" = 0 ] && ran "$before update delsnapshot" && grep -q 'the snapshot stays. Delete it: pct delsnapshot 100 squirrel_' <<<"$out"
}
check "87 a failed delsnapshot after a good update: warns and exits 0" snapshot_stays
rm "$stubs/id"

exit "$fail"
