#!/bin/sh
# Usage: retry.sh <what it waits for> <command...>
# For a command that asks a package server (#1174): 3 tries of at most 3 minutes each, so a server that does not answer
# costs at most 10 minutes. POSIX sh and "timeout -k": it also runs in the Alpine containers of the install test.
# RETRY_LIMIT_SECONDS is a test hook. The lines go to stderr: some callers drop stdout.
what=$1
shift
limit="${RETRY_LIMIT_SECONDS:-180}"
for try in 1 2 3; do
    echo "waiting for $what: try $try of 3, at most $limit s" >&2
    timeout -k 10 "$limit" "$@" && exit 0
    status=$?
    echo "try $try of 3 failed (exit $status), waited for $what" >&2
done
echo "error: gave up after 3 tries, waited for $what" >&2
exit 1
