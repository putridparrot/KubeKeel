#!/usr/bin/env bash
# Installs a KubeKeel .deb on a clean system and checks the app starts: apt must resolve every dependency from the
# package's Depends line, and the app must still be running after a few seconds under a virtual display (a missing
# library, or one .NET loads at run time such as ICU, makes it exit at once). Needs root; run it in a fresh container:
#
#   docker run --rm -v "$PWD:/src" -w /src ubuntu:24.04 tools/packaging/smoke-test-deb.sh dist/kubekeel_*.deb
set -euo pipefail

package="${1:?the .deb to test}"
export DEBIAN_FRONTEND=noninteractive

apt-get update -qq
apt-get install -y -qq "$(realpath "$package")" > /tmp/install.log 2>&1 || { tail -20 /tmp/install.log; exit 1; }
echo "Installed: $(dpkg-query -W -f '${Package} ${Version}' kubekeel)"
command -v kubekeel

# a virtual display to start the app in; it has no kubeconfig here, so it opens on the Clusters page
apt-get install -y -qq xvfb xauth dbus-x11 > /dev/null 2>&1
export HOME="$(mktemp -d)"
set +e
timeout 20 xvfb-run -a dbus-launch --exit-with-session kubekeel > /tmp/app.log 2>&1
status=$?
set -e

if [[ $status -eq 124 ]]; then
    echo "The app started and was still running after 20s"
else
    echo "The app exited with code $status:" >&2
    tail -30 /tmp/app.log >&2
    exit 1
fi
