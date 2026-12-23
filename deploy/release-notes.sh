#!/usr/bin/env bash
# Prints the release notes of one version from CHANGELOG.md (Keep a Changelog 1.1.0, DESIGN.md D57).
# release.yml uses the output as the body of the GitHub Release.
# Usage: deploy/release-notes.sh <version> [changelog]   (version without "v", for example 0.1.0)
# The section starts at "## [<version>]" and ends before the next "## " heading or the link definitions.
# Exits 1 when the section is missing or empty: a tag without release notes publishes no release.
set -euo pipefail

version="${1:?usage: release-notes.sh <version> [changelog]}"
changelog="${2:-$(dirname "$0")/../CHANGELOG.md}"
[ -f "$changelog" ] || { echo "error: $changelog does not exist" >&2; exit 1; }

notes="$(awk -v heading="## [$version]" '
    /^## / { if (found) exit; if (index($0, heading) == 1) { found = 1; next } }
    found && /^\[[^]]+\]: / { exit }
    found { print }
    END { if (!found) exit 1 }' "$changelog")" || { echo "error: $changelog has no section '## [$version]'" >&2; exit 1; }
# Without the blank lines at the start and the end.
notes="$(printf '%s\n' "$notes" | sed -e '/./,$!d')"
[ -n "${notes//[[:space:]]/}" ] || { echo "error: the section '## [$version]' in $changelog is empty" >&2; exit 1; }
printf '%s\n' "$notes"
