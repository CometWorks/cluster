#!/usr/bin/env bash
# The historical logs contain three sequences the current handover rules forbid.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
# A rejected trace with no node logs takes hours to rule out at a failure budget of two.
export MODELS_MAX_FAILURES=0
out="$(mktemp -d "${TMPDIR:-/tmp}/handover-traces-test.XXXXXX")"

# Change just the disputed event in each copy to exercise the allowed cleanup path too.
cp -R "$here/samples/drift" "$out/thawed"
cp -R "$here/samples/late-thaw" "$out/released"
sed -i 's/state=source-thaw-not-found/state=source-thawed/' "$out/thawed/gateway.log"
sed -i 's/phase=thaw/phase=release/' "$out/released/node-2.log"

status=0
"$here/check-run.sh" "$here/samples" "$out/thawed" "$out/released" --out "$out" | tee "$out/summary.txt" || status=$?
[ "$status" = 1 ] || { echo "test.sh: expected rejected samples, got exit code $status" >&2; exit 1; }
failed=0
expect() { grep -qE "$1" "$out/summary.txt" || { echo "test.sh: missing: $1" >&2; failed=1; }; }
expect '^PASS .*/thawed +2 handovers follow the model, 0 do not'
expect '^PASS .*/released +2 handovers follow the model, 0 do not'
expect '^FAIL .*samples/drift +1 handovers follow the model, 1 do not'
expect '^FAIL .*samples/rejected +0 handovers follow the model, 1 do not'
expect '^FAIL .*samples/late-thaw +1 handovers follow the model, 1 do not'
expect 'REJECTED shape .*Gateway event 2 of 3: source-thaw-not-found'
expect 'REJECTED shape .*Gateway event 5 of 7: released'
expect 'REJECTED shape .*Gateway event 6 of 6: restart-recover; n2 event 2 of 2: thaw'
[ "$failed" = 0 ] && echo "test.sh: all five samples ended as expected"
exit "$failed"
