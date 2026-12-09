#!/bin/sh
set -eu
dotnet build sdk/dotnet/examples
docker run --rm --user "$(id -u):$(id -g)" -e HOME=/tmp/swift -v "$PWD/sdk/swift:/src" -w /src swift:6.2 swift build
docker run --rm --user "$(id -u):$(id -g)" -e GRADLE_USER_HOME=/tmp/gradle -v "$PWD/sdk/kotlin:/src" -w /src gradle:8.13-jdk21 gradle --no-daemon test installDist
# Node runs the TypeScript SDK by stripping types without checking them; type-check it in a copy.
docker run --rm --user "$(id -u):$(id -g)" -e HOME=/tmp/node -v "$PWD/sdk/typescript:/sdk:ro" node:24-alpine sh -euc '
    mkdir -p /tmp/ts && cp /sdk/package.json /sdk/*.ts /tmp/ts && cd /tmp/ts
    npm install --silent --no-save --no-package-lock --no-audit --no-fund typescript@5 @types/node@24
    npx tsc --noEmit --strict --target es2022 --module nodenext --allowImportingTsExtensions --types node client.ts examples.ts'
PACANIDO_TEST_SCRIPT=tests/sdk-examples.py sh tests/docker-playback.sh "${1:-pacanido:0.1.0-rc.13}"
