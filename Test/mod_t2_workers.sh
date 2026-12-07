#!/usr/bin/env bash
# Start N generic T2 workers on this host, each in its own test slot and run root, under the
# workspace RAM guard, and wait for them. Workers on one RESULTS folder share its queue through
# claims, so a host's parallelism is just N; give each host its own shares with --shard.
#
#   mod_t2_workers.sh N CORPUS RESULTS -- --queue ../Docs/ModCorpus/t2-queue.tsv --shard 0,1/3
#
# Environment: CLUSTER_PACKAGE (unpacked cluster release, default ../Build/dist/cluster-*),
# MAGNETAR_GITHUB_CACHE (plugin cache of the workers, default ~/.cache/mod-t2/GitHub),
# MAGNETAR_HOME when the host's default Magnetar is not the one to test, SE_RAM_FLOOR_GIB (16)
# and MOD_T2_MIN_FREE_DISK_GB (50), the floors checked before every mod. Logs go to
# RESULTS/worker-<slot>.log; a worker that stops on a floor or a hub problem says why there.
set -euo pipefail
n=$1 corpus=$(realpath "$2") results=$(realpath -m "$3")
shift 3
[ "${1:-}" = "--" ] && shift
test_dir=$(cd "$(dirname "$0")" && pwd)
tools=${PARALLEL_TEST_WORK:-$HOME/ws/se/testing/parallel-test-work}
package=${CLUSTER_PACKAGE:-$(ls -d "$test_dir"/../Build/dist/cluster-* | sort -V | tail -1)}
export CLUSTER_PACKAGE=$package CLUSTER_TEST_PACKAGE=$package
export SE_RAM_FLOOR_GIB=${SE_RAM_FLOOR_GIB:-16}
export MOD_T2_MIN_FREE_DISK_GB=${MOD_T2_MIN_FREE_DISK_GB:-50}
export CLUSTER_TEST_MIN_FREE_GB=$MOD_T2_MIN_FREE_DISK_GB
export MOD_T2_RAM_GUARD="$tools/ram-guard.sh"
export QUASAR_OPEN_BROWSER_ON_START=false
export PATH=$HOME/.local/bin:$PATH
# A plugin cache of their own: the host's shared one is also used by tests pinned to other hub
# commits, and every start whose pin differs rebuilds the plugin in place, under running servers
# (SE-1846: linux-compat lost its native libraries mid-start). Seeded from the shared one once.
export MAGNETAR_GITHUB_CACHE=${MAGNETAR_GITHUB_CACHE:-$HOME/.cache/mod-t2/GitHub}
shared=$HOME/.cache/Magnetar/Legacy/GitHub
if [ ! -d "$MAGNETAR_GITHUB_CACHE" ] && [ -d "$shared" ]; then
    mkdir -p "$(dirname "$MAGNETAR_GITHUB_CACHE")"
    cp -a "$shared" "$MAGNETAR_GITHUB_CACHE"
fi
mkdir -p "$results"
name=$(basename "$results")
# MOD_T2_FIRST numbers the workers from there, to add workers next to running ones.
first=${MOD_T2_FIRST:-1}
last=$((first + n - 1))
for i in $(seq "$first" "$last"); do
    slot=$("$tools/slot.sh" claim "t2-$name-w$i")
    (
        export CLUSTER_TEST_ROOT=$HOME/.se-test/t2-$name-w$i
        # One process per worker name: a second launcher would get the same slot and run root.
        exec 9>"$CLUSTER_TEST_ROOT.lock"
        flock -n 9 || { echo "worker $i is already running"; exit 0; }
        export CLUSTER_TEST_RESULTS=$results
        export CLUSTER_TEST_PORT_BASE=$((3000 + 10 * slot))
        cd "$test_dir"
        status=0
        "$tools/run-test.sh" se1 14 -- uv run python mod_t2_pilot.py "$corpus" "$results" \
            --catalog ../Docs/ModCorpus/verdicts.tsv "$@" || status=$?
        # The run roots keep only the GitHub links the plugin cache records its assets through.
        "$tools/slot.sh" release "$slot" >/dev/null
        echo "worker $i (slot $slot) exited $status at $(date -u +%FT%TZ)"
        exit $status
    ) >"$results/worker-$slot.log" 2>&1 </dev/null &
    # One server start at a time passes the RAM guard; the first worker also makes the baseline.
    [ "$i" -lt "$last" ] && sleep "${MOD_T2_STAGGER:-90}"
done
wait
