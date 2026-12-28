#!/usr/bin/env bash
# Fetches what Quasar puts beside the cluster package on a deployment, for live_plugins_scenario.py. Only reads there.
#
#   live_dependencies.sh SSH_TARGET QUASAR_DIR OUT
#
# The package holds neither Magnetar nor the server plugins. Quasar adds them when it prepares a deployment, with the
# Magnetar release that it has installed at that time. OUT gets that Magnetar, the plugin set and Direct Transport of
# the newest installation, and running-magnetar: the version in the newest node log, which is what runs now.
set -euo pipefail
target=${1:?ssh target} quasar=${2:?Quasar folder} out=${3:?output folder}
mkdir "$out"
ssh -n "$target" "set -e; cd '$quasar/LocalHost/state/conversions'
    newest=\$(ls -t installations | grep -E '^[0-9a-f]{64}\$' | head -1)
    tar -cf - -C \"\$PWD/installations/\$newest/Dependencies/payload\" CommonPlugins DirectTransport -C \"\$(cd ../../../ManagedRuntime/Tools && pwd)\" Magnetar" |
    tar -xf - -C "$out"
ssh -n "$target" "cd '$quasar/LocalHost/state/conversions'
    log=\$(ls -t */runtime/nodes/*/data/SpaceEngineersDedicated_*.log | head -1)
    grep -aoE -m1 'startup: Magnetar=[0-9.]+' \"\$log\" | cut -d= -f2" >"$out/running-magnetar"
[ -s "$out/running-magnetar" ] || { echo "the newest node log names no Magnetar version" >&2; exit 1; }
echo "running $(cat "$out/running-magnetar"), the next deployment takes $(grep -oE '"releaseTagName":"[^"]*' "$out/Magnetar/.quasar-magnetar-release.json" | cut -d'"' -f4)"
