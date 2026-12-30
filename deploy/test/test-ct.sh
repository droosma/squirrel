#!/usr/bin/env bash
# Shell test for ct/squirrel.sh: select_template (pveam, pvesm, curl and dpkg stubbed), the Ubuntu-only checks and the release file
# of build-ct.sh, the menu for an installed Squirrel, and the checked questions with the summary and the confirm step
# (pct, pvesh, pvesm and curl stubbed, the terminal from util-linux script), and --update, which only names how to update.
# The menu (D895) runs in a pseudo-terminal with real key presses (pty-keys.py, python3).
# No Docker, no Proxmox. On an arm64 machine it needs zstd and xz (the template repack).
# Usage: deploy/test/test-ct.sh
# shellcheck disable=SC2329,SC2317,SC2034
set -u
cd "$(dirname "$0")/../.." || exit 1
script=deploy/proxmox/ct/squirrel.sh
fail=0
ok() { echo "ok   $1"; }
hide_keys() { sed -E 's/(#key=|Key: *)[^[:space:]]+/\1(the setup key)/g; s/[A-Z0-9]{4}-[A-Z0-9]{4}-[A-Z0-9]{4}/(the setup key)/g'; }
last_lines() { hide_keys | fold -w 200 | tail -n "$1" | sed 's/^/     /'; }
# bad <name> [more]: shows what the check saw ($out, [more], the stub logs), at most 40 lines, without the setup key.
bad() {
    echo "FAIL $1"; fail=1
    local side="" file used
    [ -z "${2-}" ] || side="     -- more"$'\n'"$(last_lines 8 <<<"$2")"$'\n'
    for file in "${PCT_LOG-}" "${CURL_LOG-}" ${TMP:+"$TMP"/logs/*.log}; do
        [ ! -s "$file" ] || side+="     -- ${file##*/}"$'\n'"$(last_lines 7 < "$file")"$'\n'
    done
    used="$(printf '%s' "$side" | wc -l)"
    [ -z "${out-}" ] || { echo "     -- output"; last_lines $((39 - used)) <<<"$out"; }
    printf '%s' "$side"
}

eval "$(sed -n '/^select_template() {/,/^}/p' "$script")"
eval "$(sed -n '/^canonical_template() {/,/^}/p' "$script")"
eval "$(sed -n '/^pve() {/,/^}/p' "$script")"
eval "$(sed -n '/^github_head() {/,/^}/p' "$script")"
eval "$(sed -n '/^check_release() {/,/^}/p' "$script")"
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
if [ "$TEMPLATE" = ubuntu-24.04-standard_24.04-2_amd64.tar.zst ] && [ ! -s "$CALLS" ]; then ok "1 on storage"; else bad "1 on storage ($TEMPLATE)" "$(cat "$CALLS")"; fi
LIST=""
: > "$CALLS"; select_template
if [ "$TEMPLATE" = ubuntu-24.04-standard_24.04-2_amd64.tar.zst ] && [ "$(cat "$CALLS")" = "download local ubuntu-24.04-standard_24.04-2_amd64.tar.zst" ]; then ok "2 download newest"; else bad "2 download newest ($TEMPLATE)" "$(cat "$CALLS")"; fi
ARCH=arm64
: > "$CALLS"; select_template
if [ "$TEMPLATE" = ubuntu-24.04-standard_24.04-2_arm64.tar.zst ]; then ok "3 arm64"; else bad "3 arm64 ($TEMPLATE)" "$(cat "$CALLS")"; fi
ARCH=amd64 AVAILABLE="system ubuntu-22.04-standard_22.04-1_amd64.tar.zst
system alpine-3.23-default_20250101_amd64.tar.xz"
out="$(select_template 2>&1)"; rc=$?
if [ "$rc" = 1 ] && grep -q 'no Ubuntu 24.04 template' <<<"$out"; then ok "4 no 24.04"; else bad "4 no 24.04 ($rc)"; fi

# arm64: pveam lists amd64 only, so the template comes from Canonical's image (a small fake one here).
TMP="$(mktemp -d)"
trap 'rm -rf "$CALLS" "$TMP"' EXIT

echo "pct probe-call" > "$TMP/probe.log"
seen="$(out="$(seq 100; echo 'http://h/setup#key=EFGH'; echo '  Key:     WXYZ'; echo 'typed ABCD-EFGH-JKLM')"; PCT_LOG="$TMP/probe.log" bad probe probe-more)"
if [ "$(wc -l <<<"$seen")" -le 41 ] && grep -qx '     100' <<<"$seen" && grep -qx '     probe-more' <<<"$seen" && grep -qx '     pct probe-call' <<<"$seen" \
    && [ "$(grep -c '(the setup key)' <<<"$seen")" = 3 ] && ! grep -q 'EFGH\|WXYZ' <<<"$seen"; then
    ok "0 a failed check shows what it saw"
else
    echo "FAIL 0 a failed check shows what it saw"; fail=1
fi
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
    bad "5 arm64 from Canonical ($TEMPLATE)" "$(cat "$CALLS"; echo "$content")"
fi
rm -rf "$TMP/cache"
echo "0000000000000000000000000000000000000000000000000000000000000000 *$IMAGE" > "$TMP/site/SHA256SUMS"
out="$(select_template 2>&1)"; rc=$?
if [ "$rc" = 1 ] && grep -q 'does not match' <<<"$out" && [ ! -e "$TMP/cache/$made" ]; then ok "6 wrong checksum refused"; else bad "6 wrong checksum ($rc)"; fi
unset -f curl
curl() { printf '200'; }
out="$(WORK="$(dirname "$CALLS")" TAG=v7.8.9 SQUIRREL_REPO=droosma/squirrel DRY_RUN=0; check_release 2>&1)"; rc=$?
if [ "$rc" = 0 ] && [ -z "$out" ]; then ok "6b a release that answers 200 passes the check"; else bad "6b check_release ($rc)"; fi
unset -f curl

out="$(var_os=alpine bash "$script" --dry-run --version v0.0.0 2>&1)"; rc=$?
if [ "$rc" = 1 ] && grep -q 'var_os must be ubuntu (D87)' <<<"$out"; then ok "7 var_os alpine refused"; else bad "7 var_os alpine refused ($rc)"; fi

# dry_run <name>: the temporary paths are left out of the search, their names are random.
dry_run() {
    local why=""
    out="$(SQUIRREL_HOSTNAME=s.example SQUIRREL_NGINX_IP=10.0.0.1 var_backup=no bash "$script" --dry-run --version v0.0.0 </dev/null 2>&1)"; rc=$?
    [ "$rc" = 0 ] || why+=", exit $rc"
    grep -q -- '--ostype ubuntu' <<<"$out" || why+=", no --ostype ubuntu"
    grep -q 'nesting=0' <<<"$out" || why+=", no nesting=0"
    grep -q 'getent.*hosts' <<<"$out" || why+=", no getent hosts"
    ! printf '%s\n' "$out" | sed "s|${TMPDIR:-/tmp}/[^ ]*||g" | grep -qiwE 'apk|alpine' || why+=", names apk or alpine"
    if [ -z "$why" ]; then ok "$1"; else bad "$1 (${why#, })"; fi
}
dry_run "8 dry run"
mkdir "$TMP/x-aPk-ALPINE"
TMPDIR="$TMP/x-aPk-ALPINE" dry_run "8b dry run, a temporary folder named aPk and ALPINE"

# The release file (build-ct.sh), built in a copy of the tree so the test does not write to dist/.
rel="$TMP/release"
mkdir -p "$rel/deploy/proxmox/ct" "$rel/bin"
cp deploy/build-ct.sh "$rel/deploy/"
cp "$script" "$rel/deploy/proxmox/ct/"
out="$(bash "$rel/deploy/build-ct.sh" 9.9.9 2>&1)"; rc=$?
if [ "$rc" = 0 ] && grep -qx 'RELEASE_TAG="v9.9.9"' "$rel/dist/squirrel-lxc.sh" && bash -n "$rel/dist/squirrel-lxc.sh" \
    && (cd "$rel/dist" && sha256sum --check --status squirrel-lxc.sh.sha256); then ok "9 release file"; else bad "9 release file ($rc)"; fi

# Run it as the one-line install does (bash -c, no file next to it), with curl stubbed for the two install scripts.
# shellcheck disable=SC2016 # $3 expands in the stub
printf '#!/bin/sh\ntouch "$3"\n' > "$rel/bin/curl"
chmod +x "$rel/bin/curl"
release_dry() {
    PATH="$rel/bin:$PATH" SQUIRREL_HOSTNAME=s.example SQUIRREL_NGINX_IP=10.0.0.1 var_backup=no \
        bash -c "$(cat "$rel/dist/squirrel-lxc.sh")" _ --dry-run "$@" </dev/null 2>&1
}
out="$(release_dry)"; rc=$?
if [ "$rc" = 0 ] && grep -q 'install scripts of v9\.9\.9' <<<"$out" && grep -q -- '--version v9\.9\.9' <<<"$out"; then ok "10 stamped tag"; else bad "10 stamped tag ($rc)"; fi
out="$(release_dry --version v1.2.3)"; rc=$?
if [ "$rc" = 0 ] && grep -q -- '--version v1\.2\.3' <<<"$out" && ! grep -q 'v9\.9\.9' <<<"$out"; then ok "11 --version wins"; else bad "11 --version wins ($rc)"; fi

sed -i '/^RELEASE_TAG=/d' "$rel/deploy/proxmox/ct/squirrel.sh"
out="$(bash "$rel/deploy/build-ct.sh" 9.9.9 2>&1)"; rc=$?
if [ "$rc" = 1 ] && grep -q 'has no line RELEASE_TAG' <<<"$out"; then ok "14 no stamp line"; else bad "14 no stamp line ($rc)"; fi

# The install without a tag, and the menu for an installed Squirrel. The stubs: pct reads "<ctid> <status> <name> <tags>
# <release or ->" lines from $PCT_FIXTURE. curl stands for github.com: releases/latest redirects to the tag $GITHUB_TAG (empty:
# no answer), a release file answers $ASSET_STATUS (empty: no answer). Each request to another address fails, the API too.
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
        case "$*" in *" cat "*) echo "$release" ;; esac ;;
    *) exit 1 ;;
esac
EOF
cat > "$stubs/curl" <<'EOF'
#!/usr/bin/env bash
url="${*: -1}" headers=""
echo "$url" >> "$CURL_LOG"
while [ $# -gt 0 ]; do
    if [ "$1" = -o ]; then headers="$2"; fi
    shift
done
# answer <status> [header]: the headers of a HEAD request, and the status for -w '%{http_code}'.
answer() { printf 'HTTP/2 %s\r\n%s\r\n\r\n' "$1" "${2-}" > "$headers"; printf '%s' "$1"; }
case "$url" in
    https://github.com/*/releases/latest)
        [ -n "$GITHUB_TAG" ] || exit 6
        answer "${LATEST_STATUS:-302}" "location: https://github.com/droosma/squirrel/releases/tag/$GITHUB_TAG" ;;
    https://github.com/*/releases/download/*)
        [ -n "$ASSET_STATUS" ] || exit 6
        answer "$ASSET_STATUS" "${ASSET_HEADER-}" ;;
    https://raw.githubusercontent.com/*) : > "$headers" ;;
    *) exit 22 ;;
esac
EOF
chmod +x "$stubs/pct" "$stubs/curl"
export PCT_FIXTURE="$TMP/pct.list" PCT_LOG="$TMP/pct.log" CURL_LOG="$TMP/curl.log"
export GITHUB_TAG=v7.8.9 ASSET_STATUS=200
run_env=(env "PATH=$stubs:$PATH" SQUIRREL_HOSTNAME=s.example SQUIRREL_NGINX_IP=10.0.0.1 var_backup=no)

# on_terminal <answers>: a dry run on a terminal, with the typed answers. Sets out and rc.
on_terminal() {
    : > "$PCT_LOG"
    # The empty lines answer the config questions of a new install; --yes skips "Continue?".
    out="$(set -o pipefail; printf '%b\n\n\n\n\n\n\n\n\n\n\n\n' "$1" | timeout 30 "${run_env[@]}" script -qec "bash $script --dry-run --yes" /dev/null | tr -d '\r')"
    rc=$?
}
installs() { grep -q '+ pct create' <<<"$out"; }
cancelled() { [ "$rc" = 0 ] && grep -q 'Cancelled: nothing changed' <<<"$out" && ! installs && ! grep -q '^pct create' "$PCT_LOG"; }
# names_update <ctid>: the two lines of help for that container.
names_update() {
    grep -qx "Update Squirrel inside its container:  pct enter $1   then type: update" <<<"$out" \
        && grep -qx 'Command not found? When no job runs, type once:  /usr/local/bin/squirrel-backup   then: /usr/local/bin/squirrel-update' <<<"$out"
}
menu() { sed -n '/already on this host/,/\[2\] install/p' <<<"$out" | sed 's/\(Enter: 1): \).*/\1/'; }
check() { # check <name> <command...>
    local name="$1"; shift
    if "$@"; then ok "$name"; else bad "$name ($rc)"; fi
}

echo "101 running web web -" > "$PCT_FIXTURE"
on_terminal ""
no_menu() { [ "$rc" = 0 ] && installs && ! grep -q 'already on this host' <<<"$out"; }
check "15 no tagged container: install without a menu" no_menu
check "16 newest GitHub release" grep -q -- '--version v7\.8\.9' <<<"$out"

echo "100 running squirrel squirrel 0.18.0" > "$PCT_FIXTURE"
on_terminal ""
kept() { cancelled && grep -q 'LXC 100  squirrel  v0\.18\.0' <<<"$out" && names_update 100; }
check "17 a Squirrel exists: Enter changes nothing" kept
menu
on_terminal 2
second_install() { [ "$rc" = 0 ] && installs && ! grep -q Cancelled <<<"$out" && names_update "<ctid>"; }
check "18 2 installs a second one" second_install
on_terminal 1
check "19 1 cancels" cancelled
on_terminal 'u\n'
check "20 another answer is asked again" cancelled
asked_twice() { [ "$(grep -o 'Enter: 1): ' <<<"$out" | wc -l)" = 2 ]; }
check "20b the question is asked twice" asked_twice

printf '%s\n' "100 running squirrel squirrel 0.18.0" "102 running squirrel2 prod;squirrel 0.17.0" \
    "103 stopped old squirrel 0.16.0" "104 running empty squirrel -" > "$PCT_FIXTURE"
on_terminal ""
all_listed() {
    cancelled && grep -q 'LXC 100  squirrel  v0\.18\.0' <<<"$out" && grep -q 'LXC 102  squirrel2  v0\.17\.0' <<<"$out" \
        && names_update 100 && names_update 102
}
check "21 each one is named with its release and its help" all_listed
menu
stopped_named() {
    local start help
    start="$(grep -n 'LXC 103  old  stopped.*pct start 103' <<<"$out" | cut -d: -f1)"
    help="$(grep -n 'pct enter 103 ' <<<"$out" | cut -d: -f1)"
    [ -n "$start" ] && [ -n "$help" ] && [ "$start" -lt "$help" ]
}
check "22 a stopped container is named with pct start before the help" stopped_named
not_offered() { ! grep -q 'LXC 104' <<<"$out"; }
check "23 no /opt/squirrel/current: not listed" not_offered

GITHUB_TAG=""
on_terminal 2
no_answer() { [ "$rc" = 1 ] && grep -q 'no answer from https://github.com/droosma/squirrel/releases/latest' <<<"$out" && ! installs; }
check "24 no answer from GitHub: stop before create" no_answer
no_tag() { [ "$rc" = 1 ] && grep -q 'names no release' <<<"$out" && ! installs; }
GITHUB_TAG=nightly
on_terminal 2
check "25 a location that is no version is refused" no_tag
GITHUB_TAG=v7.8.9-rc1
on_terminal 2
check "25b a pre-release as the newest one is refused" no_tag
GITHUB_TAG=v7.8.9

check_before_create() {
    local asked create
    asked="$(grep -n '+ curl -fsSIL https://github.com/droosma/squirrel/releases/download/v7\.8\.9/squirrel-7\.8\.9-linux-' <<<"$out" | head -n 1 | cut -d: -f1)"
    create="$(grep -n '+ pct create' <<<"$out" | head -n 1 | cut -d: -f1)"
    [ "$rc" = 0 ] && [ -n "$asked" ] && [ -n "$create" ] && [ "$asked" -lt "$create" ]
}
on_terminal 2
check "25c the release file is asked for before pct create" check_before_create

# A real run (no --dry-run): id says root, so only the release stops it.
printf '#!/bin/sh\necho 0\n' > "$stubs/id"
chmod +x "$stubs/id"
# real_run [VAR=value...]: an unattended install. Sets out and rc.
real_run() {
    : > "$PCT_LOG"; : > "$CURL_LOG"
    out="$(env "$@" "${run_env[@]}" bash "$script" --yes </dev/null 2>&1)"; rc=$?
}
# nothing_made <message>: the run stops with it and asks Proxmox for nothing.
nothing_made() { [ "$rc" = 1 ] && grep -q "$1" <<<"$out" && grep -q 'Nothing was made on this host' <<<"$out" && [ ! -s "$PCT_LOG" ]; }
real_run GITHUB_TAG=
check "25d no answer for the newest release: no container" nothing_made 'no answer from'
real_run ASSET_STATUS=
check "25e no answer for the release file: no container" nothing_made 'no answer from'
real_run ASSET_STATUS=403
check "25f 403: the address made too many requests" nothing_made '(HTTP 403): this address made too many requests\. Try again later\.'
real_run ASSET_STATUS=429 'ASSET_HEADER=Retry-After: 270'
check "25g 429 with Retry-After: the minutes" nothing_made 'Try again in 5 minutes\.'
real_run ASSET_STATUS=429 'ASSET_HEADER=retry-after: 30'
check "25h 429 with a short Retry-After" nothing_made 'Try again in 1 minute\.'
real_run ASSET_STATUS=404
check "25i 404: no file for this processor" nothing_made 'release v7\.8\.9 has no file for linux-'
real_run ASSET_STATUS=500
check "25j another status: no container" nothing_made '(HTTP 500)'
rm "$stubs/id"

: > "$PCT_LOG"
out="$("${run_env[@]}" bash "$script" </dev/null 2>&1)"; rc=$?
needs_yes() { [ "$rc" = 1 ] && grep -q 'give --yes' <<<"$out" && [ ! -s "$PCT_LOG" ]; }
check "26 no terminal: install needs --yes" needs_yes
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

# A stopped container only: still named, and still the choice before a second install.
echo "103 stopped old squirrel 0.16.0" > "$PCT_FIXTURE"
on_terminal ""
stopped_only() { cancelled && stopped_named; }
check "29 only a stopped container: Enter changes nothing" stopped_only
on_terminal 2
check "30 only a stopped container: 2 installs" second_install

# An install with own var_tags: the next run must find that container, also from before the script added the tag.
echo "101 running web web -" > "$PCT_FIXTURE"
run_env+=(var_tags=prod)
on_terminal ""
unset 'run_env[-1]'
tags="$(sed -n 's/^+ pct create .* --tags \([^ ]*\).*/\1/p' <<<"$out" | tr -d "\\")"
check "92 own var_tags: the new container also gets the tag squirrel" test "$tags" = "prod;squirrel"
echo "105 running squirrel $tags 0.18.0" > "$PCT_FIXTURE"
on_terminal ""
found() { cancelled && names_update 105; }
check "93 installed with var_tags=prod: the next run names it" found
echo "105 running squirrel prod 0.18.0" > "$PCT_FIXTURE"
on_terminal ""
check "94 a running Squirrel without the tag is named too" found
echo "105 stopped squirrel $tags 0.18.0" > "$PCT_FIXTURE"
on_terminal ""
check "95 installed with var_tags=prod and stopped: named, nothing changes" found

# A copy without ../install next to it downloads the install scripts, so the URL shows the tag.
mkdir -p "$TMP/alone/ct"
cp "$script" "$TMP/alone/ct/"
# tarball_run <name>: a dry run of a new install with a local tarball and no --version, with no answer from GitHub.
tarball_run() {
    : > "$CURL_LOG"
    : > "$TMP/$1"; : > "$TMP/$1.sha256"; : > "$TMP/$1.sigstore.json"
    out="$(GITHUB_TAG="" ASSET_STATUS="" "${run_env[@]}" bash "$TMP/alone/ct/squirrel.sh" --dry-run --tarball "$TMP/$1" </dev/null 2>&1)"; rc=$?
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
echo "tank zfspool active 100 0 31457280 0.00%"
echo "old dir inactive 0 0 0 0.00%"
EOF
cat > "$pve_stubs/pveam" <<'EOF'
#!/bin/sh
echo "pveam $*" >> "$PCT_LOG"
EOF
chmod +x "$pve_stubs"/*
guided_env=(env "PATH=$pve_stubs:$stubs:$PATH")
echo "101 running web web -" > "$PCT_FIXTURE"

# guided <answer>: a new install on a terminal where every question is typed, some wrong first. The last one is "Continue?".
# The GitHub client id comes from a variable, so its secret is asked.
guided() {
    : > "$PCT_LOG"
    local answers=(100 "" old tank 192.168.1.50/33 192.168.1.50/24 192.168.1.1 80a 8081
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
free_shown() { grep -q 'local-lvm  50\.0 GB free' <<<"$out" && grep -q 'tank  30\.0 GB free' <<<"$out"; }
check "36 storages listed with their free space" free_shown
check "37 a bad network is asked again" asked_again 'must be dhcp or a static address'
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
confirmed() { [ "$rc" = 0 ] && installs && grep -q -- '+ pct create 105 .*--rootfs tank:16' <<<"$out" && grep -q '+ pvesh create /cluster/backup' <<<"$out"; }
check "45 y at Continue creates the container" confirmed

# Without SQUIRREL_* variables: only the container, port and backup questions, and the end names the setup key.
: > "$PCT_LOG"
out="$(set -o pipefail; printf '%s\n' "" "" "" "" "" y | timeout 30 "${guided_env[@]}" script -qec "bash $script --dry-run" /dev/null | tr -d '\r')"; rc=$?
only_container() {
    [ "$rc" = 0 ] && installs && ! grep -q 'host name (\|client id\|client secret\|Allowed users,\|on or off\|setup-token' <<<"$out" \
        && grep -q 'Setup page *yes' <<<"$out" && grep -q 'open the setup link above' <<<"$out"
}
check "38 no login and no host name are asked, the end names the setup key" only_container
no_nginx_question() { ! grep -q 'nginx IP address' <<<"$out" && grep -q 'nginx address *asked in the setup page' <<<"$out"; }
check "38b no nginx address is asked in the terminal" no_nginx_question
out="$("${guided_env[@]}" SQUIRREL_NGINX_IP=10.0.0.1 SQUIRREL_GH_CLIENT_ID=id SQUIRREL_GH_CLIENT_SECRET=s SQUIRREL_ALLOWED_USERS=github:42 \
    var_backup=no bash "$script" --dry-run </dev/null 2>&1)"; rc=$?
no_setup() { [ "$rc" = 0 ] && installs && grep -q 'Setup page *no' <<<"$out" && ! grep -q 'open the setup link' <<<"$out"; }
check "42 a login with an allowed user: no setup" no_setup
out="$("${guided_env[@]}" SQUIRREL_NGINX_IP=10.0.0.1 SQUIRREL_GH_CLIENT_ID=id SQUIRREL_GH_CLIENT_SECRET=s var_backup=no \
    bash "$script" --dry-run </dev/null 2>&1)"; rc=$?
setup_opens() { [ "$rc" = 0 ] && grep -q 'Setup page *yes' <<<"$out" && grep -q 'open the setup link' <<<"$out"; }
check "88 a login without an allowed user: setup" setup_opens
# The installer has the same rule: every combination of a login and allowed users.
rule() { # rule <file> <users> <github id> <github secret> [nginx address]: prints setup or none
    ( eval "$(sed -n '/^needs_setup() {/,/^}/p' "$1")"
      SQUIRREL_NGINX_IP="${5-10.0.0.1}" SQUIRREL_ALLOWED_USERS="$2" SQUIRREL_GH_CLIENT_ID="$3" SQUIRREL_GH_CLIENT_SECRET="$4" SQUIRREL_MS_CLIENT_ID="" SQUIRREL_MS_CLIENT_SECRET=""
      if needs_setup; then echo setup; else echo none; fi )
}
rules() { local f; for f in "$script" deploy/proxmox/install/squirrel-install.sh; do
    [ "$(rule "$f" "" "" "") $(rule "$f" github:42 "" "") $(rule "$f" "" id s) $(rule "$f" github:42 id "") $(rule "$f" github:42 id s)" \
        = "setup setup setup setup none" ] || { echo "     wrong rule in $f"; return 1; }
    [ "$(rule "$f" github:42 id s "")" = setup ] || { echo "     no setup without an nginx address in $f"; return 1; }
done; }
check "89 setup opens unless the nginx address, a complete login and an allowed user are given" rules
private() { ( eval "$(sed -n '/^private_ipv4() {/,/^}/p' deploy/proxmox/install/squirrel.sh)"; private_ipv4 "$1" ); }
root_rule() {
    local value
    for value in 10.0.0.1 172.16.0.1 172.31.255.254 192.168.255.255; do private "$value" || { echo "refused: $value"; return 1; }; done
    for value in "" 203.0.113.7 172.15.0.1 172.32.0.1 100.64.0.1 127.0.0.1 169.254.1.1 fd00::5 "10.0.0.1 10.0.0.2" $'10.0.0.1\n10.0.0.2' \
        10.0.0.1,10.0.0.2 10.0.0.256 10.0.0.01 10.5 nginx "10.0.0.1;id"; do
        ! private "$value" || { echo "accepted: $value"; return 1; }
    done
}
check "89b root accepts one private IPv4 address only" root_rule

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
all_missing() { [ "$rc" = 1 ] && grep -q 'Missing: --yes' <<<"$out" && [ ! -s "$PCT_LOG" ]; }
check "52 no terminal and no --yes: the missing names are listed" all_missing

# --update only names the new way, with or without a terminal. id says root, so only the option stops the script.
printf '#!/bin/sh\necho 0\n' > "$stubs/id"
chmod +x "$stubs/id"
echo "100 running squirrel squirrel 0.18.0" > "$PCT_FIXTURE"
only_help() {
    [ "$rc" = 1 ] && [ "$out" = "Update Squirrel inside its container:  pct enter 100   then type: update
Command not found? When no job runs, type once:  /usr/local/bin/squirrel-backup   then: /usr/local/bin/squirrel-update" ] && [ ! -s "$PCT_LOG" ] && [ ! -s "$CURL_LOG" ]
}
# no_update <name> [option...]
no_update() {
    local name="$1"; shift
    : > "$PCT_LOG"; : > "$CURL_LOG"
    out="$("${run_env[@]}" bash "$script" --update 100 "$@" </dev/null 2>&1)"; rc=$?
    check "$name, no terminal" only_help
    echo "     output:"; printf '       %s\n' "${out//$'\n'/$'\n'       }"
    : > "$PCT_LOG"; : > "$CURL_LOG"
    out="$(set -o pipefail; timeout 30 "${run_env[@]}" script -qec "bash $script --update 100 $*" /dev/null </dev/null | tr -d '\r')"; rc=$?
    check "$name, on a terminal" only_help
}
no_update "67 --update changes nothing"
no_update "68 --update --yes changes nothing" --yes
no_update "69 --update --version changes nothing" --version v0.18.0
no_update "70 --update --tarball changes nothing" --tarball "$TMP/absent.tar.gz"
rm "$stubs/id"

# A step can end before the ticker has dropped the traps that it got from the script. It must stop all the same.
cat > "$TMP/ticker.sh" <<'STUB'
set -euo pipefail
eval "$(sed -n '/^ticker_start() {/,/^}/p;/^ticker_stop() {/,/^}/p' "$1")"
trap 'echo trapped' INT TERM
FRAME=() COLS=80 LOG=/dev/null TICKER=""
for ((i = 0; i < 500; i++)); do ticker_start; ticker_stop; done
STUB
ticker_stops() {
    out="$(timeout -s KILL 30 bash "$TMP/ticker.sh" "$script" 2>&1 3>/dev/null)" && return 0
    pkill -KILL -f "$TMP/ticker.sh"
    return 1
}
check "160 the ticker of a step that ends at once stops" ticker_stops
cat > "$TMP/late.sh" <<'STUB'
set -euo pipefail
eval "$(sed -n '/^ticker_start() {/,/^}/p;/^ticker_stop() {/,/^}/p' "$1")"
LOG="$2" COLS=80 TICKER="" FRAME=()
: > "$LOG"
exec 3>&1
ticker_start
sleep 1.5
echo '==> a late step' >> "$LOG"
sleep 1.5
ticker_stop
STUB
ticker_survives() { out="$(bash "$TMP/late.sh" "$script" "$TMP/late.log" 3>&1)"; grep -q '==> a late step' <<<"$out"; }
check "185 the ticker goes on while the log has no ==> line" ticker_survives

# The menu of ct/squirrel.sh (D895). Keys go into a pseudo-terminal (pty-keys.py). The stubs:
#   CT_LIST       "<ctid> <status> <name> <tags> <release or -> <address, slow or ->"  containers
#   CT_ROOTDIR    "<name> <free KiB>"                storages for a container disk
#   CT_BACKUPS    "<name> <type>"                    storages for backups
#   CT_OLD        "<ctid>..."                        ids that have a backup
#   CT_JOBS       the JSON of the backup jobs
#   CT_FREE       available memory in KiB
#   CT_INSTALL    fail, wait, nolink or network      what the installer does, or a network that does not come up
#   CT_UNREADABLE a backup storage that pvesm cannot list
#   CT_JOB_CREATE fail or wait                       what pvesh does when it creates the backup job

menu_stubs="$TMP/menu-stubs"
mkdir -p "$menu_stubs"
cat > "$menu_stubs/pct" <<'STUB'
#!/usr/bin/env bash
echo "pct $*" >> "$PCT_LOG"
field() { awk -v id="$1" -v n="$2" '$1 == id {print $n}' "$CT_LIST"; }
case "$1" in
    list) echo "VMID       Status     Lock         Name"; awk '{printf "%-10s %-23s %s\n", $1, $2, $3}' "$CT_LIST" ;;
    config)
        echo "hostname: $(field "$2" 3)"; echo "tags: $(field "$2" 4)"
        case "$(field "$2" 6)" in slow) sleep 20 ;; -) ;; dhcp) echo "net0: name=eth0,bridge=vmbr0,ip=dhcp" ;; *) echo "net0: name=eth0,bridge=vmbr0,ip=$(field "$2" 6)/24" ;; esac ;;
    exec)
        case "$*" in
            *"test -e"*) [ "$(field "$2" 5)" != - ] ;;
            *VERSION*) field "$2" 5 ;;
            *"hostname -I"*) echo "hostname-noise" >&2; echo "fd00::23 10.0.0.23 172.17.0.1 " ;;
            *getent*) [ "$CT_INSTALL" != network ] || sleep 30 ;;
            *--answers*)
                echo "LC_ALL=${LC_ALL:-}" >> "$PCT_LOG"
                echo "==> Installing packages"
                if [ -n "${CT_OUTPUT:-}" ]; then cat "$CT_OUTPUT"; sleep "${CT_OUTPUT_SLEEP:-0}"; fi
                [ "$CT_INSTALL" != wait ] || sleep 30
                if [ "$CT_INSTALL" = fail ]; then echo "error: apt-get failed"; exit 1; fi
                if [ "$CT_INSTALL" = nolink ]; then
                    printf '  Address: http://10.0.0.50:8080/setup\n  Key:     ABCD-EFGH-JKLM\n'
                    exit 0
                fi
                printf '\nSetup is open. Open this link:\n\nhttp://10.0.0.50:8080/setup#key=ABCD-EFGH-JKLM\n\nThe link works once, for 24 hours, from 10.0.0.0/24.\nTo type the key instead, open http://10.0.0.50:8080/setup\n  Key:     ABCD-EFGH-JKLM\n' ;;
        esac ;;
    create | start | push) ;;
    *) exit 1 ;;
esac
STUB
cat > "$menu_stubs/pvesm" <<'STUB'
#!/usr/bin/env bash
echo "pvesm $*" >> "$PCT_LOG"
head_line="Name Type Status Total Used Available %"
case "$1 $*" in
    status*"--content rootdir"*) echo "$head_line"; while read -r name free; do [ -z "$name" ] || echo "$name lvmthin active 0 0 $free 0%"; done <<<"$CT_ROOTDIR" ;;
    status*"--content backup"*) echo "$head_line"; while read -r name type; do [ -z "$name" ] || echo "$name $type active 0 0 104857600 0%"; done <<<"$CT_BACKUPS" ;;
    status*) echo "$head_line"; echo "local dir active 0 0 104857600 0%" ;;
    list*)
        [ "$2" != "$CT_UNREADABLE" ] || exit 1
        echo "Volid Format Type Size VMID"
        case " $CT_OLD " in *" ${*: -1} "*) echo "$2:backup/vzdump-lxc-${*: -1}.tar.zst tar.zst backup 1 ${*: -1}" ;; esac ;;
esac
STUB
cat > "$menu_stubs/pvesh" <<'STUB'
#!/usr/bin/env bash
echo "pvesh $*" >> "$PCT_LOG"
case "$*" in
    "get /cluster/nextid") echo 105 ;;
    "get /cluster/nextid --vmid 100") exit 1 ;;
    "get /cluster/backup "*) echo "$CT_JOBS" ;;
    "create /cluster/backup "*)
        case "$CT_JOB_CREATE" in
            fail) echo "500 storage does not exist" >&2; exit 2 ;;
            wait) sleep 30 ;;
        esac ;;
esac
STUB
cat > "$menu_stubs/pveam" <<'STUB'
#!/bin/sh
echo "pveam $*" >> "$PCT_LOG"
case "$1" in list) echo "local:vztmpl/ubuntu-24.04-standard_24.04-2_$(dpkg --print-architecture).tar.zst 120MB" ;; esac
STUB
printf '#!/bin/sh\necho 0\n' > "$menu_stubs/id"
cat > "$menu_stubs/free" <<'STUB'
#!/bin/sh
echo "              total used free shared cache available"
echo "Mem: 0 0 0 0 0 $CT_FREE"
STUB
cat > "$menu_stubs/whiptail" <<'STUB'
#!/bin/sh
echo "$0 called" >> "$PCT_LOG"
exit 1
STUB
cp "$menu_stubs/whiptail" "$menu_stubs/dialog"
chmod +x "$menu_stubs"/*
# The system dpkg: the stub of the first cases is a shell function and does not reach the script.
unset -f dpkg pveam pvesm curl

# The terminal is asked for its state before and after the script, so every case checks that it comes back.
cat > "$TMP/in-terminal.sh" <<'STUB'
trap : HUP INT
stty -a > "$STTY_BEFORE"
if [ -n "${CT_PIPE:-}" ]; then
    cat "$1" | bash -s -- "${@:2}"
else
    bash "$@"
fi
rc=$?
stty -a > "$STTY_AFTER"
exit "$rc"
STUB
export STTY_BEFORE="$TMP/stty.before" STTY_AFTER="$TMP/stty.after" SCREEN="$TMP/screen.bin"
export CT_LIST="$TMP/ct.list" CT_ROOTDIR CT_BACKUPS CT_OLD CT_JOBS CT_FREE CT_INSTALL CT_UNREADABLE CT_JOB_CREATE

defaults() {
    echo "101 running npm web;nginxproxymanager - 10.0.0.7" > "$CT_LIST"
    CT_ROOTDIR="local-lvm 52428800" CT_BACKUPS="local dir" CT_OLD="" CT_JOBS="[]" CT_FREE=8388608 CT_INSTALL="" CT_UNREADABLE="" CT_JOB_CREATE=""
    ROWS=24 COLS=80 MENU_ENV=() MENU_ARGS=()
}

# press <step>...: runs the script with these key presses. Sets rc, out (the text of the screen) and created.
press() {
    : > "$PCT_LOG"; : > "$SCREEN"; rm -f "$STTY_BEFORE" "$STTY_AFTER"
    mkdir -p "$TMP/logs"; rm -f "$TMP"/logs/*
    out="$(python3 deploy/test/pty-keys.py "$ROWS" "$COLS" "$SCREEN" "$@" -- \
        env -u SQUIRREL_NGINX_IP -u NO_COLOR -u LC_ALL -u LC_CTYPE "PATH=$menu_stubs:$stubs:$PATH" TERM=xterm-256color LANG=C.UTF-8 TMPDIR="$TMP/logs" "${MENU_ENV[@]}" \
        bash "$TMP/in-terminal.sh" "$script" "${MENU_ARGS[@]}" 2>&1)"; rc=$?
    out="$out$(sed 's/\x1b\[[0-9;?]*[A-Za-z]//g' "$SCREEN" | tr -d '\r')"
    created="$(grep '^pct create' "$PCT_LOG")"
}

# The terminal is as before: its settings, the cursor and the normal screen.
given_back() {
    local bytes on off
    # The size is left out: a test resizes the window.
    local size='s/rows [0-9]*; columns [0-9]*;//'
    [ "$(sed "$size" "$STTY_BEFORE")" = "$(sed "$size" "$STTY_AFTER")" ] || return 1
    bytes="$(tr '\033\r\n' 'E  ' < "$SCREEN")"
    for on in '?25h:?25l' '?1049l:?1049h'; do
        off="${on#*:}" on="${on%:*}"
        [[ "$bytes" != *"E[$off"* ]] && continue
        [[ "${bytes##*"E[$off"}" == *"E[$on"* ]] || return 1
    done
}
in_menu() { grep -q $'\e\[?1049h' "$SCREEN"; }
# as_created <regex>...: the pct create line has each of them.
as_created() { local part; for part in "$@"; do grep -q -- "$part" <<<"$created" || return 1; done; }
unchanged() { [ "$rc" = 0 ] && [ -z "$created" ] && ! grep -q '^pct start\|^pct push\|^pvesh create' "$PCT_LOG" && grep -q 'Cancelled: nothing changed' <<<"$out" && given_back; }
installed() { [ "$rc" = 0 ] && [ -n "$created" ] && in_menu && given_back; }
shows() { local part; for part in "$@"; do grep -q -- "$part" <<<"$out" || { echo "     not on the screen: $part"; return 1; }; done; }
tail_of() { sed -n '/\x1b\[?1049l/,$p' "$SCREEN" | tr -d '\r'; }
enter='send:\r' down='send:j' esc='send:\x1b' ctrlc='send:\x03' erase='send:\x15'
first='expect:Cancel'
done_screen=('expect:Enter closes' "$enter")
to_nginx=("$down" "$enter" 'expect:Back' "$down" "$down" "$down" "$down" "$down" "$down" "$down" "$down" "$down" "$down" "$enter")
from_nginx_value=('expect:Back' "$down" "$down" "$down" "$down" "$down" "$enter")

# Enter on each screen only.
defaults
press "$first" "$enter" "${done_screen[@]}"
only_enter() {
    installed && as_created '^pct create 105 ' '--cores 2 ' '--memory 3072 ' '--swap 1024 ' '--rootfs local-lvm:16 ' \
        '--net0 name=eth0,bridge=vmbr0,ip=dhcp ' '--hostname squirrel ' && ! grep -q '^pvesh create' "$PCT_LOG"
}
check "110 Enter on the first screen creates the defaults" only_enter
echo "     $created"
on_screen() {
    shows 'Container *105, named squirrel' '2 cores, 3072 MB, swap 1024 MB' '16 GB on local-lvm' 'DHCP on vmbr0' \
        '10.0.0.7, app port 8080' 'Daily backup *no' 'Release *v7.8.9' 'found in LXC 101 (npm)' 'reserve the address'
}
check "111 each default is on the first screen" on_screen
link_last() {
    local after; after="$(tail_of)"
    grep -qx 'http://10.0.0.50:8080/setup#key=ABCD-EFGH-JKLM' <<<"$after" && grep -q 'pct enter 105   then type: update' <<<"$after"
}
check "112 the link and the update line stay in the normal screen" link_last
for key in 'send:\x1b' 'send:\x03'; do
    press "$first" "$enter" 'expect:Enter closes' "$key"
    stays() { [ "$rc" = 0 ] && given_back && link_last && ! grep -q 'Cancelled' <<<"$out"; }
    check "112b leaving the last screen with Escape or Ctrl+C keeps the link" stays
done
press "$first" "$enter" 'expect:Enter closes' "$enter"
no_secret_in_log() {
    local log; log="$(echo "$TMP"/logs/squirrel-install-*.log)"
    grep -q 'Installing packages' "$log" && ! grep -q 'ABCD-' "$log" && grep -q 'not written to the log' "$log"
}
check "113 the output is in the log, the key is not" no_secret_in_log
no_dialog() { ! grep -qE '(whiptail|dialog) called$' "$PCT_LOG"; }
check "114 whiptail and dialog are never called" no_dialog

# An installer that prints no setup link.
defaults
CT_INSTALL=nolink
press "$first" "$enter" "${done_screen[@]}"
address_and_key() {
    local after log; after="$(tail_of)"; log="$(echo "$TMP"/logs/squirrel-install-*.log)"
    installed && grep -qx 'Address: http://10.0.0.50:8080/setup' <<<"$after" && grep -qx 'Key: ABCD-EFGH-JKLM' <<<"$after" \
        && ! grep -q '#key=' <<<"$after" && grep -q 'not written to the log' "$log" && ! grep -q 'ABCD-' "$log"
}
check "114b no setup link: the address and the key stay, the key is not in the log" address_and_key

# Change the disk and the memory, a bad value first. Disk is the third value, Memory the sixth.
defaults
press "$first" "$down" "$enter" 'expect:Back' "$down" "$down" "$enter" 'expect:Ctrl+U' "$erase" 'send:8G' "$enter" 'expect:without a unit' \
    "$erase" 'send:32' "$enter" 'expect:Back' "$down" "$down" "$down" "$enter" 'expect:Ctrl+U' "$erase" 'send:0' "$enter" 'expect:without a unit' \
    'send:\x7f4096x\x7f' "$enter" 'expect:Back' 'send:bbb' "$enter" "$first" "$enter" "${done_screen[@]}"
changed() { installed && as_created '--rootfs local-lvm:32 ' '--memory 4096 '; }
check "115 a bad value shows the reason, then the new disk and memory" changed
echo "     $created"

# Every other value in the list.
defaults
CT_ROOTDIR="local-lvm 52428800
tank 104857600" CT_BACKUPS="local dir
pbs pbs"
# to <value number>: the keys from the marked value to that one. The list keeps its mark and has 16 lines.
at=0
to() { local i; keys=(); for ((i = 0; i < ($1 - at + 16) % 16; i++)); do keys+=("$down"); done; keys+=("$enter"); at=$1; }
value() { to "$1"; every+=('expect:Back' "${keys[@]}" 'expect:Ctrl+U' "$erase" "send:$2" "$enter"); }
pick() { to "$1"; every+=('expect:Back' "${keys[@]}" 'expect:Esc cancel' "${@:2}"); }
every=("$first" "$down" "$enter")
value 0 200
value 1 box
pick 3 "$down" "$enter"
pick 4 "$enter"
value 6 2048
value 7 4
to 8; every+=('expect:Back' "${keys[@]}" 'expect:Ctrl+U' "$erase" 'send:192.168.1.50/24' "$enter" 'expect:Ctrl+U' 'send:192.168.1.1' "$enter")
value 9 vmbr1
value 10 10.0.0.9
value 11 8081
pick 12 "$down" "$enter"
pick 12 'send:k' "$enter"
pick 13 'send:l' "$enter"
value 14 04:30
to 15
press "${every[@]}" 'expect:Back' "${keys[@]}" "$first" "$enter" "${done_screen[@]}"
all_changed() {
    installed && as_created '^pct create 200 ' '--hostname box ' '--rootfs tank:16 ' '--swap 2048 ' '--cores 4 ' 'bridge=vmbr1,ip=192.168.1.50/24,gw=192.168.1.1' \
        && grep -q '^pvesh create /cluster/backup --vmid 200 --schedule 04:30 --storage local ' "$PCT_LOG" \
        && grep -q '8081' <<<"$(tail_of)"
}
check "116 every value can be changed in the list" all_changed

# Escape, Ctrl+C and Cancel on each screen.
defaults
press "$first" "$down" "$down" "$enter"; check "117 Cancel on the first screen" unchanged
press "$first" 'send:c' 'send:c' "$enter"; check "118 the first letter jumps, c twice is Cancel" unchanged
for key in "$esc" "$ctrlc"; do
    name=Escape; [ "$key" = "$esc" ] || name=Ctrl+C
    defaults
    press "$first" "$key"; check "119 $name on the first screen" unchanged
    press "$first" "$down" "$enter" 'expect:Back' "$key"; check "120 $name in the list of values" unchanged
    press "$first" "$down" "$enter" 'expect:Back' "$enter" 'expect:Ctrl+U' "$key"; check "121 $name in a box" unchanged
    press "$first" "$down" "$enter" 'expect:Back' 'send:d' "$enter" 'expect:Ctrl+U' "$key"; check "122 $name in the box of the disk" unchanged
    echo "101 running web web - 10.0.0.7" > "$CT_LIST"
    press "$first" "${to_nginx[@]}" 'expect:No nginx container' "$key"; check "123 $name on the nginx question" unchanged
    echo "100 running squirrel squirrel 0.18.0 -" > "$CT_LIST"
    press 'expect:Install a second Squirrel' "$key"; check "124 $name on the installed Squirrel" unchanged
done
defaults
echo "100 running squirrel squirrel 0.18.0 -" > "$CT_LIST"
press 'expect:Install a second Squirrel' "$enter"
old_help() { unchanged && grep -q 'pct enter 100   then type: update' <<<"$(tail_of)"; }
check "125 an installed Squirrel: Enter cancels, the help stays" old_help
press 'expect:Install a second Squirrel' "$down" "$enter" "$first" "$enter" "${done_screen[@]}"
check "126 an installed Squirrel: a second one" installed

# The id.
defaults
CT_OLD="105 106"
press "$first" "$enter" "${done_screen[@]}"
next_without() { installed && as_created '^pct create 107 ' && shows 'Id 105, 106 is free but has backups'; }
check "127 the next free id has backups: the next one without" next_without
echo "     $created"
MENU_ENV=(var_ctid=105)
press "$first" "$enter" "${done_screen[@]}"
chosen_with_backups() { installed && as_created '^pct create 105 ' && shows 'Id 105 has backups: they mix' && ! grep -q 'so it is skipped' <<<"$out"; }
check "127b a chosen id with backups: a warning, not a skip" chosen_with_backups

defaults
CT_BACKUPS="local dir
offsite dir" CT_UNREADABLE=offsite
press "$first" "$enter" "${done_screen[@]}"
unread() { installed && as_created '^pct create 105 ' && shows 'The backups on storage offsite could not be read.'; }
check "127c a backup storage that cannot be read: a note, the install goes on" unread

# nginx: found; none; two; a container that does not answer.
defaults
echo "101 running web web -  10.0.0.7" > "$CT_LIST"
press "$first" "$enter" "${done_screen[@]}"
not_asked() { installed && shows 'asked in setup, app port' 'the setup page asks for its address' && ! grep -q 'No nginx container' <<<"$out"; }
check "128 no nginx: nothing is asked, the setup page asks" not_asked
press "$first" "${to_nginx[@]}" 'expect:No nginx container' 'send:10.0.0.300' "$enter" 'expect:must be an IPv4' "$erase" 'send:10.0.0.1' "$enter" \
    "${from_nginx_value[@]}" "$first" "$enter" "${done_screen[@]}"
typed() { installed && shows '10.0.0.1, app port'; }
check "128a no nginx: its address can still be changed in the list" typed
echo "101 running npm web;nginxproxymanager - dhcp" > "$CT_LIST"
press "$first" "$enter" "${done_screen[@]}"
from_dhcp() { installed && shows '10.0.0.23, app port' 'found in LXC 101 (npm)' && grep -q '^pct exec 101 -- hostname -I' "$PCT_LOG" && ! grep -q 'hostname-noise' "$SCREEN"; }
check "128b an nginx container on DHCP: its first IPv4 address" from_dhcp
printf '%s\n' "101 running npm web;nginxproxymanager - 10.0.0.7" "102 running nginx-two web - 10.0.0.8" "103 stopped nginx web - 10.0.0.9" > "$CT_LIST"
press "$first" "$enter" "${done_screen[@]}"
none_of_two() { installed && shows 'asked in setup, app port'; }
check "129 two nginx containers: none is taken, the setup page asks" none_of_two
press "$first" "${to_nginx[@]}" 'expect:Another address' "$down" "$enter" "${from_nginx_value[@]}" "$first" "$enter" "${done_screen[@]}"
from_list() { installed && shows '10.0.0.8, app port' 'found in LXC 102 (nginx-two)' && ! grep -q '10\.0\.0\.9' <<<"$out"; }
check "129b two nginx containers: the list in Change has the running ones" from_list
press "$first" "${to_nginx[@]}" 'expect:Another address' 'send:a' "$enter" 'expect:Ctrl+U' 'send:10.0.0.3' "$enter" "${from_nginx_value[@]}" "$first" "$enter" "${done_screen[@]}"
check "130 another address than the list" shows '10.0.0.3, app port'
printf '%s\n' "101 running nginx web - slow" "102 running edge nginx - 10.0.0.8" > "$CT_LIST"
started=$SECONDS
press "$first" "$enter" "${done_screen[@]}"
skipped() { installed && shows '10.0.0.8, app port' && [ $((SECONDS - started)) -lt 18 ]; }
check "131 a container that does not answer is skipped after the time limit" skipped

# Storage.
defaults
CT_ROOTDIR="local-lvm 1048576
small 20971520
big 104857600"
press "$first" "$enter" "${done_screen[@]}"
most_room() { installed && as_created '--rootfs big:16 '; }
check "132 local-lvm too small: the storage with the most room" most_room
CT_ROOTDIR="tank 20971520"
press "$first" "$enter" "${done_screen[@]}"
other() { installed && as_created '--rootfs tank:16 '; }
check "133 no local-lvm: another storage" other
CT_ROOTDIR="local-lvm 1048576"
press
no_room() { [ "$rc" = 1 ] && [ -z "$created" ] && shows 'no active storage for containers has 16 GB free' && given_back; }
check "134 no storage with room: a message before anything changes" no_room

# Backup and memory.
defaults
CT_BACKUPS="local dir
tower pbs" CT_JOBS='[{"enabled":1,"prune-backups":{"keep-last":"1"},"vmid":"101,102","id":"a"}]' CT_FREE=2097152
press "$first" "$enter" "${done_screen[@]}"
pbs_default() {
    installed && grep -q '^pvesh create /cluster/backup --vmid 105 --schedule 03:00 --storage tower ' "$PCT_LOG" \
        && shows 'yes, 03:00 on tower' 'does not include Squirrel' 'host has 2048 MB memory available'
}
check "135 a pbs storage, a job with a list of guests, little memory" pbs_default
defaults
CT_JOBS='[{"all":1,"enabled":1,"id":"a"},{"enabled":0,"vmid":"101","id":"b"}]'
press "$first" "$enter" "${done_screen[@]}"
no_advice() { installed && ! grep -q 'does not include\|memory available\|has backups' <<<"$out" && ! grep -q '^pvesh create' "$PCT_LOG"; }
check "136 no pbs, a job for all guests: no backup and no advice" no_advice

# Variables: no question for them, and they are checked.
defaults
MENU_ENV=(var_ctid=150 var_storage=local-lvm var_ram=6144 var_swap=0 var_disk=20 var_cpu=3 var_net=10.1.0.5/24 var_gateway=10.1.0.1
    var_backup=yes var_backup_storage=local var_backup_schedule=01:00 var_hostname=box SQUIRREL_NGINX_IP=10.9.9.9 SQUIRREL_PORT=9000
    SQUIRREL_HOSTNAME=s.example SQUIRREL_GH_CLIENT_ID=gh-id SQUIRREL_GH_CLIENT_SECRET=gh-secret SQUIRREL_CLAUDE_TOKEN=token-value)
press "$first" "$enter" "${done_screen[@]}"
from_variables() {
    installed && as_created '^pct create 150 ' '--memory 6144 ' '--swap 0 ' '--cores 3 ' '--rootfs local-lvm:20 ' 'gw=10.1.0.1' '--hostname box ' \
        && shows '10.9.9.9, app port 9000' 's.example' 'client id gh-id, secret set' 'Claude token *set' \
        && ! grep -q 'gh-secret\|token-value' "$SCREEN" "$TMP"/logs/*
}
check "137 a variable for each value: no question, no secret on the screen or in the log" from_variables
MENU_ENV=(var_ctid=100)
press
taken() { [ "$rc" = 1 ] && [ -z "$created" ] && shows 'var_ctid is the id of an existing' && given_back; }
check "138 a variable is checked in the menu" taken
for bad_value in SQUIRREL_NGINX_IP=10.0.0.999 var_net=foo var_gateway=nope SQUIRREL_PORT=0 var_backup=maybe; do
    MENU_ENV=("$bad_value")
    press
    refused() { [ "$rc" = 1 ] && [ -z "$created" ] && ! grep -q '^pveam download\|^pvesh create' "$PCT_LOG" && shows "error: ${bad_value%%=*} " && given_back; }
    check "138b a bad $bad_value stops before the first change" refused
done
MENU_ENV=(var_net=10.1.0.5/24 SQUIRREL_GH_CLIENT_ID=gh-id)
press 'expect:The gateway of' 'send:10.1.0.1' "$enter" 'expect:client secret' 'send:hidden-secret' "$enter" "$first" "$enter" "${done_screen[@]}"
asked_missing() { installed && as_created 'gw=10.1.0.1' && ! grep -q 'hidden-secret' "$SCREEN" "$TMP"/logs/*; }
check "139 a missing gateway and secret are asked, the secret is not shown" asked_missing

# The plain forms.
defaults
MENU_ENV=(TERM=dumb)
text_run=('expect:Container id' "$enter" 'expect:Storage [' "$enter" 'expect:Network' "$enter" 'expect:App port' "$enter" 'expect:yes or no' "$enter" 'expect:Continue?' 'send:y\r')
text_same() { [ "$rc" = 0 ] && ! in_menu && as_created '^pct create 105 ' '--memory 3072 ' '--rootfs local-lvm:16 ' && given_back; }
press "${text_run[@]}"; check "140 TERM=dumb: the text questions, the same result" text_same
defaults; ROWS=17
press "${text_run[@]}"; check "141 a window of 17 rows: the text questions" text_same
defaults; COLS=59
press "${text_run[@]}"; check "142 a window of 59 columns: the text questions" text_same
defaults; ROWS=18 COLS=60
press "$first" "$enter" "${done_screen[@]}"
smallest() { installed && shows '105, named squirrel' '16 GB on local-lvm' 'Daily backup *no' 'v7.8.9'; }
check "143 60 by 18: the menu with every value" smallest
defaults
# The lines that the menu drew are narrower than the window: none wraps.
drawn() { sed 's/\x1b\[[0-9;]*H/\n/g; s/\x1b\[[0-9;?]*[A-Za-z]//g' "$SCREEN" | tr '\r' '\n' | sed -n '/_  (/,/Esc cancel/p'; }
defaults; COLS=60
long=nginx-proxy-manager-for-the-house-and-the-shed
printf '%s\n' "101 running $long web - 10.0.0.7" "102 running nginx-two web - 10.0.0.8" > "$CT_LIST"
press "$first" "${to_nginx[@]}" 'expect:Another address' "$enter" "${from_nginx_value[@]}" "$first" "$enter" "${done_screen[@]}"
narrow() {
    installed && drawn | grep -q '(o.o) *Install Squirrel' && drawn | grep -q "> 10.0.0.7  LXC 101" \
        && ! drawn | LC_ALL=C.UTF-8 grep '.\{60\}'
}
check "143b 60 columns: a long title and a long choice are cut" narrow
defaults
MENU_ENV=(LANG=C)
press "$first" "$enter" "${done_screen[@]}"
ascii() { installed && grep -q '+------' "$SCREEN" && ! grep -q '╭\|│' "$SCREEN"; }
check "144 no UTF-8 locale: ASCII boxes" ascii
defaults
press "$first" "$enter" "${done_screen[@]}"
boxes() { installed && grep -q '╭───' "$SCREEN" && grep -q '38;5;64m' "$SCREEN"; }
check "145 UTF-8: box characters and the colours" boxes
MENU_ENV=(NO_COLOR=1)
press "$first" "$enter" "${done_screen[@]}"
plain() { installed && ! grep -q '38;5\|\[1;' "$SCREEN" && shows '> Install'; }
check "146 NO_COLOR: no colour, the marker stays" plain

# SIGHUP, resize, a split arrow key, keys typed ahead.
defaults
press "$first" 'hup'
hung_up() { [ "$rc" = 129 ] && [ -z "$created" ] && given_back; }
check "147 SIGHUP gives the terminal back" hung_up
press "$first" "$down" "$enter" 'expect:Back' "$enter" 'expect:Ctrl+U' 'hup'
check "148 SIGHUP in a box" hung_up
press "$first" 'resize:30x100' 'expect:Cancel' 'sleep:1' "$enter" "${done_screen[@]}"
redrawn() { installed && grep -qF $'\e[30;1H' "$SCREEN"; }
check "149 a resized window is drawn again" redrawn
press "$first" 'send:\x1b' 'sleep:0.3' 'send:[B' 'expect:> Change' "$enter" 'expect:Back' "$ctrlc"
one_step() { unchanged && ! grep -qx ' > Cancel' <<<"$out"; }
check "150 an arrow key in two parts is one step" one_step
press 'type:jj\r' "$first" 'sleep:0.5' "$enter" "${done_screen[@]}"
check "151 keys typed ahead choose nothing" installed
press "$first" 'send:\x1b[B' 'send:\x1bOB' 'send:\x1b[A' 'expect:> Change' 'sleep:0.3' "$ctrlc"
check "152 the arrow keys of both modes" unchanged

# --yes and --dry-run on a terminal.
defaults
MENU_ARGS=(--yes)
press
check "153 --yes on a terminal: no proposal, the install" installed
MENU_ARGS=(--dry-run)
press "$first" "$enter"
dry() { [ "$rc" = 0 ] && [ -z "$created" ] && shows '+ pct create 105 ' 'memory 3072' && ! grep -q '^pveam\|^pct start' "$PCT_LOG" && given_back; }
check "154 --dry-run shows the same proposal and changes nothing" dry
defaults
MENU_ENV=(CT_PIPE=1) MENU_ARGS=(--dry-run)
press "$first" "$enter"
check "155 curl ... | bash: the keys come from the terminal" dry

# The install fails or is stopped.
defaults
CT_INSTALL=fail
press "$first" "$enter"
failed_install() {
    [ "$rc" = 1 ] && given_back && shows 'The install failed' 'error: apt-get failed' 'pct stop 105; pct destroy 105'
}
check "156 the install fails: the last lines and how to remove the container" failed_install
defaults
CT_INSTALL="wait"
press "$first" "$enter" 'expect:Ctrl+C stops' 'sleep:3' "$ctrlc"
stopped_install() { [ "$rc" = 130 ] && given_back && shows 'Stopped. The last lines' 'Installing packages' 'pct destroy 105'; }
check "157 Ctrl+C during the install" stopped_install
press "$first" "$enter" 'expect:Ctrl+C stops' 'sleep:3' 'hup'
closed() { [ "$rc" = 129 ] && given_back; }
check "158 the window closes during the install" closed
CT_INSTALL=network
press "$first" "$enter" 'expect:Ctrl+C stops' 'sleep:3' "$ctrlc"
clean_line() { [ "$rc" = 130 ] && given_back && grep -qF '  ==> Waiting for the network' "$SCREEN"; }
check "159 a msg line is on the progress screen without colour codes" clean_line

# The backup job is the last step: the container works, so the link stays.
job_missing() {
    local after; after="$(tail_of)"
    [ "$rc" = 0 ] && given_back && link_last && grep -q '^pvesh create /cluster/backup' "$PCT_LOG" \
        && grep -q 'The backup job was not made, the rest is installed' <<<"$after" && ! grep -q 'install failed\|pct destroy' <<<"$out"
}
defaults
CT_BACKUPS="tower pbs" CT_JOB_CREATE=fail
press "$first" "$enter" "${done_screen[@]}"
check "160 the backup job fails: a warning and the setup link" job_missing
defaults
CT_BACKUPS="tower pbs" CT_JOB_CREATE="wait"
press "$first" "$enter" 'expect:[ >> ] Set the backup job' 'sleep:2' "$ctrlc"
check "161 Ctrl+C in the backup job: the setup link stays" job_missing
defaults
CT_BACKUPS="tower pbs" CT_JOB_CREATE=fail MENU_ENV=(TERM=dumb)
press "${text_run[@]}"
job_missing_text() { [ "$rc" = 0 ] && shows 'The backup job was not made' 'open the setup link above' 'then type: update' && given_back; }
check "162 text questions: the backup job fails, the install still ends well" job_missing_text
defaults
CT_BACKUPS="tower pbs" CT_JOB_CREATE="wait" MENU_ENV=(TERM=dumb)
press "${text_run[@]}" 'expect:link works' 'sleep:3' "$ctrlc"
job_stopped_text() { [ "$rc" = 0 ] && shows 'The backup job was not made' && ! grep -q 'nothing changed\|pct destroy' <<<"$out" && given_back; }
check "163 text questions: Ctrl+C in the backup job" job_stopped_text

# The end of the install says what needs attention (#913).
says() { printf '%s\n' "$@" > "$TMP/output"; }
# end_of <output line...>: an install whose container writes these lines. after: the normal screen after the menu closed.
end_of() {
    defaults
    says "$@"
    MENU_ENV=(CT_OUTPUT="$TMP/output")
    press "$first" "$enter" "${done_screen[@]}"
    after="$(tail_of)"
    log="$(echo "$TMP"/logs/squirrel-install-*.log)"
}
well() { installed && grep -qx 'Everything went well.' <<<"$after" && grep -qx "Log: $log" <<<"$after" && ! grep -q 'to know' <<<"$after"; }
# things <count text> <line...>: the list holds exactly these lines, above the setup link, and names the log.
things() {
    local expected; expected="$(printf -- '- %s\n' "${@:2}")"
    installed && grep -qx "Installed. $1 to know:" <<<"$after" && [ "$(grep '^- ' <<<"$after")" = "$expected" ] \
        && grep -qx "Log: $log" <<<"$after" && ! grep -q 'Everything went well' <<<"$after" \
        && [ "$(grep -n '^Log: ' <<<"$after" | cut -d : -f 1)" -lt "$(grep -n '^http.*#key=' <<<"$after" | cut -d : -f 1)" ]
}
end_of "==> Done."
check "170 no message: everything went well" well
check "171 the commands in the container get a locale that it has" grep -qx 'LC_ALL=C.UTF-8' "$PCT_LOG"
check "172 the log explains the nesting warning" grep -q 'leaves nesting off on purpose' "$log"
printf '%s\n' "$after"
perl_lines=('perl: warning: Setting locale failed.' 'perl: warning: Please check that your locale settings:' 'perl: warning: Falling back to the standard locale ("C").')
end_of 'fail: Microsoft.EntityFrameworkCore.Database.Command[20102]' '      Failed executing DbCommand (5ms) [Parameters=[]]' \
    '      FROM "__EFMigrationsHistory"' 'WARN: Systemd 255 detected. You may need to enable nesting.' 'Task finished with 1 warning(s)!' \
    "${perl_lines[@]}" 'warning: yt-dlp is not installed yet, the nightly job retries' 'yt-dlp none -> 2026.12.01' \
    'update-alternatives: warning: skip creation of /usr/share/man/man1/x.1.gz' \
    'E: Could not get lock /var/lib/apt/lists/lock. It is held by process 12679 (perl)' 'E: Unable to lock directory /var/lib/apt/lists/' \
    'E: Unable to acquire the dpkg frontend lock (/var/lib/dpkg/lock-frontend), is another process using it?'
check "173 the messages of a good install: everything went well" well
ytdlp_thing='yt-dlp is missing, so videos wait. Nothing to do: the nightly job retries.'
end_of 'error: download of yt-dlp_linux failed' 'warning: yt-dlp is not installed yet, the nightly job retries'
check "174 a failed yt-dlp download: one thing to know" things '1 thing' "$ytdlp_thing"
end_of '  WARNING: You have not turned on protection against thin pools running out of space.' \
    '  WARNING: Sum of all thin volume sizes (48.00 GiB) exceeds the size of thin pool pve/data.' \
    '  WARNING: Set activation/thin_pool_autoextend_threshold below 100 to trigger automatic extension of thin pools before they get full.' \
    'warning: no Chrome for Testing build for aarch64: the browser fallback stays off' \
    'warning: no Claude Code token, every summary gets blocked-auth until you set it' \
    'warning: --skip-provenance: the build provenance of squirrel.tar.gz is not checked'
check "175 each known message has our words" things '4 things' \
    'Proxmox thin pool can run full: check the host storage (not Squirrel).' \
    'No browser fallback: there is no Chrome for this processor. Nothing to do.' \
    'No Claude Code token, so summaries wait: set it in Squirrel under Settings.' \
    'Provenance not checked (--skip-provenance). Nothing to do if that was meant.'
printf '%s\n' "$after"
end_of 'error: download of yt-dlp_linux failed' 'warning: yt-dlp is not refreshed, the installed version stays, the nightly job retries'
check "182 a yt-dlp that was not refreshed: the installed version stays" things '1 thing' \
    'yt-dlp was not refreshed, the installed version stays. Nothing to do: the nightly job retries.'
end_of 'Warning: the unit file changed on disk' 'Error: something failed' 'W: Some index files failed to download' 'E: Sub-process returned an error code'
check "183 the warnings of systemctl, curl and apt are shown as they are" things '4 things' 'Warning: the unit file changed on disk' \
    'Error: something failed' 'W: Some index files failed to download' 'E: Sub-process returned an error code'
end_of $'\e[1;31mwarning:\e[0m something odd' 'WARN: another odd thing'
check "176 an unknown message is shown as it is, without colours" things '2 things' 'warning: something odd' 'WARN: another odd thing'
end_of 'warning: a service did not restart' 'warning: a service did not restart' 'warning: a service did not restart'
check "177 the same message three times is one thing" things '1 thing' 'warning: a service did not restart'
end_of '  Key:     ABCD-EFGH-JKLM' 'warning: no answer for http://10.0.0.50:8080/setup#key=ABCD-EFGH-JKLM' 'error: the key ABCD-EFGH-JKLM was refused'
key_hidden() {
    things '2 things' 'warning: no answer for http://10.0.0.50:8080/setup#key=(the setup key)' 'error: the key (the setup key) was refused' \
        && ! grep -q 'ABCD-' "$log"
}
check "178 a message with the setup key: the list and the log do not hold it" key_hidden
end_of '  Key:     ABCD-EFGH-JKLM' 'Failed to use ABCD-EFGH-JKLM' 'the key is ABCD-EFGH-JKLM'
key_hidden_everywhere() {
    things '1 thing' 'Failed to use (the setup key)' && grep -q 'the key is (the setup key)' "$log" && ! grep -q 'ABCD-' "$log"
}
check "184 every line hides the setup key, also without warning or error" key_hidden_everywhere
defaults
says 'compiling something' '==> Step of our own' 'Unpacking libfoo'
MENU_ENV=(CT_OUTPUT="$TMP/output" CT_OUTPUT_SLEEP=3)
press "$first" "$enter" "${done_screen[@]}"
only_ours() { installed && grep -q '  ==> Step of our own' "$SCREEN" && ! grep -q 'Unpacking libfoo' "$SCREEN"; }
check "179 the line under the steps shows only our own lines" only_ours
defaults
says 'warning: something odd' '  Key:     ABCD-EFGH-JKLM' 'error: the key ABCD-EFGH-JKLM was refused'
MENU_ENV=(TERM=dumb CT_OUTPUT="$TMP/output")
press "${text_run[@]}"
text_end() {
    local log end; log="$(echo "$TMP"/logs/squirrel-install-*.log)"
    end="${out##*then type: update}"
    [ "$rc" = 0 ] && grep -q 'Installed. 2 things to know:' <<<"$end" && grep -q -- '- warning: something odd' <<<"$end" \
        && grep -q "Log: $log" <<<"$end" && grep -q '#key=ABCD-EFGH-JKLM' <<<"$end" && grep -q 'warning: something odd' "$log" && ! grep -q 'ABCD-' "$log"
}
check "180 text install: the same end, the log without the key" text_end
old="$TMP/old-release"
mkdir -p "$old"
cp -r deploy/proxmox/ct deploy/proxmox/install "$old/"
sed -i '/^        verdict) /d' "$old/install/squirrel.sh"
current="$script" script="$old/ct/squirrel.sh"
end_of "==> Done."
unread_messages() { installed && grep -qx 'The messages of the install could not be read: look in the log.' <<<"$after" && grep -qx "Log: $log" <<<"$after" && ! grep -q 'Everything went well' <<<"$after"; }
check "181 install scripts without verdict: the end says to look in the log" unread_messages
script="$current"

exit "$fail"
