#!/bin/sh
# Rejects all IPv6 output of the squirrel-worker user (issue #264, DESIGN.md D66). The worker fetches over IPv4 only, so the
# on-link prefix list of issue #110 is gone: it missed routed LAN prefixes and prefixes that appear after the start.
# The file name stays: squirrel-update of older releases copies it by name. The worker init script runs it as root at every start.
# Usage: squirrel-onlink6.sh            apply the ruleset (also removes the old table squirrel_onlink)
#        squirrel-onlink6.sh --print    print it
set -eu

# The worker and its child users (SEC-12-05). A user that does not exist yet (an install before D82) is left out: nft stops on an unknown name.
ruleset() {
    users='"squirrel-worker"'
    for u in squirrel-media squirrel-claude squirrel-browser; do
        if id "$u" >/dev/null 2>&1; then users="$users, \"$u\""; fi
    done
    echo "table inet squirrel_onlink"
    echo "delete table inet squirrel_onlink"
    echo "table inet squirrel_worker6"
    echo "delete table inet squirrel_worker6"
    echo "table inet squirrel_worker6 {"
    echo "	chain out {"
    echo "		type filter hook output priority 0; policy accept;"
    echo "		meta skuid { $users } oifname != \"lo\" meta nfproto ipv6 reject comment \"worker: IPv4 only (issue #264)\""
    echo "	}"
    echo "}"
}

if [ "${1:-}" = "--print" ]; then ruleset; else ruleset | nft -f -; fi
