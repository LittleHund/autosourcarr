#!/bin/sh
# Builds the Blood core library for the machine it runs on into blood/out/ (see blood/README.md).
# Needs Blood 0.0.26 on PATH and Clang 16+ (on Windows also lld-link and the MSVC build tools; run it from Git Bash).
# BLOOD_CPU defaults to "generic": the library must run on any x86-64 CPU (the release target is a home NAS).
set -eu
cd "$(dirname "$0")"
want=0.0.26
have=$(blood --version | awk '{print $2}')
if [ "$have" != "$want" ]; then
  echo "Blood $want is needed (blood/workspace.blood pins it); found ${have:-none}." >&2
  exit 1
fi
case "$(uname -s)" in
  Linux) library=out/libautosourcarr_core.so ;;
  Darwin) library=out/libautosourcarr_core.dylib ;;
  *) library=out/autosourcarr_core.dll ;;
esac
mkdir -p out
blood check
blood test
blood lint
BLOOD_CPU="${BLOOD_CPU:-generic}" blood build autosourcarr_core --emit cdylib --emit-header out/autosourcarr_core.h -o "$library"
ls -l "$library"
