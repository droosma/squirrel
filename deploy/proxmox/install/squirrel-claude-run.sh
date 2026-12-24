#!/bin/sh
# Launcher for Claude Code as the user squirrel-claude (SEC-12-05, DESIGN.md D82). The worker starts it through doas, so doas
# gives it a clean environment. Usage: squirrel-claude-run.sh <claude path> [claude args] | --check-token
# It reads the Claude token (the stored token of the worker if there is one, else claude.env; both only for squirrel-claude), runs the CLI in a new empty folder (D21) and deletes the folder.
set -eu
# --check-token (issue #689): tells the worker whether claude.env holds a token, never the token. A stored token does not count.
if [ "$1" = --check-token ]; then
    CLAUDE_CODE_OAUTH_TOKEN=
    # shellcheck disable=SC1091 # written by squirrel-install.sh
    . /etc/squirrel/claude.env
    if [ -n "$CLAUDE_CODE_OAUTH_TOKEN" ]; then echo set; else echo "not set"; fi
    exit 0
fi
bin="$1"
shift
set -a
# shellcheck disable=SC1091 # written by squirrel-install.sh
. /etc/squirrel/claude.env
set +a
# D122: a token stored in the app. Read as data, never as a script.
if [ -e /run/squirrel-claude/token ]; then
    IFS= read -r CLAUDE_CODE_OAUTH_TOKEN < /run/squirrel-claude/token
    export CLAUDE_CODE_OAUTH_TOKEN
fi
dir="$(mktemp -d)"
trap 'rm -rf "$dir"' EXIT
cd "$dir"
"$bin" "$@"
