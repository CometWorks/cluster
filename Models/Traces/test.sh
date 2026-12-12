#!/usr/bin/env bash
# Checks the trace tooling against four small logs with a known verdict (README.md, "Samples"):
# one valid abort and three sequences the current protocol rules out.
set -uo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
# Without failures: the rejected sample has no node logs, and with a failure budget of 2 TLC needs
# hours to rule out every behavior.
export MODELS_MAX_FAILURES="${MODELS_MAX_FAILURES:-0}"
out="$(mktemp -d "${TMPDIR:-/tmp}/handover-traces-test.XXXXXX")"
"$here/check-run.sh" "$here/samples" --out "$out" | tee "$out/summary.txt"
failed=0
expect() { grep -qE "$1" "$out/summary.txt" || { echo "test.sh: missing: $1" >&2; failed=1; }; }
expect '^PASS .*samples/accepted '
expect '^FAIL .*samples/rejected '
expect '^FAIL .*samples/late-thaw '
expect 'REJECTED shape .*Gateway event 5 of 7: released'
expect '^FAIL .*samples/missing-source '
expect 'REJECTED shape .*Gateway event 2 of 3: source-thaw-not-found'
expect 'REJECTED shape .*n2 event 2 of 2: thaw'
[ "$failed" = 0 ] && echo "test.sh: the four samples ended as expected"
exit "$failed"
