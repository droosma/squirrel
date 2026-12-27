#!/usr/bin/env bash
# Tests when release-cache.sh builds the base release again, in a temporary repository with a stub build. Needs git.
# Usage: deploy/test/test-release-cache.sh
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
# shellcheck source=SCRIPTDIR/release-cache.sh
. "$here/release-cache.sh"
unset SQUIRREL_TEST_REBUILD

tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
failures=0
pass() { echo "PASS  $*"; }
fail() { echo "FAIL  $*"; failures=$((failures + 1)); }

mkdir -p "$tmp/repo" && cd "$tmp/repo"
git init -q
commit() { git add -A && git -c user.name=test -c user.email=test@example.test -c commit.gpgsign=false commit -qm "$1"; }
mkdir -p src web deploy extension docs
printf 'dist/\nobj/\n' > .gitignore
for file in src/a.cs web/app.js extension/popup.js docs/a.md global.json; do echo one > "$file"; done
# The stub build: BUILD=stop leaves half a file and fails, BUILD=edit changes the code while it runs.
cat > deploy/build-release.sh <<'STUB'
#!/usr/bin/env bash
echo "$1 $2" >> ../builds
mkdir -p dist
echo half > "dist/squirrel-$1-$2.tar.gz"
[ "${BUILD:-}" != stop ] || exit 1
[ "${BUILD:-}" != edit ] || echo edited > src/a.cs
cat src/a.cs > "dist/squirrel-$1-$2.tar.gz"
STUB
commit first

builds() { if [ -f ../builds ]; then wc -l < ../builds; else echo 0; fi; }
# run <name> <expected number of builds: 0 or 1>
run() {
    local before out
    before="$(builds)"
    if ! out="$(base_release 0.0.0-testbase linux-x64 2>&1)"; then fail "$1 (failed: $out)"; return; fi
    if [ "$(($(builds) - before))" = "$2" ]; then pass "$1"; else fail "$1 (builds: $(($(builds) - before)), $out)"; fi
}

run "the first run builds" 1
run "a second run without a change does not build" 0
echo two > docs/a.md
run "a change in docs/ does not build" 0
commit docs
run "a commit of docs/ does not build" 0
mkdir -p src/obj && echo noise > src/obj/x
run "an ignored file does not build" 0
for file in src/a.cs web/app.js extension/popup.js deploy/build-release.sh global.json; do
    echo "# two" >> "$file"
    run "a change in $file builds" 1
done
echo new > src/new.cs
run "a new file builds" 1
echo newer > src/new.cs
run "a change in a new file builds" 1
commit second
run "a commit of code that was built already does not build" 0
echo three > src/a.cs && commit third
run "a new commit with other code builds" 1
chmod +x web/app.js && git update-index --chmod=+x web/app.js
run "another file mode builds" 1
rm src/new.cs
run "a deleted file builds" 1
rm dist/squirrel-0.0.0-testbase-linux-x64.tar.gz
run "a missing release file builds" 1
SQUIRREL_TEST_REBUILD=1 run "SQUIRREL_TEST_REBUILD=1 builds" 1

# A stopped build of other code leaves half a file. The code goes back to what the last good build had.
echo four > src/a.cs
if BUILD=stop base_release 0.0.0-testbase linux-x64 >/dev/null 2>&1; then fail "a stopped build fails"; else pass "a stopped build fails"; fi
echo three > src/a.cs
run "after a stopped build the next run builds" 1

echo five > src/a.cs
if out="$(BUILD=edit base_release 0.0.0-testbase linux-x64 2>&1)"; then fail "code that changes during the build fails ($out)"; else pass "code that changes during the build fails"; fi
echo five > src/a.cs
run "after that the next run builds" 1

mv .git ../git.away
before="$(builds)"
if out="$(GIT_CEILING_DIRECTORIES="$tmp" base_release 0.0.0-testbase linux-x64 2>&1)"; then fail "without git the run fails ($out)"
elif [ "$(builds)" != "$before" ]; then fail "without git nothing is built"
else pass "without git the run fails and builds nothing"; fi

[ "$failures" = 0 ] || { echo "$failures failed"; exit 1; }
echo "all passed"
