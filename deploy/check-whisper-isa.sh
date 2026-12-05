#!/bin/sh
# Fails when an x86-64 binary holds an instruction that an Ivy Bridge CPU (i5-3210M) lacks (#337).
# Ivy Bridge has SSE4.2, POPCNT, AVX and F16C. It has no AVX2, FMA, BMI1, BMI2, LZCNT, MOVBE or AVX-512.
# lzcnt and tzcnt run as bsr and bsf on such a CPU and give wrong results, so they are errors too.
# Usage: check-whisper-isa.sh <binary>   (needs objdump)
set -eu
bin="${1:?usage: check-whisper-isa.sh <binary>}"
mnemonics='lzcnt|tzcnt|movbe|andn|bextr|blsi|blsmsk|blsr|bzhi|mulx|pdep|pext|rorx|sarx|shlx|shrx'
mnemonics="$mnemonics|vfn?m(add|sub)[0-9a-z]*|vperm(d|q|ps|2i128)|vpbroadcast[bwdq]|vinserti128|vextracti128|vp?gather[a-z]*|vpsllv[dq]|vpsrlv[dq]|vpsravd"
# Fields: address, bytes, instruction. A 256-bit integer op (vp* on ymm) is AVX2; vptest, vpermil* and vperm2f128 are AVX.
found="$(objdump -d --no-show-raw-insn "$bin" | awk -v re="^($mnemonics)\$" '
    { m = $2; if (m == "rep" || m == "repz" || m == "lock") m = $3 }
    m ~ re { n[m]++; next }
    m ~ /^vp/ && m !~ /^(vptest|vpermil|vperm2f128)/ && $0 ~ /%ymm/ { n["avx2:" m]++; next }
    $0 ~ /%zmm|%k[0-7]/ { n["avx512"]++ }
    END { for (k in n) printf "%7d %s\n", n[k], k }')"
if [ -n "$found" ]; then
    printf '%s\n' "$found"
    echo "error: $bin holds instructions that an Ivy Bridge CPU lacks (count, mnemonic)" >&2
    exit 1
fi
