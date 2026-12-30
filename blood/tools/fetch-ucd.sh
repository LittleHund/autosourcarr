#!/bin/sh
# Downloads the Unicode Character Database files the table generator reads, verified by SHA-256, into the folder
# given as the first argument (default: blood/.ucd, which git ignores). See blood/README.md, "Generated tables".
#   15.1.0: normalization (what .NET 10's ICU uses on the release image and on Windows 11 today)
#   16.0.0: character categories (what .NET 10's own tables use)
set -eu
target="${1:-$(cd "$(dirname "$0")/.." && pwd)/.ucd}"
fetch() {
  mkdir -p "$target/$1"
  curl -fsSL "https://www.unicode.org/Public/$1/ucd/$2" -o "$target/$1/$2"
  echo "$3  $target/$1/$2" | sha256sum -c -
}
fetch 15.1.0 UnicodeData.txt 2fc713e6a31a87c4850a37fe2caffa4218180fadb5de86b43a143ddb4581fb86
fetch 15.1.0 CompositionExclusions.txt 59d2d9e3dfdf0a999cf9dae11d594f053631222679a2f5710315ea07f7fe82af
fetch 16.0.0 UnicodeData.txt ff58e5823bd095166564a006e47d111130813dcf8bf234ef79fa51a870edb48f
fetch 16.0.0 CompositionExclusions.txt 89e83cf9cc8bef6c1f8bf77e42cf6f0341dfa42e66261f4dbe9b492e7a23c8ee
echo "Unicode Character Database files are in $target"
