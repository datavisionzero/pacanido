#!/bin/sh
# Run all suites on one local image, or one suite per nightly runner.
set -eu
image=${1:?Usage: sh tests/acceptance.sh IMAGE [integration|catalog|files|browser|sdk]}
suite=${2:-all}

run() {
    if [ "${GITHUB_ACTIONS:-}" = true ]; then
        echo "::group::$*"
        "$@" || {
            status=$?
            echo "::endgroup::"
            echo "::error::Failed with exit code $status: $*"
            exit "$status"
        }
        echo "::endgroup::"
    else
        echo "Running $*"
        "$@"
    fi
}

catalog() {
    run sh tests/lan-discovery.sh "$image"
    run sh tests/permissions.sh "$image"
    run sh tests/docker-playback.sh "$image"
    run sh tests/provider-status.sh "$image"
    run sh tests/ownership.sh "$image"
    run sh tests/provider-sync.sh "$image"
    for script in record-external-ids catalog-lifecycle portable-tools; do
        run env PACANIDO_TEST_SCRIPT="tests/$script.py" sh tests/docker-playback.sh "$image"
    done
}

files() {
    run sh tests/library-files.sh "$image"
    run sh tests/file-identity.sh "$image"
    run sh tests/https.sh "$image"
    run sh tests/plugins.sh "$image"
    run sh tests/plugin-template.sh
}

integration() {
    catalog
    files
}

browser() {
    run docker build -t pacanido-browser-test -f tests/Browser.Dockerfile .
    run sh tests/admin-browser.sh "$image"
    run sh tests/catalog-browser.sh "$image"
    run sh tests/player-session.sh "$image"
    run sh tests/library-files-browser.sh "$image"
    run env PACANIDO_BROWSER_TEST=1 sh tests/restore-proxy.sh "$image"
}

sdk() {
    run sh tests/sdk-build.sh "$image"
}

case "$suite" in
    integration) integration ;;
    catalog) catalog ;;
    files) files ;;
    browser) browser ;;
    sdk) sdk ;;
    all) integration; browser; sdk ;;
    *) echo "Unknown acceptance suite: $suite" >&2; exit 2 ;;
esac
