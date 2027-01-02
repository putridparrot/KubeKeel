#!/usr/bin/env bash
# Unzips a packaged KubeKeel.app, checks its signature survived, and checks the app starts and stays up: the hardened
# runtime that notarization requires can stop an app that runs fine unsigned. It gets an empty home folder, so it
# sees no kubeconfig or settings.
#
#   tools/packaging/smoke-test-macos.sh <zip>
set -euo pipefail

zip="${1:?the packaged .zip}"
work="$(mktemp -d)"
pid=""
trap '[[ -z "$pid" ]] || kill "$pid" 2> /dev/null || true; rm -rf "$work"' EXIT

ditto -x -k "$zip" "$work"
app="$work/KubeKeel.app"
codesign --verify --deep --strict "$app"

if [[ "$zip" == *osx-x64* && "$(uname -m)" == arm64 ]] && ! arch -x86_64 /usr/bin/true 2> /dev/null; then
  echo "::warning::No Rosetta here, so the Intel app's signature was checked but it wasn't started"
  exit 0
fi

mkdir "$work/home"
HOME="$work/home" KUBECONFIG="$work/home/none" "$app/Contents/MacOS/KubeKeel" > "$work/output.log" 2>&1 &
pid=$!
for _ in {1..15}; do
  sleep 1
  if ! kill -0 "$pid" 2> /dev/null; then
    code=0; wait "$pid" || code=$?
    pid=""
    echo "error: the app exited (code $code) instead of staying open:" >&2
    cat "$work/output.log" >&2
    exit 1
  fi
done
echo "$(basename "$zip"): starts and stays up"
