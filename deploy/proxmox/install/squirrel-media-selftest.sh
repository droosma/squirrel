#!/usr/bin/env bash
# Measures the media tools on this guest (DESIGN.md D73, D74). Run as root: squirrel-media-selftest. The tools run as squirrel-worker (SEC-12-04).
#   1. yt-dlp with --js-runtimes quickjs reads one public video with captions and one without.
#   2. whisper.cpp `small` transcribes the first 10 minutes of the captioned video's audio.
# Prints the tool versions, the seconds of transcription per audio hour and the peak RAM of whisper.
# The first run downloads the pinned ggml small model (466 MiB) and checks it against the checksum in the release.
# Test hooks: SELFTEST_CAPTION_ID, SELFTEST_NOCAPTION_ID (11-character YouTube ids).
set -euo pipefail
# pct exec and cron start with a short PATH; the pinned tools (D87 d) live in /usr/local/bin.
export PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin

YTDLP=/usr/local/lib/squirrel/ytdlp/yt-dlp
WHISPER_DIR=/opt/squirrel/current/whisper
MODEL_DIR=/var/lib/squirrel-models
MODEL_URL=https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small.bin
# Fixed public videos: a 12-minute talk with captions, and Big Buck Bunny without captions.
CAPTION_ID="${SELFTEST_CAPTION_ID:-8jPQjjsBbIc}"
NOCAPTION_ID="${SELFTEST_NOCAPTION_ID:-aqz-KE-bpKQ}"
SECONDS_OF_AUDIO=600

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
yt() { as_worker "$YTDLP" --js-runtimes quickjs --ignore-config --use-extractors youtube -4 --no-playlist --socket-timeout 30 "$@"; }

[ -x "$YTDLP" ] || die "$YTDLP is missing: run squirrel-ytdlp-update"
[ -x "$WHISPER_DIR/whisper-cli" ] || die "$WHISPER_DIR/whisper-cli is missing: the current release has no whisper.cpp"
work="$(mktemp -d)"
if [ "$(id -u)" = 0 ]; then chown squirrel-worker "$work"; fi # SEC-12-04: yt-dlp, ffmpeg and whisper write here as squirrel-worker
trap 'rm -rf "$work"' EXIT

echo "yt-dlp:      $(as_worker "$YTDLP" --version)"
echo "ffmpeg:      $(as_worker ffmpeg -version | head -n 1 | cut -d ' ' -f 3)"
echo "quickjs:     $(qjs --help | head -n 1)"
echo "whisper.cpp: $(cat "$WHISPER_DIR/WHISPER_VERSION")"

for id in "$CAPTION_ID" "$NOCAPTION_ID"; do
    out="$(yt --skip-download --list-subs "https://www.youtube.com/watch?v=$id" 2>&1)" || die "yt-dlp failed for $id: $(tail -n 3 <<< "$out")"
    if grep -q "has no subtitles" <<< "$out" && grep -q "has no automatic captions" <<< "$out"; then found=no; else found=yes; fi
    echo "captions:    $id $found"
    if [ "$id" = "$CAPTION_ID" ] && [ "$found" = no ]; then die "$id should have captions"; fi
    if [ "$id" = "$NOCAPTION_ID" ] && [ "$found" = yes ]; then die "$id should have no captions"; fi
done

model="$MODEL_DIR/ggml-small.bin"
read -r want _ < "$WHISPER_DIR/ggml-small.bin.sha256"
if ! { [ -f "$model" ] && [ "$(sha256sum "$model" | cut -d ' ' -f 1)" = "$want" ]; }; then
    mkdir -p "$MODEL_DIR"
    echo "model:       downloading ggml-small.bin"
    curl -fsSL --retry 3 -o "$model.part" "$MODEL_URL" || die "model download failed"
    [ "$(sha256sum "$model.part" | cut -d ' ' -f 1)" = "$want" ] || die "ggml-small.bin does not match the pinned SHA-256"
    chmod 0644 "$model.part"
    mv "$model.part" "$model"
fi

yt -f bestaudio -o "$work/audio.%(ext)s" "https://www.youtube.com/watch?v=$CAPTION_ID" > /dev/null || die "audio download failed"
as_worker ffmpeg -v error -i "$work"/audio.* -t "$SECONDS_OF_AUDIO" -ar 16000 -ac 1 "$work/audio.wav"
audio="$(as_worker ffprobe -v error -show_entries format=duration -of csv=p=0 "$work/audio.wav")"

start="$(date +%s)"
as_worker "$WHISPER_DIR/whisper-cli" -m "$model" -f "$work/audio.wav" -t "$(nproc)" -nt -np > "$work/out.txt" 2>"$work/err.txt" &
pid=$!
peak_kb=0
while kill -0 "$pid" 2>/dev/null; do
    # $pid is the su wrapper's subshell, so read the memory of the whisper-cli process itself.
    wpid="$(pgrep -o -f "$WHISPER_DIR/whisper-cli" || true)"
    kb="$(awk '/^VmHWM:/ { print $2 }' "/proc/${wpid:-$pid}/status" 2>/dev/null || true)"
    if [ -n "$kb" ]; then peak_kb="$kb"; fi
    sleep 1
done
wait "$pid" || die "whisper-cli failed: $(tail -n 3 "$work/err.txt")"
elapsed=$(( $(date +%s) - start ))
[ -s "$work/out.txt" ] || die "whisper-cli produced no text"

awk -v e="$elapsed" -v a="$audio" -v k="$peak_kb" 'BEGIN {
    printf "whisper:     %.0f s for %.0f s of audio\n", e, a
    printf "speed:       %.0f seconds per audio hour\n", e * 3600 / a
    printf "peak RAM:    %.0f MiB\n", k / 1024 }'
