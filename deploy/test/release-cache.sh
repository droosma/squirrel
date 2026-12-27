# shellcheck shell=bash
# Sourced by test-install.sh, with the repository root as the working folder.
# A release file in dist/ is used again only when <file>.inputs holds the hash of the code that the worktree has now.

# The hash covers the content, not the commit: committing a change that was built already does not build it again.
release_inputs_hash() {
    local files path
    files="$(git -c core.quotePath=false ls-files --cached --others --exclude-standard -- \
        src web deploy extension Directory.Build.props global.json dotnet-tools.json)" || return 1
    # Sorted: a commit moves a new file from one part of the list to the other.
    files="$(while IFS= read -r path; do [ ! -e "$path" ] || printf '%s\n' "$path"; done <<< "$files" | LC_ALL=C sort -u)"
    {
        printf '%s\n' "$files"
        while IFS= read -r path; do [ ! -x "$path" ] || printf 'x %s\n' "$path"; done <<< "$files"
        git hash-object --stdin-paths <<< "$files" || return 1
    } | sha256sum | cut -d ' ' -f 1
}

# base_release <version> <rid>: builds dist/squirrel-<version>-<rid>.tar.gz, or uses the one that is there.
base_release() {
    local file="dist/squirrel-$1-$2.tar.gz" hash after
    hash="$(release_inputs_hash)" || return 1
    if [ "${SQUIRREL_TEST_REBUILD:-0}" != 1 ] && [ -f "$file" ] && [ "$(cat "$file.inputs" 2>/dev/null)" = "$hash" ]; then
        echo "base release: the code did not change, $file is used again"
        return 0
    fi
    if [ "${SQUIRREL_TEST_REBUILD:-0}" = 1 ]; then echo "base release: building $file (SQUIRREL_TEST_REBUILD=1)"
    elif [ -f "$file" ]; then echo "base release: building $file (it was not built from the code in this worktree)"
    else echo "base release: building $file (there is none yet)"
    fi
    # Before the build: a build that stops leaves no file that a next run trusts.
    rm -f "$file.inputs"
    bash deploy/build-release.sh "$1" "$2" || return 1
    after="$(release_inputs_hash)" || return 1
    [ "$after" = "$hash" ] || { echo "error: the code changed during the build: run the test again" >&2; return 1; }
    printf '%s\n' "$hash" > "$file.inputs"
}
