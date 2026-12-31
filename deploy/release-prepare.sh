#!/usr/bin/env bash
# Turns the files in changelog.d/ into the release section of CHANGELOG.md and sets the website version (DESIGN.md D57).
# Run it in the release pull request, before the tag.
# Usage: deploy/release-prepare.sh <version> <yyyy-mm-dd> "<opening text>"   (version without "v", for example 0.21.0)
# The opening text is what the app shows as new after an update: at most 3 sentences and 300 characters.
# Exits 1 and changes nothing when the opening text is too long, there are no entries, a file name has an unknown kind,
# or the section exists.
set -euo pipefail

die() { echo "error: $*" >&2; exit 1; }

[ $# -eq 3 ] || die 'usage: release-prepare.sh <version> <yyyy-mm-dd> "<opening text>"'
version="$1" date="$2" sentence="$3"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || die "the version '$version' is not MAJOR.MINOR.PATCH"
[[ "$date" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}$ ]] || die "the date '$date' is not yyyy-mm-dd"
[ -n "${sentence//[[:space:]]/}" ] || die "the opening text is empty"
# The same end of a sentence as `news` in docs/capture-contract.md.
export LC_ALL=C.UTF-8
[ ${#sentence} -le 300 ] || die "the opening text has ${#sentence} characters; the app shows it after an update, so use at most 300"
# Curly quotes may stand around the end of a sentence.
closing=$'\u201d\u2019' opening=$'\u201c\u2018'
ends="$(tr -s '[:space:]' ' ' <<<"$sentence" |
    sed -E 's/(^|[^[:alnum:]_])(e\.g|i\.e|vs|approx)\./\1\2/g' |
    { grep -oE "[.!?][]\"')$closing]* [][\"'($opening]*[[:upper:][:digit:]]" || true; } | wc -l)"
[ "$ends" -lt 3 ] || die "the opening text has $((ends + 1)) sentences; the app shows it after an update, so use at most 3"

cd "$(dirname "$0")/.."
changelog=CHANGELOG.md
page=site/index.html

shopt -s nullglob
files=()
for file in changelog.d/*; do
    [ "$file" = changelog.d/README.md ] && continue
    [[ "${file##*/}" =~ ^[0-9]+-(added|changed|fixed|removed|security)\.md$ ]] ||
        die "$file: the name must be <issue>-<added|changed|fixed|removed|security>.md"
    files+=("$file")
done
[ ${#files[@]} -gt 0 ] || die "changelog.d/ has no entries"
awk -v heading="## [$version]" 'index($0, heading) == 1 { found = 1 } END { exit found }' "$changelog" ||
    die "$changelog already has a section '## [$version]'"
grep -qE 'id="version"[^>]*>v[0-9]+\.[0-9]+\.[0-9]+<' "$page" || die "$page has no version in the element with id=\"version\""

section="## [$version] - $date"$'\n\n'"$sentence"$'\n'
for kind in added changed removed fixed security; do
    entries=""
    for file in "${files[@]}"; do
        [[ "$file" == *-"$kind".md ]] || continue
        # Without the blank lines at the start; $(...) drops those at the end.
        entries+="$(sed -e '/./,$!d' "$file")"$'\n'
    done
    [ -z "$entries" ] || section+=$'\n'"### ${kind^}"$'\n\n'"$entries"
done

tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
# The new section goes before the newest release. ENVIRON keeps the backslashes of the entries.
SECTION="$section" awk '
    !done && /^## \[[0-9]/ { print ENVIRON["SECTION"]; done = 1 }
    { print }
    END { if (!done) exit 1 }' "$changelog" > "$tmp/changelog" || die "$changelog has no release section"
sed -E "s/(id=\"version\"[^>]*>)v[0-9]+\.[0-9]+\.[0-9]+</\1v$version</" "$page" > "$tmp/page"

cat "$tmp/changelog" > "$changelog"
cat "$tmp/page" > "$page"
rm -- "${files[@]}"
echo "release $version: ${#files[@]} files from changelog.d/ are now in $changelog; $page says v$version"
