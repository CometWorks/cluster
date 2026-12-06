#!/usr/bin/env bash
# Checks the trace tooling against three small logs with a known verdict (README.md, "Samples"):
# a run the model accepts, one it rejects, and one it can only follow through an unsafe state.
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
expect 'UNSAFE shape '
[ "$failed" = 0 ] && echo "test.sh: the three samples ended as expected"
exit "$failed"
