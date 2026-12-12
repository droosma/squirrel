#!/usr/bin/env bash
# Installs or updates the pinned yt-dlp binary (DESIGN.md D74). Runs as root: from the installer and the nightly cron.
# Downloads SHA2-256SUMS and its .sig from the yt-dlp GitHub release, checks the GPG signature against the key committed
# next to this script (yt-dlp-public.key, fingerprint pinned below), checks the SHA-256 of the binary, runs
# `yt-dlp --version` as a smoke test, then swaps the binary atomically. The previous binary stays as yt-dlp.previous.
# A failed step keeps the old binary. The folder belongs to root and no other user can write in it.
# Test hooks: YTDLP_RELEASE_URL (release download base), YTDLP_DIR (install folder).
set -euo pipefail
# pct exec and cron start with a short PATH; the pinned tools (D87 d) live in /usr/local/bin.
export PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin

DIR="${YTDLP_DIR:-/usr/local/lib/squirrel/ytdlp}"
BASE="${YTDLP_RELEASE_URL:-https://github.com/yt-dlp/yt-dlp/releases/latest/download}"
KEY="$(dirname "$(readlink -f "$0")")/yt-dlp-public.key"
# Simon Sawicki (yt-dlp signing key), from https://github.com/yt-dlp/yt-dlp/blob/master/public.key
FINGERPRINT=AC0CBBE6848D6A873464AF4E57CF65933B5A7581

die() { echo "error: $*" >&2; exit 1; }

# SEC-12-04: downloaded binaries never run as root. As root, `as_worker` drops to squirrel-worker (the user that runs them in production).
# Without root (test hooks) it runs the command as the current user.
as_worker() {
    if [ "$(id -u)" = 0 ]; then
        id squirrel-worker >/dev/null 2>&1 || die "user squirrel-worker is missing"
        su -s /bin/sh squirrel-worker -c 'exec "$@"' -- sh "$@"
    else
        "$@"
    fi
}

case "$(uname -m)" in
    x86_64) asset=yt-dlp_linux ;;
    aarch64) asset=yt-dlp_linux_aarch64 ;;
    *) die "no yt-dlp binary for $(uname -m)" ;;
esac
[ "$(id -u)" = 0 ] || [ -n "${YTDLP_DIR:-}" ] || die "run as root"
[ -f "$KEY" ] || die "$KEY is missing"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
chmod 0711 "$work" # the unprivileged smoke test must reach the binary; gpg files inside stay 0600
for f in SHA2-256SUMS SHA2-256SUMS.sig "$asset"; do
    curl -fsSL --retry 3 --max-time 300 -o "$work/$f" "$BASE/$f" || die "download of $f failed"
done

gpg --homedir "$work" --batch --quiet --import "$KEY" 2>/dev/null
status="$(gpg --homedir "$work" --batch --status-fd 1 --verify "$work/SHA2-256SUMS.sig" "$work/SHA2-256SUMS" 2>/dev/null || true)"
grep -q "^\[GNUPG:\] VALIDSIG .* $FINGERPRINT\$" <<< "$status" || die "the signature of SHA2-256SUMS is not valid for the pinned key"

want="$(awk -v a="$asset" '$2 == a { print $1 }' "$work/SHA2-256SUMS")"
[ -n "$want" ] || die "SHA2-256SUMS has no line for $asset"
have="$(sha256sum "$work/$asset" | cut -d ' ' -f 1)"
[ "$have" = "$want" ] || die "SHA-256 of $asset is $have, expected $want"

chmod 0755 "$work/$asset"
new="$(as_worker "$work/$asset" --version)" || die "smoke test failed: $asset --version"
old=""
if [ -x "$DIR/yt-dlp" ]; then old="$(as_worker "$DIR/yt-dlp" --version 2>/dev/null || true)"; fi
if [ "$new" = "$old" ]; then echo "yt-dlp $old is current"; exit 0; fi

mkdir -p "$DIR"
chmod 0755 "$DIR"
if [ -x "$DIR/yt-dlp" ]; then ln -f "$DIR/yt-dlp" "$DIR/yt-dlp.previous"; fi
cp "$work/$asset" "$DIR/.yt-dlp.new"
chmod 0555 "$DIR/.yt-dlp.new"
mv -f "$DIR/.yt-dlp.new" "$DIR/yt-dlp"
echo "yt-dlp ${old:-none} -> $new"
