#!/usr/bin/env bash
# SE-2611: the nightly offline handover round-trip sweep over the newest live backup.
#
#   fetch_backup.py   the current save of every live partition, copied read only from the backup host
#   round_trip_sweep.py   a one-node test cluster of CLUSTER_PACKAGE dry-run imports each save through the handover gate
#
# Results: $SWEEP_ROOT/<UTC stamp>/ (summary.md, summary.json, results.jsonl, diffs/), and $SWEEP_ROOT/latest -> it.
# The saves and the test cluster's run root are deleted afterwards; the last $SWEEP_KEEP result folders stay.
# Exit code: 0 PASS or only known shapes, 1 a new shape or errors, 2 the rig failed, 3 not enough free RAM, 4 skipped: the host stayed busy.
# One run takes ~15 min on nas (cluster ready ~3 min, 2235 saves ~11 min) and up to 28 GiB of RAM.
#
# It stays out of the way of other cluster tests: it waits (up to SWEEP_WAIT_MINUTES, then exits 4) while a cluster
# Test bench or the multi-region rig runs here, seen by its rig.py or by a listener on their ports (port bases 0 to 100:
# 28416-28532, 29416-29532), and its own port base, 3000, keeps it clear of those ranges.
#
# The host needs a read-only rsync login to the backup host (fetch_backup.py runs nothing but rsync there) and a
# CLUSTER_PACKAGE that has POST /cluster/round-trip. A crontab line, after the cluster's hourly backup:
#   15 3 * * * CLUSTER_PACKAGE=$HOME/round-trip-sweep/pkg MAGNETAR_HOME=$HOME/round-trip-sweep/magnetar \
#              SWEEP_BACKUP_HOST=polaris-backups SWEEP_BACKUP_ROOT= \
#              $HOME/round-trip-sweep/cluster/Tools/round-trip-sweep/nightly.sh >> $HOME/round-trip-sweep/nightly.log 2>&1
#
# Env (all optional):
#   SWEEP_ROOT         where results go                        (default ~/round-trip-sweep)
#   SWEEP_BACKUP_HOST  ssh destination holding the backups     (default cluster@polaris)
#   SWEEP_BACKUP_ROOT  the Quasar folder there; empty for an rrsync jail rooted at it (default quasar-1191)
#   SWEEP_WAIT_MINUTES how long to wait for other cluster tests to finish (default 180)
#   SWEEP_KNOWN        open tickets' residual fields; only other shapes fail the run (default known-shapes.txt here)
#   SWEEP_PLUGIN_OVERLAY  plugin folders (by id) that replace the live node's, e.g. the Octahedron build a deploy brings
#   SWEEP_WORKSHOP     where the live node's world mods are mirrored between runs (default $SWEEP_ROOT/mods)
#   SWEEP_RAM_FLOOR_GIB  free RAM to keep; the sweep needs 28 GiB more (27.6 GiB peak on nas, 2026-12-11)   (default 16)
#   SWEEP_KEEP         result folders to keep                  (default 14)
#   CLUSTER_PACKAGE, CLUSTER_TEST_PORT_BASE (default 3000), MAGNETAR_HOME: as for the scenario bench (Test/host.env)
set -euo pipefail

REPO="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
SWEEP_ROOT="${SWEEP_ROOT:-$HOME/round-trip-sweep}"
SWEEP_KEEP="${SWEEP_KEEP:-14}"
SWEEP_RAM_FLOOR_GIB="${SWEEP_RAM_FLOOR_GIB:-16}"
SWEEP_WORKSHOP="${SWEEP_WORKSHOP:-$SWEEP_ROOT/mods}"
export CLUSTER_TEST_PORT_BASE="${CLUSTER_TEST_PORT_BASE:-3000}"
export CLUSTER_TEST_ROOT="${CLUSTER_TEST_ROOT:-$SWEEP_ROOT/run}"

stamp="$(date -u +%Y%m%dT%H%MZ)"
out="$SWEEP_ROOT/$stamp"
work="$SWEEP_ROOT/work"
mkdir -p "$SWEEP_ROOT"
exec 9>"$SWEEP_ROOT/.lock"
flock -n 9 || { echo "another sweep is running" >&2; exit 2; }

busy() {
    pgrep -f 'multiregion/rig\.py|Test/run_suite\.py|netns-bed' >/dev/null && return 0
    ss -Hlntu | awk '{n = split($5, a, ":"); p = a[n] + 0; if ((p >= 28416 && p <= 28532) || (p >= 29416 && p <= 29532)) found = 1}
                     END {exit !found}'
}
waited=0
while busy; do
    if (( waited >= ${SWEEP_WAIT_MINUTES:-180} )); then
        echo "$(date -u +%FT%TZ) skipped: another cluster test kept running for ${waited} min" >&2
        exit 4
    fi
    sleep 300
    waited=$((waited + 5))
done

available_gib=$(( $(awk '/MemAvailable/ {print $2}' /proc/meminfo) / 1048576 ))
if (( available_gib < SWEEP_RAM_FLOOR_GIB + 28 )); then
    echo "only ${available_gib} GiB available, the sweep needs $((SWEEP_RAM_FLOOR_GIB + 28))" >&2
    exit 3
fi

python3 "$REPO/Tools/round-trip-sweep/fetch_backup.py" --host "${SWEEP_BACKUP_HOST:-cluster@polaris}" \
    --root "${SWEEP_BACKUP_ROOT-quasar-1191}" --plugins --mods "$SWEEP_WORKSHOP" "$work"
# The node runs the live node's plugins on top of the package's, with the overlay's in place of the same ids.
for plugin in ${SWEEP_PLUGIN_OVERLAY:+"$SWEEP_PLUGIN_OVERLAY"/*/}; do
    rm -rf "$work/plugins/$(basename "$plugin")"
    cp -a "${plugin%/}" "$work/plugins/"
    echo "plugin overlay: $(basename "$plugin")"
done
CLUSTER_EXTRA_PLUGINS="$(for plugin in "$work"/plugins/*/; do printf 'node:%s,' "${plugin%/}"; done)"
export CLUSTER_EXTRA_PLUGINS
mkdir -p "$out"
cp "$work/backup.json" "$work/partitions.tsv" "$work/cluster-config.json" "$out/"
status=0
uv run --project "$REPO/Test" python "$REPO/Test/round_trip_sweep.py" --saves "$work/saves" \
    --world-config "$work/Sandbox_config.sbc" --cluster-config "$work/cluster-config.json" \
    --world-state "$work/world-state.xml" --known "${SWEEP_KNOWN:-$REPO/Tools/round-trip-sweep/known-shapes.txt}" \
    --workshop "$SWEEP_WORKSHOP" --out "$out" \
    --label "$(python3 -c 'import json,sys; b=json.load(open(sys.argv[1])); print(b["createdAt"][:16] + "Z backup " + b["snapshotId"][:8])' "$work/backup.json")" \
    || status=$?
rm -rf "$work" "$CLUSTER_TEST_ROOT/round-trip-sweep" "$CLUSTER_TEST_ROOT/round-trip-sweep-world" "$CLUSTER_TEST_ROOT/round-trip-sweep-plugins"
ln -sfn "$stamp" "$SWEEP_ROOT/latest"
ls -1d "$SWEEP_ROOT"/2*Z 2>/dev/null | head -n -"$SWEEP_KEEP" | xargs -r rm -rf
exit "$status"
