#!/bin/sh
set -eu
dotnet build sdk/dotnet/examples
docker run --rm --user "$(id -u):$(id -g)" -e HOME=/tmp/swift -v "$PWD/sdk/swift:/src" -w /src swift:6.2 swift build
docker run --rm --user "$(id -u):$(id -g)" -e GRADLE_USER_HOME=/tmp/gradle -v "$PWD/sdk/kotlin:/src" -w /src gradle:9-jdk21 gradle --no-daemon installDist
PACANIDO_TEST_SCRIPT=tests/sdk-examples.py sh tests/docker-playback.sh "${1:-pacanido:0.1.0-rc.10}"
