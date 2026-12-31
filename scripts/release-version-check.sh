#!/usr/bin/env bash
# Tests scripts/release-version.sh for both release lines on throwaway VERSION/LINE files: the full version, the git
# tag, the image tags the release pushes (a named line never moves "latest" or a plain-number tag) and the reader
# extension version codes (0.6.2 = 6002 stays; every Blood code is above every all-C# code and rises with the version).
#   bash scripts/release-version-check.sh        prints "release-version check: N passed"
set -euo pipefail
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
tool="$here/release-version.sh"
work=$(mktemp -d)
trap 'rm -f "$work/VERSION" "$work/LINE"; rmdir "$work" 2>/dev/null || true' EXIT
passed=0

# tree <number> [line|-]: "-" writes no LINE file at all.
tree() { printf '%s\n' "$1" > "$work/VERSION"; rm -f "$work/LINE"; if [[ "${2:--}" != - ]]; then printf '%s\n' "$2" > "$work/LINE"; fi; }
ask() { bash "$tool" "$1" "$work"; }
expect() { # expect <what> <expected text (lines joined with a space)>
  local got; got=$(ask "$1" | tr '\n' ' ' | sed 's/ $//')
  [[ "$got" == "$2" ]] || { echo "FAIL $1 for $(cat "$work/VERSION")/$(cat "$work/LINE" 2>/dev/null || echo '(no LINE)'): expected '$2', got '$got'" >&2; exit 1; }
  passed=$((passed + 1))
}
refuse() { # refuse <what>: the tool must fail and print nothing on stdout
  local out
  if out=$(ask "$1" 2>/dev/null); then echo "FAIL $1 for $(cat "$work/VERSION")/$(cat "$work/LINE" 2>/dev/null || true) was accepted: '$out'" >&2; exit 1; fi
  [[ -z "$out" ]] || { echo "FAIL $1 printed '$out' although it failed" >&2; exit 1; }
  passed=$((passed + 1))
}

# The all-C# line: no LINE file, or an empty one. Everything is as it was for 0.6.2.
for line in - ''; do
  tree 0.6.2 "$line"
  expect number 0.6.2; expect line ''; expect full 0.6.2; expect git-tag v0.6.2
  expect image-tags '0.6.2 latest'; expect moving-tag latest; expect extension-code 6002
  expect changelog-heading '## 0.6.2'
done
tree 0.5.0; expect extension-code 5000
tree 0.99.999; expect extension-code 99999          # the highest all-C# code
tree 0.100.0; refuse extension-code                  # would reach the Blood range
tree 1.0.0; refuse extension-code

# The Blood line.
tree 0.1.0 blood
expect number 0.1.0; expect line blood; expect full blood-0.1.0; expect git-tag blood-0.1.0
expect image-tags 'blood-0.1.0 blood-latest'; expect moving-tag blood-latest; expect extension-code 101000
expect changelog-heading '## blood-0.1.0'
# Never the all-C# line's tags: no "latest", no plain number.
for tag in $(ask image-tags); do
  [[ "$tag" == blood-* ]] || { echo "FAIL the Blood line would push the tag '$tag'" >&2; exit 1; }
  passed=$((passed + 1))
done
# Monotonic: above every all-C# code, and rising with the version.
previous=99999
for number in 0.0.0 0.1.0 0.1.1 0.2.0 0.6.2 0.99.999 1.0.0 1.0.1 2.3.4 12.0.0; do
  tree "$number" blood
  code=$(ask extension-code)
  ((code > previous)) || { echo "FAIL blood-$number has code $code, not above $previous" >&2; exit 1; }
  previous=$code; passed=$((passed + 1))
done
tree 0.1.0 blood; [[ $(ask extension-code) -gt 6002 ]] || { echo 'FAIL blood-0.1.0 is not above 0.6.2' >&2; exit 1; }; passed=$((passed + 1))
# Windows line ends and a trailing space in the files are not part of the version.
printf '0.1.0\r\n' > "$work/VERSION"; printf 'blood \r\n' > "$work/LINE"; expect full blood-0.1.0

# Refused: a line inside VERSION, bad numbers, bad line names, an unknown line's extension code.
tree blood-0.1.0; refuse full
tree 0.1; refuse full
tree 0.1.0.0; refuse full
tree 01.1.0; refuse full
tree 0.1.0 Blood; refuse full
tree 0.1.0 'blood-x'; refuse image-tags
tree 0.1.0 latest; refuse image-tags
tree 0.1.0 9line; refuse full
tree 0.1.0 other; expect full other-0.1.0; expect image-tags 'other-0.1.0 other-latest'; refuse extension-code
tree 0.1.0 blood; refuse nonsense
rm -f "$work/VERSION"; refuse full

echo "release-version check: $passed passed"
