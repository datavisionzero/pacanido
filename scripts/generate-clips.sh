#!/bin/sh
# Run from the repository root using FFmpeg 5.1.9.
set -eu
ffmpeg -nostdin -hide_banner -loglevel error -y \
  -f lavfi -i "testsrc2=size=480x270:rate=24:duration=24" -f lavfi -i "sine=frequency=220:duration=24" \
  -vf scale=320:-2 -c:v libx264 -threads 1 -crf 25 -c:a aac -b:a 64k -movflags +faststart samples/library/signal-320.mp4
ffmpeg -nostdin -hide_banner -loglevel error -y \
  -f lavfi -i "testsrc2=size=480x270:rate=24:duration=24" -f lavfi -i "sine=frequency=220:duration=24" \
  -c:v libvpx-vp9 -cpu-used 5 -threads 1 -b:v 450k -c:a libopus -fflags +bitexact samples/library/signal-480.webm
ffmpeg -nostdin -hide_banner -loglevel error -y -ss 5 -i samples/library/signal-480.webm \
  -frames:v 1 -threads 1 samples/library/artwork/signal.jpg
