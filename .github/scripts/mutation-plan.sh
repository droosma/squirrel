#!/usr/bin/env bash
# Prints the mutation matrix as JSON (a list of {name, tests, config}) for the files that changed.
# Usage: mutation-plan.sh all            every job (manual run)
#        mutation-plan.sh <base-ref>     only the jobs whose mutated project or test project changed since <base-ref>
# A job runs when a changed path starts with one of its prefixes. A prefix with a leading ! removes a path (core's config excludes JobProcessor.cs; core-jobs mutates it). A change to a shared build file runs every job.
set -euo pipefail

# name | test project | Stryker config | path prefixes that affect the job (the mutated code and its tests)
JOBS='core|tests/Squirrel.Core.Tests|stryker-config.json|src/Squirrel.Core/ !src/Squirrel.Core/Pipeline/JobProcessor.cs tests/Squirrel.Core.Tests/
api|tests/Squirrel.Api.Tests|stryker-config.json|src/Squirrel.Api/ tests/Squirrel.Api.Tests/
adapters|tests/Squirrel.Adapters.Tests|stryker-config.json|src/Squirrel.Adapters/ tests/Squirrel.Adapters.Tests/
api-web|tests/Squirrel.Api.Web.Tests|stryker-config.json|src/Squirrel.Api.Web/ tests/Squirrel.Api.Web.Tests/
mcp|tests/Squirrel.Api.Web.Tests|stryker-mcp.json|src/Squirrel.Mcp/ tests/Squirrel.Api.Web.Tests/
pipeline|tests/Squirrel.Worker.Tests|stryker-pipeline.json|src/Squirrel.Pipeline/ tests/Squirrel.Worker.Tests/
worker|tests/Squirrel.Worker.Tests|stryker-worker.json|src/Squirrel.Worker/ tests/Squirrel.Worker.Tests/
core-jobs|tests/Squirrel.Worker.Tests|stryker-core.json|src/Squirrel.Core/Pipeline/JobProcessor.cs tests/Squirrel.Worker.Tests/'

# Files that change how every project builds, or how mutation testing runs.
SHARED='global.json Directory.Build.props dotnet-tools.json Squirrel.slnx .github/workflows/mutation.yml .github/scripts/mutation-plan.sh'

base="${1:?usage: mutation-plan.sh all|<base-ref>}"
changed=""
if [ "$base" != all ]; then
    changed="$(git diff --name-only "$base...HEAD")"
    for file in $SHARED; do
        if grep -qxF "$file" <<< "$changed"; then base=all; break; fi
    done
fi

entries=()
while IFS='|' read -r name tests config prefixes; do
    run=false
    if [ "$base" = all ]; then
        run=true
    else
        mine="$changed"
        for prefix in $prefixes; do
            if [[ $prefix == !* ]]; then mine="$(grep -v "^${prefix#!}" <<< "$mine" || true)"; fi
        done
        for prefix in $prefixes; do
            [[ $prefix == !* ]] && continue
            if grep -q "^${prefix//./\\.}" <<< "$mine"; then run=true; break; fi
        done
    fi
    if [ "$run" = true ]; then
        entries+=("$(printf '{"name":"%s","tests":"%s","config":"%s"}' "$name" "$tests" "$config")")
    fi
done <<< "$JOBS"
(IFS=,; echo "[${entries[*]}]")
