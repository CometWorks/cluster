#!/usr/bin/env bash
# Validates the handovers of recorded runs against the Handover model: one PASS/FAIL line per run
# (a rig scenario's result folder, or a gateway.log / host.log of the live cluster) and a summary.
#
#   Models/Traces/check-run.sh RESULTS_DIR_OR_LOG... [--out DIR]
#
# Exit code 0 when every handover follows the model, 1 when one does not, 2 on a tooling error.
# The traces and TLC's logs go to --out (default: a new folder under ${TMPDIR:-/tmp}).
# Environment: MODELS_HEAP, MODELS_TLC_LOCK, MODELS_STATE_DIR as for validate.py.
set -uo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
out=""
inputs=()
while [ $# -gt 0 ]; do
    case "$1" in
        --out) out="$2"; shift ;;
        -h | --help) sed -n '2,9p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) inputs+=("$1") ;;
    esac
    shift
done
[ ${#inputs[@]} -gt 0 ] || { sed -n '2,9p' "$0" | sed 's/^# \{0,1\}//' >&2; exit 2; }
[ -n "$out" ] || out="$(mktemp -d "${TMPDIR:-/tmp}/handover-traces.XXXXXX")"
python3 "$here/logs2trace.py" "$out" "${inputs[@]}" || exit 2
python3 "$here/validate.py" "$out" --per-run
