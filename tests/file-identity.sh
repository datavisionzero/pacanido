#!/bin/sh
set -eu
PACANIDO_TEST_MEDIA=$(mktemp -d)
trap 'rm -rf "$PACANIDO_TEST_MEDIA"' EXIT
chmod 755 "$PACANIDO_TEST_MEDIA"
cp samples/library/signal-320.mp4 "$PACANIDO_TEST_MEDIA/clip.mp4"
export PACANIDO_TEST_MEDIA
PACANIDO_TEST_SCRIPT=tests/file-identity.py sh tests/docker-playback.sh "${1:-pacanido:0.1.0-rc.16}"
