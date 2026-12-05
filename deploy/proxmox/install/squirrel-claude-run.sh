#!/bin/sh
# Launcher for Claude Code as the user squirrel-claude (SEC-12-05, DESIGN.md D82). The worker starts it through doas, so doas
# gives it a clean environment. Usage: squirrel-claude-run.sh <claude path> [claude args]
# It reads the Claude token (root:squirrel-claude 0640), runs the CLI in a new empty folder (D21) and deletes the folder.
set -eu
bin="$1"
shift
set -a
# shellcheck disable=SC1091 # written by squirrel-install.sh
. /etc/squirrel/claude.env
set +a
dir="$(mktemp -d)"
trap 'rm -rf "$dir"' EXIT
cd "$dir"
"$bin" "$@"
