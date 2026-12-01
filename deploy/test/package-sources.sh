#!/bin/sh
# Prints "<package> <source>" for each installed package (D58). deploy/test/test-install.sh copies it into the LXC stand-in.
# source: stable = an untagged repository has the installed version; edge = only a tagged repository has it;
# none = no repository has it (for example an older version than the repository has now).
# apk policy groups the repositories per version:
#   aspnetcore11-runtime policy:
#     11.0.0-r0:
#       lib/apk/db/installed
#       @edgecommunity https://dl-cdn.alpinelinux.org/alpine/edge/community
set -eu
for pkg in $(apk info -q | sort); do
    apk policy "$pkg" | awk -v pkg="$pkg" '
        function report() {
            if (installed) print pkg, (stable ? "stable" : (tagged ? "edge" : "none"))
            installed = 0; stable = 0; tagged = 0
        }
        /^  [^ ].*:$/ { report(); next }
        /lib\/apk\/db\/installed/ { installed = 1 }
        /^ +https?:\/\// { stable = 1 }
        /^ +@[^ ]+ https?:\/\// { tagged = 1 }
        END { report() }'
done
