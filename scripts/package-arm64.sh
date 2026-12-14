#!/bin/sh
# Export the release target locally and smoke-test it. Keep the host's default builder and image tag intact.
set -eu
output=${PACANIDO_RELEASE_DIRECTORY:-dist/pilot}
image=${PACANIDO_IMAGE:-pacanido:0.1.0-rc.27}
mkdir -p "$output"
builder=$(docker buildx create --driver docker-container)
smoke=pacanido-arm64-smoke:$$
qemu=$(mktemp -d)
cleanup() {
    docker buildx rm "$builder" >/dev/null
    docker image rm "$smoke" >/dev/null 2>&1 || true
    rm -rf "$qemu"
}
trap cleanup EXIT
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' src/Pacanido/Pacanido.csproj)
docker buildx build --builder "$builder" --platform linux/arm64 -t "$image" \
  --build-arg PACANIDO_VERSION="$version" --build-arg PACANIDO_REVISION="$(git rev-parse HEAD)" \
  --output "type=docker,dest=$output/pacanido-arm64.tar" .
# Load the archive under a separate tag and put the host's image back under the release tag.
previous=$(docker image inspect "$image" --format '{{.Id}}' 2>/dev/null || true)
docker load -q -i "$output/pacanido-arm64.tar" >/dev/null
docker tag "$image" "$smoke"
if [ -n "$previous" ]; then docker tag "$previous" "$image"; else docker image rm "$image" >/dev/null; fi
test "$(docker image inspect "$smoke" --format '{{.Os}}/{{.Architecture}}')" = linux/arm64
# Without binfmt emulation on the host, a static user-mode QEMU runs the arm64 binaries instead.
run() { entry=$1; shift; docker run --rm -i --platform linux/arm64 -w /app --entrypoint "$entry" "$smoke" "$@"; }
if ! run /usr/bin/dotnet --list-runtimes >/dev/null 2>&1; then
    container=$(docker create multiarch/qemu-user-static:x86_64-aarch64 /none)
    docker cp "$container:/usr/bin/qemu-aarch64-static" "$qemu/qemu-aarch64"
    docker rm "$container" >/dev/null
    run() { docker run --rm -i --platform linux/arm64 -w /app -v "$qemu/qemu-aarch64:/qemu:ro" --entrypoint /qemu "$smoke" "$@"; }
fi
{
    run /usr/bin/dotnet --list-runtimes
    # Capture first: in a pipeline the exit status of ffprobe would be lost.
    version=$(run /usr/bin/ffprobe -version)
    printf '%s\n' "$version" | head -1
    printf 'An arm64 smoke passphrase 2026\n' | run /usr/bin/dotnet /app/Pacanido.dll create-admin operator
    echo "arm64 smoke passed"
} > "$output/arm64-smoke.log" 2>&1
gzip -f "$output/pacanido-arm64.tar"
(cd "$output" && sha256sum pacanido-arm64.tar.gz > SHA256SUMS.arm64)
