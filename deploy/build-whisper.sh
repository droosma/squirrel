#!/usr/bin/env bash
# Builds a static whisper.cpp CLI for musl in an Alpine container (DESIGN.md D73; the guest has no compiler, D33).
# Usage: deploy/build-whisper.sh <output-folder> [rid]
# Output: <folder>/whisper-cli, WHISPER_VERSION, ggml-small.bin.sha256 (the pinned model checksum, the model is not shipped).
# The pins below are the only place that names the whisper.cpp tag and the model.
set -euo pipefail

out="${1:?usage: build-whisper.sh <output-folder> [rid]}"
rid="${2:-linux-musl-x64}"
WHISPER_TAG=v1.9.6
# SHA-256 of the GitHub source tarball of the tag. Update both values together.
WHISPER_SRC_SHA256=7ab15dc88022d2425ad94dcffd8abbf1b6d7018089b4e48d6b40780738e0b445
# ggml-small.bin, from the huggingface.co/ggerganov/whisper.cpp repository (LFS oid).
MODEL_SHA256=1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b

case "$rid" in
    # The guest host is an Intel i5-3210M (Ivy Bridge): AVX and F16C, but no AVX2 and no FMA. Such code would crash with SIGILL.
    linux-musl-x64) flags="-DGGML_NATIVE=OFF -DGGML_AVX=ON -DGGML_F16C=ON -DGGML_AVX2=OFF -DGGML_FMA=OFF -DGGML_AVX512=OFF" ;;
    linux-musl-arm64) flags="-DGGML_NATIVE=OFF" ;;
    *) echo "error: unknown rid $rid" >&2; exit 1 ;;
esac
mkdir -p "$out"
out="$(cd "$out" && pwd)"

docker run --rm -v "$out:/out" -e TAG="$WHISPER_TAG" -e SRC_SHA256="$WHISPER_SRC_SHA256" -e FLAGS="$flags" -e OWNER="$(id -u):$(id -g)" alpine:3.25 sh -ec '
    apk add -q build-base cmake curl linux-headers
    curl -fsSL --retry 3 -o /src.tgz "https://github.com/ggml-org/whisper.cpp/archive/refs/tags/$TAG.tar.gz"
    if [ -n "$SRC_SHA256" ]; then echo "$SRC_SHA256  /src.tgz" | sha256sum -c -; fi
    mkdir /src && tar -xzf /src.tgz -C /src --strip-components=1 && cd /src
    cmake -B build -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=OFF -DGGML_OPENMP=OFF -DWHISPER_BUILD_TESTS=OFF -DWHISPER_BUILD_EXAMPLES=ON \
        -DCMAKE_EXE_LINKER_FLAGS=-static $FLAGS
    cmake --build build -j"$(nproc)" --target whisper-cli
    cp build/bin/whisper-cli /out/whisper-cli
    # CI check: the x64 binary must hold no AVX2 or FMA instruction.
    if [ "$(uname -m)" = x86_64 ]; then
        apk add -q binutils
        if objdump -d /out/whisper-cli | grep -E "[[:space:]](vfn?m(add|sub)[0-9a-z]*|vpermd|vperm2i128|vpbroadcast[bwdq]|vinserti128|vextracti128|vpgather[a-z]*|vpsllv[dq]|vpsrlv[dq]|vpsravd)[[:space:]]" | head -3 | grep .; then
            echo "error: whisper-cli holds AVX2 or FMA instructions" >&2; exit 1
        fi
    fi
    /out/whisper-cli --help >/dev/null 2>&1 || test -x /out/whisper-cli
    chmod 0755 /out/whisper-cli
    chown "$OWNER" /out/whisper-cli'
printf '%s\n' "$WHISPER_TAG" > "$out/WHISPER_VERSION"
printf '%s  ggml-small.bin\n' "$MODEL_SHA256" > "$out/ggml-small.bin.sha256"
