#!/bin/sh
# Rejects worker output to the on-link IPv6 prefixes of this container (issue #110): on a SLAAC LAN the fixed
# private ranges in squirrel.nft do not cover the global prefix, so the worker could reach the host and the router.
# Run as root by the squirrel-worker init script at every start, so the prefixes are read at boot.
# Usage: squirrel-onlink6.sh            apply the ruleset
#        squirrel-onlink6.sh --print    print it (reads `ip -6 route` output on stdin when it is not a terminal)
set -eu

# Global on-link prefixes: kernel routes with a /N prefix. Default routes, link-local and ULA are already rejected.
prefixes() {
    awk '$1 ~ /^[0-9a-f:]+\/[0-9]+$/ && $1 !~ /^(fe80|f[cd])/ && /proto (kernel|ra)/ && !/^default/ { print $1 }' | sort -u | paste -sd, -
}

ruleset() {
    list="$1"
    echo "table inet squirrel_onlink"
    echo "delete table inet squirrel_onlink"
    echo "table inet squirrel_onlink {"
    if [ -n "$list" ]; then
        echo "	chain out {"
        echo "		type filter hook output priority 0; policy accept;"
        echo "		meta skuid \"squirrel-worker\" ip6 daddr { $list } reject comment \"no on-link IPv6 hosts (issue #110)\""
        echo "	}"
    fi
    echo "}"
}

main() {

    if [ "${1:-}" = "--print" ] && [ ! -t 0 ]; then list="$(prefixes)"; else list="$(ip -6 route show | prefixes)"; fi
    if [ "${1:-}" = "--print" ]; then ruleset "$list"; else ruleset "$list" | nft -f -; fi
}

main "$@"
