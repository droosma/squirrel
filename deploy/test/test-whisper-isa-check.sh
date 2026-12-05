#!/usr/bin/env bash
# Shell test: check-whisper-isa.sh fails on instructions that an Ivy Bridge CPU lacks and passes on its own set (#337).
# Usage: deploy/test/test-whisper-isa-check.sh   (x86-64 only: it assembles x86 code)
set -u
[ "$(uname -m)" = x86_64 ] || { echo "skip: not x86_64"; exit 0; }
cd "$(dirname "$0")/.." || exit 1
fail=0
tmp="$(mktemp -d)"; trap 'rm -rf "$tmp"' EXIT
check() { # name, expected exit code, assembly line
    printf '.text\n.globl _start\n_start:\n  %s\n' "$3" >"$tmp/t.s"
    if ! as "$tmp/t.s" -o "$tmp/t.o" || ! ld "$tmp/t.o" -o "$tmp/t"; then echo "FAIL $1 (assemble)"; fail=1; return; fi
    sh check-whisper-isa.sh "$tmp/t" >/dev/null 2>&1; rc=$?
    if [ "$rc" = "$2" ]; then echo "ok   $1"; else echo "FAIL $1 (exit $rc, wanted $2)"; fail=1; fi
}
check "AVX passes" 0 "vaddps %ymm1,%ymm2,%ymm3"
check "AVX shuffle passes" 0 "vperm2f128 \$1,%ymm1,%ymm2,%ymm3"
check "popcnt passes" 0 "popcnt %rax,%rbx"
check "shlx fails" 1 "shlx %rax,%rbx,%rcx"
check "rorx fails" 1 "rorx \$3,%rbx,%rcx"
check "lzcnt fails" 1 "lzcnt %rax,%rbx"
check "tzcnt fails" 1 "tzcnt %rax,%rbx"
check "andn fails" 1 "andn %rax,%rbx,%rcx"
check "movbe fails" 1 "movbe (%rax),%rbx"
check "FMA fails" 1 "vfmadd231ps %ymm1,%ymm2,%ymm3"
check "AVX2 integer fails" 1 "vpaddd %ymm1,%ymm2,%ymm3"
check "AVX-512 fails" 1 "vaddps %zmm1,%zmm2,%zmm3"
exit $fail
