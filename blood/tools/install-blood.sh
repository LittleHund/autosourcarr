#!/bin/sh
# Installs the pinned Blood toolchain into /opt/blood (or $BLOOD_HOME) from its release archive, verified by SHA-256.
# Used by the image build stage (docker/Dockerfile, stage "blood"), by CI and by tools/build-linux-in-container.sh.
# Linux x86-64 only. Needs curl, tar and sha256sum. Nothing is installed when the checksum differs.
# The download folder (a new folder under the system temp folder) is left in place: in a build stage or a throwaway
# container it goes away with it; elsewhere remove it by hand if you want the space back.
set -eu
version="${BLOOD_VERSION:-0.0.26}"
sha256="${BLOOD_SHA256:-48d8559540831112ae35d5699db990eec5176566eee8e3ac29505fd34e62c1e6}"
target="${BLOOD_HOME:-/opt/blood}"
archive="blood-$version-linux-x86_64.tar.gz"
if [ -e "$target" ]; then echo "$target already exists" >&2; exit 1; fi
tmp=$(mktemp -d)
curl -fsSL "https://github.com/anomalyco/blood/releases/download/v$version/$archive" -o "$tmp/$archive"
echo "$sha256  $tmp/$archive" | sha256sum -c -
mkdir -p "$tmp/install"
tar -xzf "$tmp/$archive" -C "$tmp/install"
# The archive holds the compiler and its precompiled standard library; they must stay together.
test -x "$tmp/install/blood"
test -s "$tmp/install/std-store/sysroot.k2"
mkdir -p "$(dirname "$target")"
mv "$tmp/install" "$target"
"$target/blood" --version
