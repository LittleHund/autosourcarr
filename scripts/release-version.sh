#!/usr/bin/env bash
# The release version of this source tree, for scripts and the release workflow (one place for the rules).
#
# Two files at the repository root:
#   VERSION  the number, always plain X.Y.Z                                   (0.1.0)
#   LINE     the release line, one lower-case word; absent or empty = the all-C# line   (blood)
# The version people and tags see is <line>-<number> (blood-0.1.0), or the plain number on the all-C# line (0.6.2).
#
#   bash scripts/release-version.sh <what> [root]
#     number          0.1.0
#     line            blood            (an empty line of output on the all-C# line)
#     full            blood-0.1.0      (0.6.2 on the all-C# line)
#     git-tag         blood-0.1.0      (v0.6.2 on the all-C# line)
#     image-tags      the tags the release pushes, one per line: blood-0.1.0 and blood-latest
#                     (0.6.2 and latest on the all-C# line). A named line never moves "latest" or a plain-number tag.
#     moving-tag      blood-latest     (latest on the all-C# line)
#     extension-code  the reader extension's Android version code: the all-C# line keeps
#                     major*1000000 + minor*1000 + patch (0.6.2 -> 6002) and must stay below 100000; the Blood line
#                     adds 100000 (blood-0.1.0 -> 101000), so an installed 0.6.2 extension always sees it as newer.
#     changelog-heading   the start of this release's CHANGELOG heading: "## blood-0.1.0"
# [root] is the folder holding VERSION and LINE (default: the repository this script is in); tests pass their own.
set -euo pipefail
what=${1:-}
root=${2:-$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)}
[[ -f "$root/VERSION" ]] || { echo "release-version: $root/VERSION is missing" >&2; exit 2; }
number=$(tr -d '\r\n \t' < "$root/VERSION")
line=''
if [[ -f "$root/LINE" ]]; then line=$(tr -d '\r\n \t' < "$root/LINE"); fi
[[ "$number" =~ ^(0|[1-9][0-9]{0,3})\.(0|[1-9][0-9]{0,3})\.(0|[1-9][0-9]{0,5})$ ]] \
  || { echo "release-version: VERSION must be a plain X.Y.Z number (the line goes into LINE), found '$number'" >&2; exit 2; }
major=${BASH_REMATCH[1]}; minor=${BASH_REMATCH[2]}; patch=${BASH_REMATCH[3]}
[[ -z "$line" || "$line" =~ ^[a-z][a-z0-9]{0,15}$ ]] \
  || { echo "release-version: LINE must be one lower-case word (letters and digits, at most 16), found '$line'" >&2; exit 2; }
# "latest" would make the moving tag latest-latest and the word is the all-C# line's own tag.
[[ "$line" != latest ]] || { echo 'release-version: LINE cannot be "latest"' >&2; exit 2; }
full=${line:+$line-}$number

extension_code() {
  # Keep in step with extension/module/build.gradle.kts (check-project.sh step 7 compares the two).
  local base=$((major * 1000000 + minor * 1000 + patch))
  ((minor < 1000 && patch < 1000)) || { echo "release-version: $number has a part of 1000 or more; the extension version code cannot hold it" >&2; exit 2; }
  case "$line" in
    '') ((base < 100000)) || { echo "release-version: an all-C# version code must stay below 100000 (the Blood line starts there); $number gives $base" >&2; exit 2; }
        echo "$base" ;;
    blood) ((base + 100000 <= 2100000000)) || { echo "release-version: $full is above Android's version code limit" >&2; exit 2; }
        echo $((base + 100000)) ;;
    *) echo "release-version: no reader extension version code is defined for the line '$line'" >&2; exit 2 ;;
  esac
}

case "$what" in
  number) echo "$number" ;;
  line) echo "$line" ;;
  full) echo "$full" ;;
  git-tag) if [[ -n "$line" ]]; then echo "$full"; else echo "v$number"; fi ;;
  moving-tag) echo "${line:+$line-}latest" ;;
  image-tags) echo "$full"; echo "${line:+$line-}latest" ;;
  extension-code) extension_code ;;
  changelog-heading) echo "## $full" ;;
  *) echo 'usage: release-version.sh number|line|full|git-tag|moving-tag|image-tags|extension-code|changelog-heading [root]' >&2; exit 2 ;;
esac
