#!/usr/bin/env bash
# Self-check for mutation-plan.sh: builds a scratch repo, applies fixture diffs and compares the plan JSON.
# Usage: bash .github/scripts/mutation-plan.test.sh
set -euo pipefail

plan="$(cd "$(dirname "$0")" && pwd)/mutation-plan.sh"
repo="$(mktemp -d)"
trap 'rm -rf "$repo"' EXIT
cd "$repo"
git init -q -b main
git config user.email t@t
git config user.name t
git commit -q --allow-empty -m base
fail=0

# check <label> <expected job names, comma separated> <changed file>...
check() {
    local label="$1" expected="$2"; shift 2
    git checkout -q -B change main
    for f in "$@"; do mkdir -p "$(dirname "$f")"; echo "$RANDOM" >> "$f"; done
    git add -A && git commit -q -m change
    local json names
    json="$(bash "$plan" main)"
    names="$(grep -o '"name":"[^"]*"' <<< "$json" | cut -d'"' -f4 | paste -sd, - || true)"
    echo "$label: $json"
    if [ "$names" != "$expected" ]; then echo "FAIL $label: expected [$expected] got [$names]"; fail=1; fi
}

check "JobProcessor only" "core-jobs" src/Squirrel.Core/Pipeline/JobProcessor.cs
check "Core file" "core" src/Squirrel.Core/Access.cs
check "Core and JobProcessor" "core,core-jobs" src/Squirrel.Core/Access.cs src/Squirrel.Core/Pipeline/JobProcessor.cs
check "Test csproj bump still runs its job" "api" tests/Squirrel.Api.Tests/Squirrel.Api.Tests.csproj
check "Shared file" "core,api,adapters,api-web,mcp,pipeline,worker,core-jobs" Directory.Build.props
check "Mcp file" "mcp" src/Squirrel.Mcp/SquirrelTools.cs
check "Unrelated file" "" README.md
exit "$fail"
