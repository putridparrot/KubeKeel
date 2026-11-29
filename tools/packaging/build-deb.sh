#!/usr/bin/env bash
# Builds a .deb of a linux-x64 publish of KubeKeel, for Debian, Ubuntu and their derivatives.
#
#   tools/packaging/build-deb.sh <publish dir> <version> <output dir>
#
# The package installs the app to /opt/kubekeel, `kubekeel` on the PATH, a menu entry and its icon. Its Depends line
# comes from what the native libraries actually link against (dpkg-shlibdeps), so WebKitGTK and GTK are installed
# with it; plus what .NET loads at run time without linking (ICU, OpenSSL). Needs dpkg-dev, and the libraries the
# app links against installed where it runs (Photino: libwebkit2gtk-4.1-0 and libnotify4).
#
# Run by .github/workflows/dotnet-desktop.yml; to try it locally (from the repo root, after a linux-x64 publish):
#   docker run --rm -v "$PWD:/src" -w /src ubuntu:24.04 bash -c \
#     "apt-get update -qq && apt-get install -y -qq dpkg-dev libwebkit2gtk-4.1-0 libnotify4 >/dev/null && tools/packaging/build-deb.sh publish/linux-x64 0.1.0 dist"
set -euo pipefail

publish="${1:?publish directory}"
version="${2:?version}"
out="${3:?output directory}"

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
maintainer="${DEB_MAINTAINER:-KubeKeel <noreply@github.com>}"

# Debian versions sort "~" before anything, so a CI build (0.1.0-ci.42) comes before the release (0.1.0)
deb_version="${version/-/\~}"
deb_version="${deb_version//-/.}"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
root="$work/root"

# ---------- files ----------
install -d "$root/opt/kubekeel" "$root/usr/bin" "$root/usr/share/applications" \
           "$root/usr/share/icons/hicolor/256x256/apps" "$root/usr/share/icons/hicolor/scalable/apps" \
           "$root/usr/share/doc/kubekeel" "$root/DEBIAN"
cp -R "$publish/." "$root/opt/kubekeel/"
chmod 755 "$root/opt/kubekeel/KubeKeel"
ln -s /opt/kubekeel/KubeKeel "$root/usr/bin/kubekeel"

install -m 644 "$repo/src/KubeKeel.Desktop/appicon.png" "$root/usr/share/icons/hicolor/256x256/apps/kubekeel.png"
install -m 644 "$repo/src/KubeKeel.Desktop/appicon.svg" "$root/usr/share/icons/hicolor/scalable/apps/kubekeel.svg"
install -m 644 "$repo/LICENSE" "$root/usr/share/doc/kubekeel/copyright"

cat > "$root/usr/share/applications/kubekeel.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=KubeKeel
GenericName=Kubernetes desktop
Comment=See what's wrong with your cluster, why, and how to fix it
Exec=kubekeel
Icon=kubekeel
Terminal=false
Categories=Development;Utility;
Keywords=kubernetes;k8s;kubectl;cluster;helm;
EOF

# ---------- dependencies ----------
# dpkg-shlibdeps reads the ELF files' NEEDED entries and maps each library to the package that provides it
mkdir -p "$work/shlibs/debian"
printf 'Source: kubekeel\n\nPackage: kubekeel\nArchitecture: amd64\n' > "$work/shlibs/debian/control"
# (not libcoreclrtraceptprovider.so: .NET's LTTng tracing hook, only loaded when LTTng is installed, so its
# liblttng-ust isn't a dependency)
mapfile -t elves < <(find "$root/opt/kubekeel" -type f \( -name '*.so' -o -name '*.so.*' -o -name KubeKeel \) \
    ! -name 'libcoreclrtraceptprovider.so' -exec sh -c 'head -c 4 "$1" | grep -q "ELF" && echo "$1"' _ {} \;)
if ! shlibs="$(cd "$work/shlibs" && dpkg-shlibdeps -O --ignore-missing-info -l"$root/opt/kubekeel" "${elves[@]}" 2> "$work/shlibdeps.log")"; then
    grep -E 'error|cannot find' "$work/shlibdeps.log" >&2
    echo "dpkg-shlibdeps couldn't resolve the libraries above: install the packages that provide them here first" >&2
    exit 1
fi
linked="$(sed -n 's/^shlibs:Depends=//p' <<< "$shlibs")"

# loaded with dlopen, so not in NEEDED: ICU (globalization) and OpenSSL (HTTPS), under each distro release's name
runtime="libicu76 | libicu74 | libicu72 | libicu71 | libicu70 | libicu67 | libicu66, libssl3t64 | libssl3 | libssl1.1"

installed_size="$(du -sk "$root" | cut -f1)"
cat > "$root/DEBIAN/control" <<EOF
Package: kubekeel
Version: $deb_version
Architecture: amd64
Maintainer: $maintainer
Installed-Size: $installed_size
Depends: $linked, $runtime
Section: devel
Priority: optional
Homepage: https://github.com/putridparrot/KubeKeel
Description: Kubernetes desktop: see what's wrong with your cluster, why, and how to fix it
 KubeKeel is a desktop app for Kubernetes clusters: live resource lists, an
 overview of what needs attention and how to fix it, logs, events, port
 forwards, Helm releases, YAML editing and shells. It reads ~/.kube/config,
 so if kubectl works, it does too.
EOF

mkdir -p "$out"
package="$out/kubekeel_${deb_version}_amd64.deb"
dpkg-deb --build --root-owner-group -Zxz "$root" "$package" >/dev/null
echo "$package"
echo "Depends: $linked, $runtime"
