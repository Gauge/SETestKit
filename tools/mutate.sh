#!/usr/bin/env bash
# setk mutate <file> <find> <replace> [-- <test command>]
#
# A mutation check: does the test suite notice when this code is wrong? Replaces the first exact
# occurrence of <find> in <file> with <replace> (plain text, no regex; it must occur), runs the test
# command, and ALWAYS puts the file back, even on Ctrl-C. Reports KILLED (a test failed: good) or
# SURVIVED (every test still passed: the behaviour is untested).
#
# The test command defaults to [tests] command in setk.ini (run from the mod root), else
# "bash tools/validate.sh". A mutant the compiler rejects counts as killed, and says so.
# Exit status: 0 killed, 1 survived, 2 usage or setup error.
source "$(dirname "$(readlink -f "${BASH_SOURCE[0]}")")/../lib/common.sh"

[ $# -ge 3 ] || { sed -n '2,10p' "$0" | sed 's/^# \{0,1\}//'; exit 2; }
file="$1" find="$2" replace="$3"; shift 3
[ "${1:-}" = -- ] && shift
run_in="$(pwd)"
if [ $# -gt 0 ]; then test_cmd=("$@")
else test_cmd=(bash -c "$(cfg tests command 'bash tools/validate.sh')"); run_in="${root:-$run_in}"; fi

[ -f "$file" ] || die "no file $file"
file="$(readlink -f "$file")"
backup="$state/mutate.$(basename "$file").original"
[ -e "$backup" ] && die "$backup exists: a previous mutation was not restored; compare it with $file and put it back by hand"

cp -p "$file" "$backup" || die "cannot back up $file"
restore() { [ -f "$backup" ] && mv -f "$backup" "$file"; }
trap restore EXIT
trap 'exit 130' INT TERM

python3 -I - "$file" "$find" "$replace" <<'EOF' || exit 2
import sys
path, find, replace = sys.argv[1:]
raw = open(path, 'rb').read()
bom = raw.startswith(b'\xef\xbb\xbf')
text = raw.decode('utf-8-sig')
count = text.count(find)
if count == 0:
    sys.exit('setk: the text to replace does not occur in %s' % path)
if count > 1:
    print('setk: %d occurrences; mutating the first' % count, file=sys.stderr)
open(path, 'wb').write((b'\xef\xbb\xbf' if bom else b'') + text.replace(find, replace, 1).encode('utf-8'))
EOF

echo "mutated $file: '$find' -> '$replace'"
echo "running: ${test_cmd[*]}"
if (cd "$run_in" && heavy "${test_cmd[@]}") > "$state/mutate.log" 2>&1; then
  echo "SURVIVED: every test passed with the mutation (log: $state/mutate.log)"
  exit 1
fi
if grep -qE "error CS[0-9]+|error MDK" "$state/mutate.log"; then echo "KILLED (by the compiler: the mutant did not build; pick one that does)"
else echo "KILLED: the tests failed, as they should"; fi
grep -E "^\s+Failed |error |FAIL" "$state/mutate.log" | head -8
exit 0
