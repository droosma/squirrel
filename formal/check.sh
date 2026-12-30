#!/usr/bin/env bash
# Checks the models in formal/ with TLC. Usage: formal/check.sh [name]
# <name>.<case>.cfg must pass. <name>.planted-<Rule>[-<what>].cfg must break the invariant or property <Rule>.
# A setting that checks a property (liveness) names one property on one line: PROPERTY <Rule>.
set -euo pipefail

version=1.7.4
sha=936a262061c914694dfd669a543be24573c45d5aa0ff20a8b96b23d01e050e88
url=https://github.com/tlaplus/tlaplus/releases/download/v$version/tla2tools.jar
image=eclipse-temurin:21-jre@sha256:29a28010cbba870b62ada5c495c258393aef8476c9ba886059de4901024bbd6b

die() { echo "formal/check.sh: $*" >&2; exit 1; }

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
if [ "${major:-0}" -ge 17 ]; then
  # TLC unpacks its standard modules into java.io.tmpdir, so runs that share it read half-written files.
  tlc() {
    mkdir -p "$meta/tmp/${1%.cfg}"
    (cd "$dir" && java -XX:+UseParallelGC -Djava.io.tmpdir="$meta/tmp/${1%.cfg}" -cp "$jar" tlc2.TLC -metadir "$meta/states/${1%.cfg}" -config "$1" "$2")
  }
elif command -v docker >/dev/null; then
  tlc() {
    docker run --rm --network none --user "$(id -u):$(id -g)" -w /formal \
      -v "$dir:/formal:ro" -v "$jar:/tla2tools.jar:ro" "$image" \
      java -XX:+UseParallelGC -cp /tla2tools.jar tlc2.TLC -metadir /tmp/states -config "$1" "$2"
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

# The settings run side by side, at most 4 at a time for the memory of their JVMs. The report keeps their order.
slots=$(getconf _NPROCESSORS_ONLN)
[ "$slots" -le 4 ] || slots=4

run() {
  local started=$SECONDS status=0
  tlc "$1" "$2" >"$meta/${1%.cfg}.out" 2>&1 || status=$?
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

    fault=
    if [[ $case_name == planted-* ]]; then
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
