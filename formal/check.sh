#!/usr/bin/env bash
# Checks the models in formal/ with TLC. Usage: formal/check.sh [name]
# <name>.<case>.cfg must pass. <name>.planted-<Rule>[-<what>].cfg must break the invariant or property <Rule>.
# With CI=true, a setting that takes more than 240 s fails.
# Each run takes at most 1.5 GB of memory. 1 to 4 runs go at the same time, as the free memory allows. TLA_JOBS=<n> sets the number.
# A setting that checks a property (liveness) names one property on one line: PROPERTY <Rule>.
set -euo pipefail

version=1.7.4
sha=936a262061c914694dfd669a543be24573c45d5aa0ff20a8b96b23d01e050e88
url=https://github.com/tlaplus/tlaplus/releases/download/v$version/tla2tools.jar
image=eclipse-temurin:21-jre@sha256:29a28010cbba870b62ada5c495c258393aef8476c9ba886059de4901024bbd6b

# The memory of one run in MB: the Java heap, and the limit of the container that adds what Java takes outside the heap.
heap=1024
limit=1536
meminfo=${TLA_MEMINFO:-/proc/meminfo}

# #1190: in CI, a setting that takes more seconds than this fails, before the job reaches its time limit.
# A slow runner takes 1.6 times as long as a fast one: 79 s and 133 s for the same setting. So the limit is twice the time of the slowest setting (#1190 made it 120 s).
longest=240

die() { echo "formal/check.sh: $*" >&2; exit 1; }

[[ ${TLA_JOBS:-1} =~ ^[1-9][0-9]*$ ]] || die "TLA_JOBS must be a number of 1 or more, not $TLA_JOBS"

dir=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
cache=${TLA_CACHE:-${XDG_CACHE_HOME:-$HOME/.cache}/squirrel-tla}
jar=$cache/tla2tools-$version.jar

checksum() {
  if command -v sha256sum >/dev/null; then sha256sum "$1"; else shasum -a 256 "$1"; fi | cut -d' ' -f1
}

meta=$(mktemp -d)
trap 'rm -rf "$meta"' EXIT

if [ ! -f "$jar" ]; then
  mkdir -p "$cache"
  curl -fsSL --retry 3 -o "$meta/jar" "$url" || die "cannot download $url"
  mv "$meta/jar" "$jar"
fi
found=$(checksum "$jar")
[ "$found" = "$sha" ] || die "$jar is not tla2tools.jar $version: its SHA-256 is $found, expected $sha. Delete the file and run again. If a new download differs too, the release changed: check it before you change the pin."

java_major() { java -version 2>&1 | sed -n 's/.*version "\([0-9]*\).*/\1/p' | head -n1; }

major=
if command -v java >/dev/null; then major=$(java_major) || major=; fi
jvm=("-Xmx${heap}m" -XX:+UseParallelGC)
# $3 is the folder of this run. TLC unpacks its standard modules in java.io.tmpdir, so two runs must not share it.
if [ "${major:-0}" -ge 17 ]; then
  tlc() { (cd "$dir" && java "${jvm[@]}" "-Djava.io.tmpdir=$3/tmp" -cp "$jar" tlc2.TLC -metadir "$3/states" -config "$1" "$2"); }
elif command -v docker >/dev/null; then
  tlc() {
    docker run --rm --network none --memory "${limit}m" --memory-swap "${limit}m" --user "$(id -u):$(id -g)" -w /formal \
      -v "$dir:/formal:ro" -v "$jar:/tla2tools.jar:ro" "$image" \
      java "${jvm[@]}" -cp /tla2tools.jar tlc2.TLC -metadir /tmp/states -config "$1" "$2"
  }
else
  die "needs Java 17 or later, or Docker"
fi

# The words of an action are in the comment "\* step: ..." above it in the model.
steps() {
  awk '
    FNR == NR {
      if (sub(/^\\\* step: /, "")) { words = $0; next }
      if (words != "" && match($0, /^[A-Za-z0-9_]+/)) said[substr($0, 1, RLENGTH)] = words
      words = ""
      next
    }
    /^State [0-9]+: <[A-Za-z0-9_]+ line / {
      action = $3
      sub(/^</, "", action)
      printf "    %d. %s\n", ++n, (action in said ? said[action] : action)
    }
  ' "$1" "$2"
}

shopt -s nullglob
models=("$dir"/*.tla)
if [ $# -gt 0 ]; then models=("$dir/$1.tla"); fi
if [ ${#models[@]} -eq 0 ] || [ ! -f "${models[0]}" ]; then die "no model ${1:-in $dir}"; fi

# The settings run side by side. The report keeps their order.
slots_for_memory() {
  local free=
  [ ! -r "$meminfo" ] || free=$(sed -n 's/^MemAvailable: *\([0-9]*\) kB$/\1/p' "$meminfo")
  local fit=$((${free:-0} / (limit * 1024))) processors
  processors=$(getconf _NPROCESSORS_ONLN)
  [ "$fit" -le 4 ] || fit=4
  [ "$fit" -le "$processors" ] || fit=$processors
  [ "$fit" -ge 1 ] || fit=1
  echo "$fit"
}
slots=${TLA_JOBS:-$(slots_for_memory)}

run() {
  local started=$SECONDS status=0 own=$meta/run/${1%.cfg}
  mkdir -p "$own/tmp"
  tlc "$1" "$2" "$own" >"$meta/${1%.cfg}.out" 2>&1 || status=$?
  rm -rf "$own"
  echo "$status $((SECONDS - started))" >"$meta/${1%.cfg}.status"
}

for model in "${models[@]}"; do
  name=$(basename "$model" .tla)
  cfgs=("$dir/$name".*.cfg)
  [ ${#cfgs[@]} -gt 0 ] || die "$name has no setting ($name.<case>.cfg)"
  for cfg in "${cfgs[@]}"; do
    while [ "$(jobs -rp | wc -l)" -ge "$slots" ]; do sleep 1; done
    run "$(basename "$cfg")" "$name.tla" &
  done
done
wait

faults=0
for model in "${models[@]}"; do
  name=$(basename "$model" .tla)
  cfgs=("$dir/$name".*.cfg)
  for cfg in "${cfgs[@]}"; do
    case_name=$(basename "$cfg" .cfg)
    case_name=${case_name#"$name".}
    out=$meta/$name.$case_name.out
    read -r status seconds <"$meta/$name.$case_name.status"
    situations=$(sed -n 's/.* \([0-9][0-9,]*\) distinct states found.*/\1/p' "$out" | tail -n1)
    broken=$(sed -n 's/^Error: Invariant \([A-Za-z0-9_]*\) is violated.*/\1/p' "$out" | head -n1)
    if [ -z "$broken" ] && grep -q '^Error: Temporal properties were violated' "$out"; then
      broken=$(sed -n 's/^PROPERTY \([A-Za-z0-9_]*\)$/\1/p' "$cfg")
    fi
    passed=false
    if [ "$status" -eq 0 ] && grep -q 'No error has been found' "$out"; then passed=true; fi
    # Exit 137 is a kill: the limit of the container, or the system when it has no memory left.
    full=false
    if ! $passed && { [ "$status" -eq 137 ] || grep -qE 'Java ran out of memory|java\.lang\.OutOfMemoryError|insufficient memory for the Java Runtime' "$out"; }; then
      full=true
      broken=
    fi

    fault=
    if $full; then
      fault="TLC ran out of memory (exit $status)"
    elif [[ $case_name == planted-* ]]; then
      rule=${case_name#planted-}
      rule=${rule%%-*}
      if [ "$broken" = "$rule" ]; then
        result="found as expected"
      elif $passed; then
        fault="the planted fault was not found: $rule held"
      else
        other="TLC stopped (exit $status)"
        [ -z "$broken" ] || other="$broken broke"
        fault="expected $rule to break, but $other"
      fi
    elif $passed; then
      result=ok
    elif [ -n "$broken" ]; then
      fault="$broken is broken"
    else
      fault="TLC stopped (exit $status)"
    fi
    if [ -z "$fault" ] && [ "${CI:-}" = true ] && [ "$seconds" -gt "$longest" ]; then
      fault="the setting took more than $longest s, the limit in CI"
    fi
    [ -z "$fault" ] || result="FAULT: $fault"

    echo "$name.$case_name: ${situations:-0} situations, $seconds s, $result"
    if [ -n "$broken" ]; then
      steps "$model" "$out"
    fi
    if [ -n "$fault" ]; then
      faults=$((faults + 1))
      if [ -z "$broken" ] && ! $passed; then tail -n 20 "$out"; fi
    fi
  done
done

[ "$faults" -eq 0 ] || die "$faults fault(s)"
