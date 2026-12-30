#!/bin/sh
# Builds blood/out/libautosourcarr_core.so in a throwaway Ubuntu 24.04 container (the release image's base), for
# local Linux tests from a machine that cannot build for Linux itself (Windows: Blood cannot cross-link without a
# glibc sysroot). Usage, from the repository root:   sh blood/tools/build-linux-in-container.sh
# The container is removed when it ends (docker run --rm); nothing is installed on the host. Hard rule 13 is about
# run time: this is a build tool, like the build stages of docker/Dockerfile.
set -eu
root=$(cd "$(dirname "$0")/.." && pwd)
mount=$(cygpath -w "$root" 2>/dev/null || echo "$root")
MSYS_NO_PATHCONV=1 docker run --rm -v "$mount:/src/blood" -w /src/blood ubuntu:24.04 sh -c '
  set -eu
  export DEBIAN_FRONTEND=noninteractive
  apt-get update -qq
  apt-get install -y -qq --no-install-recommends ca-certificates curl clang lld libc6-dev binutils >/dev/null
  sh tools/install-blood.sh
  export PATH=/opt/blood:$PATH BLOOD_DB=/tmp/blood-db
  sh build.sh
  sh tools/check-library.sh out/libautosourcarr_core.so
'
