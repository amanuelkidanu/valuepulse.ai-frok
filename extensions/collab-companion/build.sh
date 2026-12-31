#!/usr/bin/env bash
# Builds the Companion download served by the app: frontend/public/downloads/collab-companion.zip
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
out="$here/../../frontend/public/downloads/collab-companion.zip"
tmp="$(mktemp -d)"
trap 'rm -r "$tmp"' EXIT
mkdir "$tmp/collab-companion"
# everything the extension loads; build.sh itself stays out
cp "$here"/*.json "$here"/*.html "$here"/*.js "$here"/README.md "$tmp/collab-companion/"
cp -R "$here/icons" "$tmp/collab-companion/icons"
rm -f "$out"
(cd "$tmp" && zip -qrX "$out" collab-companion)
echo "wrote $out"
unzip -l "$out" | tail -n +4 | sed '$d' | sed '$d' | awk '{print $4}'
