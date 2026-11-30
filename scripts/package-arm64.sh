#!/bin/sh
# Export the release target locally. Keep the host's default builder and image tag intact.
set -eu
output=${PACANIDO_RELEASE_DIRECTORY:-dist/pilot}
image=${PACANIDO_IMAGE:-pacanido:0.1.0-rc.1}
mkdir -p "$output"
builder=$(docker buildx create --driver docker-container)
trap 'docker buildx rm "$builder" >/dev/null' EXIT
docker buildx build --builder "$builder" --platform linux/arm64 -t "$image" \
  --output "type=docker,dest=$output/pacanido-arm64.tar" .
gzip -f "$output/pacanido-arm64.tar"
(cd "$output" && sha256sum pacanido-arm64.tar.gz > SHA256SUMS.arm64)
