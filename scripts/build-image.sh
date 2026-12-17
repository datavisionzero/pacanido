#!/bin/sh
# Use a private BuildKit builder for cross-builds and the optional Actions cache.
# The native local build still uses the user's normal Docker cache.
set -eu
arch=$1
shift
cache=${PACANIDO_BUILD_CACHE:-}
if [ "$arch" = native ] && [ -z "$cache" ]; then
    exec docker build "$@" .
fi
builder=$(docker buildx create --driver docker-container)
trap 'docker buildx rm "$builder" >/dev/null' EXIT
if [ "$arch" = native ]; then
    set -- "$@" --load
else
    set -- "$@" --platform "linux/$arch"
fi
if [ -n "$cache" ]; then
    if [ -f "$cache/index.json" ]; then
        set -- "$@" --cache-from "type=local,src=$cache"
    fi
    if [ "${PACANIDO_SAVE_CACHE:-false}" = true ]; then
        set -- "$@" --cache-to "type=local,dest=$cache-new,mode=max,ignore-error=true"
    fi
fi
docker buildx build --builder "$builder" "$@" .
