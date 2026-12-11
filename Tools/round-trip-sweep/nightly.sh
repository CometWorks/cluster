#!/usr/bin/env bash
# SE-2611: the nightly offline handover round-trip sweep over the newest live backup.
#
#   fetch_backup.py   the current save of every live partition, copied read only from the backup host
#   round_trip_sweep.py   a one-node test cluster of CLUSTER_PACKAGE dry-run imports each save through the handover gate
#
# Results: $SWEEP_ROOT/<UTC stamp>/ (summary.md, summary.json, results.jsonl, diffs/), and $SWEEP_ROOT/latest -> it.
# The saves and the test cluster's run root are deleted afterwards; the last $SWEEP_KEEP result folders stay.
# Exit code: 0 PASS, 1 residuals or errors, 2 the rig failed, 3 not enough free RAM.
# One run takes ~15 min on nas (cluster ready ~3 min, 2235 saves ~11 min) and up to 28 GiB of RAM.
#
# The host needs a read-only ssh login to SWEEP_BACKUP_HOST and a CLUSTER_PACKAGE that has POST /cluster/round-trip.
# A crontab line, after the cluster's hourly backup:
#   15 3 * * * CLUSTER_PACKAGE=$HOME/round-trip-sweep/pkg MAGNETAR_HOME=$HOME/round-trip-sweep/magnetar \
#              $HOME/round-trip-sweep/cluster/Tools/round-trip-sweep/nightly.sh >> $HOME/round-trip-sweep/nightly.log 2>&1
#
# Env (all optional):
#   SWEEP_ROOT         where results go                        (default ~/round-trip-sweep)
#   SWEEP_BACKUP_HOST  ssh target holding the backups          (default cluster@polaris)
#   SWEEP_RUNTIME      the live cluster's runtime folder on it, for the node plugins (default the Octahedron cluster's)
#   SWEEP_WORKSHOP     Workshop content/244850 with the world's mods (default the Steam library's)
#   SWEEP_RAM_FLOOR_GIB  free RAM to keep; the sweep needs 28 GiB more (27.6 GiB peak on nas, 2026-12-11)   (default 16)
#   SWEEP_KEEP         result folders to keep                  (default 14)
#   CLUSTER_PACKAGE, CLUSTER_TEST_PORT_BASE (default 3000), MAGNETAR_HOME: as for the scenario bench (Test/host.env)
set -euo pipefail

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
SWEEP_ROOT="${SWEEP_ROOT:-$HOME/round-trip-sweep}"
SWEEP_KEEP="${SWEEP_KEEP:-14}"
SWEEP_RAM_FLOOR_GIB="${SWEEP_RAM_FLOOR_GIB:-16}"
SWEEP_WORKSHOP="${SWEEP_WORKSHOP:-$HOME/.steam/steam/steamapps/workshop/content/244850}"
export CLUSTER_TEST_PORT_BASE="${CLUSTER_TEST_PORT_BASE:-3000}"
export CLUSTER_TEST_ROOT="${CLUSTER_TEST_ROOT:-$SWEEP_ROOT/run}"

stamp="$(date -u +%Y%m%dT%H%MZ)"
out="$SWEEP_ROOT/$stamp"
work="$SWEEP_ROOT/work"
mkdir -p "$SWEEP_ROOT"
exec 9>"$SWEEP_ROOT/.lock"
flock -n 9 || { echo "another sweep is running" >&2; exit 2; }

available_gib=$(( $(awk '/MemAvailable/ {print $2}' /proc/meminfo) / 1048576 ))
if (( available_gib < SWEEP_RAM_FLOOR_GIB + 28 )); then
    echo "only ${available_gib} GiB available, the sweep needs $((SWEEP_RAM_FLOOR_GIB + 28))" >&2
    exit 3
fi

python3 "$REPO/Tools/round-trip-sweep/fetch_backup.py" --host "${SWEEP_BACKUP_HOST:-cluster@polaris}" \
    --runtime "${SWEEP_RUNTIME:-quasar-1191/LocalHost/state/conversions/3cf1761efcf34dc47a64315af50a2c65/runtime}" "$work"
# The node runs the live node's plugins on top of the package's.
CLUSTER_EXTRA_PLUGINS="$(for plugin in "$work"/plugins/*/; do printf 'node:%s,' "${plugin%/}"; done)"
export CLUSTER_EXTRA_PLUGINS
mkdir -p "$out"
cp "$work/backup.json" "$work/partitions.tsv" "$work/cluster-config.json" "$out/"
status=0
uv run --project "$REPO/Test" python "$REPO/Test/round_trip_sweep.py" --saves "$work/saves" \
    --world-config "$work/Sandbox_config.sbc" --cluster-config "$work/cluster-config.json" \
    --world-state "$work/world-state.xml" --workshop "$SWEEP_WORKSHOP" --out "$out" \
    --label "$(python3 -c 'import json,sys; b=json.load(open(sys.argv[1])); print(b["createdAt"][:16] + "Z backup " + b["snapshotId"][:8])' "$work/backup.json")" \
    || status=$?
rm -rf "$work" "$CLUSTER_TEST_ROOT/round-trip-sweep" "$CLUSTER_TEST_ROOT/round-trip-sweep-world" "$CLUSTER_TEST_ROOT/round-trip-sweep-plugins"
ln -sfn "$stamp" "$SWEEP_ROOT/latest"
ls -1d "$SWEEP_ROOT"/2*Z 2>/dev/null | head -n -"$SWEEP_KEEP" | xargs -r rm -rf
exit "$status"
