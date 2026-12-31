#!/usr/bin/env bash
# Builds a whisper.cpp CLI for glibc in an Ubuntu 24.04 container, linked dynamically against glibc (DESIGN.md D73, D87; the guest has no compiler, D33).
# Usage: deploy/build-whisper.sh <output-folder> [rid]
# Output: <folder>/whisper-cli, WHISPER_VERSION, ggml-small.bin.sha256 (the pinned model checksum, the model is not shipped).
# The pins below are the only place that names the whisper.cpp tag and the model.
set -euo pipefail

out="${1:?usage: build-whisper.sh <output-folder> [rid]}"
rid="${2:-linux-x64}"
WHISPER_TAG=v1.9.6
# SHA-256 of the GitHub source tarball of the tag. Update both values together.
WHISPER_SRC_SHA256=7ab15dc88022d2425ad94dcffd8abbf1b6d7018089b4e48d6b40780738e0b445
# ggml-small.bin, from the huggingface.co/ggerganov/whisper.cpp repository (LFS oid).
MODEL_SHA256=1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b
# ggml-tiny.en.bin, same repository. Only the CI check below uses it (a short run of the x64 binary on an Ivy Bridge CPU model).
CHECK_MODEL_SHA256=921e4cf8686fdd993dcd081a5da5b6c365bfde1162e72b08d75ac75289920b1f

case "$rid" in
    # The guest host is an Intel i5-3210M (Ivy Bridge): SSE4.2, AVX and F16C, but no AVX2, FMA, BMI1, BMI2, LZCNT or MOVBE. Such code crashes with SIGILL.
    # With GGML_NATIVE=OFF, ggml/CMakeLists.txt (v1.9.6, lines 141-166) turns SSE42, AVX, AVX2, BMI2, FMA and F16C on by default, so each one is set here.
    # ggml-cpu/CMakeLists.txt (lines 361-363) adds -mbmi2 for GGML_BMI2. No ggml option adds -mlzcnt or -mbmi.
    # The 28 lzcnt left come from the dr_flac decoder in examples/miniaudio.h (behind a CPUID check, but still in the binary). The pipeline gives whisper WAV, so MA_NO_FLAC drops it.
    linux-x64) flags="-DGGML_NATIVE=OFF -DGGML_SSE42=ON -DGGML_AVX=ON -DGGML_F16C=ON -DGGML_AVX2=OFF -DGGML_BMI2=OFF -DGGML_FMA=OFF -DGGML_AVX512=OFF -DCMAKE_CXX_FLAGS=-DMA_NO_FLAC -DCMAKE_C_FLAGS=-DMA_NO_FLAC" ;;
    linux-arm64) flags="-DGGML_NATIVE=OFF" ;;
    *) echo "error: unknown rid $rid" >&2; exit 1 ;;
esac
mkdir -p "$out"
out="$(cd "$out" && pwd)"

docker run --rm -v "$out:/out" -v "$(dirname "$(readlink -f "$0")"):/deploy:ro" -e CHECK_MODEL_SHA256="$CHECK_MODEL_SHA256" -e TAG="$WHISPER_TAG" -e SRC_SHA256="$WHISPER_SRC_SHA256" -e FLAGS="$flags" -e OWNER="$(id -u):$(id -g)" ubuntu:24.04 sh -ec '
    sh /deploy/retry.sh "the Ubuntu package server (build tools)" sh -c "dpkg --configure -a && apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends build-essential cmake curl ca-certificates" >/dev/null
    curl -fsSL --retry 3 -o /src.tgz "https://github.com/ggml-org/whisper.cpp/archive/refs/tags/$TAG.tar.gz"
    if [ -n "$SRC_SHA256" ]; then echo "$SRC_SHA256  /src.tgz" | sha256sum -c -; fi
    mkdir /src && tar -xzf /src.tgz -C /src --strip-components=1 && cd /src
    cmake -B build -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=OFF -DGGML_OPENMP=OFF -DWHISPER_BUILD_TESTS=OFF -DWHISPER_BUILD_EXAMPLES=ON $FLAGS
    cmake --build build -j"$(nproc)" --target whisper-cli
    cp build/bin/whisper-cli /out/whisper-cli
    # CI check: the x64 binary must hold no instruction outside the Ivy Bridge set, and must run on that CPU model (qemu raises SIGILL for BMI2 there).
    if [ "$(uname -m)" = x86_64 ]; then
        sh /deploy/retry.sh "the Ubuntu package server (binutils, qemu)" sh -c "dpkg --configure -a && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends binutils qemu-user" >/dev/null
        sh /deploy/check-whisper-isa.sh /out/whisper-cli
        curl -fsSL --retry 3 -o /tiny.bin https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-tiny.en.bin
        echo "$CHECK_MODEL_SHA256  /tiny.bin" | sha256sum -c -
        qemu-x86_64 -cpu IvyBridge /out/whisper-cli -m /tiny.bin -f samples/jfk.wav -nt 2>/dev/null | tee /run.txt
        grep -qi "ask not what your country" /run.txt || { echo "error: whisper-cli did not transcribe the sample on an Ivy Bridge CPU model" >&2; exit 1; }
    fi
    /out/whisper-cli --help >/dev/null 2>&1 || test -x /out/whisper-cli
    chmod 0755 /out/whisper-cli
    chown "$OWNER" /out/whisper-cli'
printf '%s\n' "$WHISPER_TAG" > "$out/WHISPER_VERSION"
printf '%s  ggml-small.bin\n' "$MODEL_SHA256" > "$out/ggml-small.bin.sha256"
