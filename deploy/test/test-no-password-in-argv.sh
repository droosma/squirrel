#!/usr/bin/env bash
# Shell test: the owner password never appears in argv of the efbundle or psql calls (issue #104).
# Usage: deploy/test/test-no-password-in-argv.sh
# shellcheck disable=SC2329,SC2317,SC2034,SC2016
set -u
cd "$(dirname "$0")/../proxmox/install" || exit 1
fail=0
pw=s3cretpw
tmp="$(mktemp -d)"; trap 'rm -rf "$tmp"' EXIT
check() { if eval "$2"; then echo "ok   $1"; else echo "FAIL $1"; fail=1; fi; }

# migrate: stub efbundle prints its argv and whether the env carries the connection string.
mkdir -p "$tmp/releases/r1"
printf '#!/bin/sh\necho "efbundle argv: $*"\necho "efbundle env: ${Postgres__ConnectionString:+set}"\n' >"$tmp/releases/r1/efbundle"
chmod +x "$tmp/releases/r1/efbundle"
printf "Postgres__ConnectionString_Owner='Host=x;Password=%s'\n" "$pw" >"$tmp/migrate.env"
eval "$(sed -n '/^migrate() {/,/^}/p' squirrel.sh)"
die() { echo "$*" >&2; exit 1; }
ROOT="$tmp"; MIGRATE_ENV="$tmp/migrate.env"
out="$(migrate r1)"
echo "$out"
check "efbundle argv has no password" '! grep -q "argv:.*$pw" <<<"$out"'
check "efbundle gets the connection from the environment" 'grep -q "env: set" <<<"$out"'

# login_role: stub su prints its argv and stdin.
eval "$(grep '^psql_admin() {' squirrel-install.sh)"
eval "$(sed -n '/^login_role() {/,/^}/p' squirrel-install.sh)"
su() { echo "su argv: $*"; cat; }
out="$(login_role squirrel "$pw" 2>&1 </dev/null)"
echo "$out"
check "su/psql argv has no password" '! grep -q "argv:.*$pw" <<<"$out"'
check "password reaches psql on stdin" 'grep -q "^ALTER ROLE squirrel PASSWORD .$pw.;" <<<"$out"'
exit $fail
