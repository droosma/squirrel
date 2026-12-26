#!/usr/bin/env bash
# Shell test for ct/squirrel.sh: select_template (pveam, pvesm, curl and dpkg stubbed), the Ubuntu-only checks and the release file
# of build-ct.sh, the menu for an installed Squirrel, and the checked questions with the summary and the confirm step
# (pct, pvesh, pvesm and curl stubbed, the terminal from util-linux script), and --update, which only names how to update.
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
        case "$*" in *" cat "*) echo "$release" ;; esac ;;
    *) exit 1 ;;
esac
EOF
cat > "$stubs/curl" <<'EOF'
#!/usr/bin/env bash
echo "${*: -1}" >> "$CURL_LOG"
case "${*: -1}" in
    https://api.github.com/*) [ -n "$GITHUB_JSON" ] || exit 22; echo "$GITHUB_JSON" ;;
    https://raw.githubusercontent.com/*) : > "$3" ;; # curl -fsSL -o <file> <url>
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
cancelled() { [ "$rc" = 0 ] && grep -q 'Cancelled: nothing changed' <<<"$out" && ! installs && ! grep -q '^pct create' "$PCT_LOG"; }
# names_update <ctid>: the two lines of help for that container.
names_update() {
    grep -qx "Update Squirrel inside its container:  pct enter $1   then type: update" <<<"$out" \
        && grep -qx 'Command not found? When no job runs, type once:  /usr/local/bin/squirrel-backup   then: /usr/local/bin/squirrel-update' <<<"$out"
}
menu() { sed -n '/already on this host/,/\[2\] install/p' <<<"$out" | sed 's/\(Enter: 1): \).*/\1/'; }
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

GITHUB_JSON=""
on_terminal 2
no_answer() { [ "$rc" = 1 ] && grep -q 'no answer from https://api.github.com' <<<"$out" && ! installs; }
check "24 no answer from GitHub: stop before create" no_answer
GITHUB_JSON='{"tag_name": "nightly"}'
on_terminal 2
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

exit "$fail"
