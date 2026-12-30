#!/bin/sh
# Checks a built Linux library before it is shipped: the boundary symbols are exported, it needs nothing but the C
# library, and it uses no AVX (the release target may be a CPU without it; BLOOD_CPU=generic).
set -eu
library="$1"
for symbol in asc_abi_version asc_call blood_thread_enter blood_last_trap_code blood_last_trap_msg; do
  nm -D --defined-only "$library" | grep -q " $symbol\$" || { echo "$library does not export $symbol" >&2; exit 1; }
done
needed=$(readelf -d "$library" | sed -n 's/.*(NEEDED).*\[\(.*\)\]/\1/p' | sort | tr '\n' ' ')
for name in $needed; do
  case "$name" in libc.so.6|libm.so.6|ld-linux-x86-64.so.2) ;; *) echo "$library needs $name" >&2; exit 1 ;; esac
done
wide=$(objdump -d "$library" | grep -c '%[yz]mm' || true)
if [ "$wide" != "0" ]; then echo "$library has $wide AVX instructions; build it with BLOOD_CPU=generic" >&2; exit 1; fi
glibc=$(objdump -T "$library" | grep -o 'GLIBC_[0-9.]*' | sort -uV | tail -1)
echo "$library: $(stat -c %s "$library") bytes, needs: $needed, newest symbol version: $glibc, no AVX"
