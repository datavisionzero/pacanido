#!/bin/sh
set -eu
dotnet build sdk/dotnet/examples
docker run --rm --user "$(id -u):$(id -g)" -e HOME=/tmp/swift -v "$PWD/sdk/swift:/src" -w /src swift:6.2 swift build
# Keep downloaded dependencies between runs (CI restores this folder from its cache) and download
# from a mirror of Maven Central first (tests/gradle-mirror.gradle). Gradle retries transient errors
# itself, and the whole build runs again when a dependency still could not be downloaded (HTTP 429).
gradle_home="${PACANIDO_GRADLE_HOME:-${XDG_CACHE_HOME:-$HOME/.cache}/pacanido/gradle}"
mkdir -p "$gradle_home"
gradle_log=$(mktemp)
trap 'rm -f "$gradle_log"' EXIT
for attempt in 1 2 3; do
    status=0
    docker run --rm --user "$(id -u):$(id -g)" -e GRADLE_USER_HOME=/gradle -v "$gradle_home:/gradle" -v "$PWD/sdk/kotlin:/src" -v "$PWD/tests/gradle-mirror.gradle:/mirror.gradle:ro" -w /src gradle:8.13-jdk21 \
        gradle --no-daemon --init-script /mirror.gradle -Dorg.gradle.internal.repository.max.retries=6 -Dorg.gradle.internal.repository.initial.backoff=2000 \
        test installDist > "$gradle_log" 2>&1 || status=$?
    cat "$gradle_log"
    [ "$status" -eq 0 ] && break
    if [ "$attempt" -eq 3 ] || ! grep -Eq 'Could not (resolve|GET|HEAD|download)|status code 429|Too Many Requests' "$gradle_log"; then
        exit "$status"
    fi
    echo "Gradle could not download a dependency; trying again in $((attempt * 60)) seconds." >&2
    sleep $((attempt * 60))
done
# Node runs the TypeScript SDK by stripping types without checking them; type-check it in a copy.
docker run --rm --user "$(id -u):$(id -g)" -e HOME=/tmp/node -v "$PWD/sdk/typescript:/sdk:ro" node:24-alpine sh -euc '
    mkdir -p /tmp/ts && cp /sdk/package.json /sdk/*.ts /tmp/ts && cd /tmp/ts
    npm install --silent --no-save --no-package-lock --no-audit --no-fund typescript@5 @types/node@24
    npx tsc --noEmit --strict --target es2022 --module nodenext --allowImportingTsExtensions --types node client.ts examples.ts'
PACANIDO_TEST_SCRIPT=tests/sdk-examples.py sh tests/docker-playback.sh "${1:-pacanido:0.1.0-rc.15}"
