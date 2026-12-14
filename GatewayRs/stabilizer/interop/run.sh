#!/usr/bin/env bash
# The plugin's C# client engine against this crate's server engine (SE-2677): wire compatibility
# and the round trip over an impaired loopback link, with and without the client plugin, and
# against a server with the stabilizer off.
#
#   GatewayRs/stabilizer/interop/run.sh [plugin checkout]
#
# The plugin checkout (viktor-ferenczi/se-network-stabilizer) defaults to the workspace's
# se1/plugins/se-network-stabilizer next to se1/cluster. Needs cargo and the .NET 10 SDK.
# Uses loopback UDP ports 40200-40202.
set -u -o pipefail

here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
src=${1:-$(cd "$root/../../plugins/se-network-stabilizer" 2>/dev/null && pwd)}
[ -f "$src/Shared/Stabilizer/StabilizerEngine.cs" ] || { echo "no plugin checkout at '$src'"; exit 2; }
echo "plugin: $src ($(git -C "$src" log -1 --format='%h %s' 2>/dev/null))"

(cd "$root" && cargo build --release --locked -q -p stabilizer --example echo_server) || exit 1
DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 dotnet build "$here/PluginClient.csproj" -c Release \
    -o "$root/target/stabilizer-interop" -p:NetworkStabilizerSrc="$src" -nologo -v q >"$root/target/stabilizer-interop.log" 2>&1 \
    || { cat "$root/target/stabilizer-interop.log"; exit 1; }
SERVER="$root/target/release/examples/echo_server"
CLIENT="dotnet $root/target/stabilizer-interop/PluginClient.dll"

failed=0
check() { if eval "$2"; then echo "PASS: $1"; else echo "FAIL: $1"; failed=$((failed + 1)); fi; }

# name port seconds server-mode plugin loss dup base jitter
run() {
    "$SERVER" "127.0.0.1:$2" "$(( $3 + 3 ))" $4 >"$root/target/stabilizer-interop/$1.server" &
    sleep 0.3
    out=$($CLIENT "127.0.0.1:$2" "$3" "$5" "$6" "$7" "$8" "$9")
    wait
    echo "== $1"; echo "$out"; cat "$root/target/stabilizer-interop/$1.server"
}
delivered() { sed -n 's/.*round trip delivered \([0-9.]*\).*/\1/p' <<<"$1"; }

run lossy 40200 12 on on 0.1 0.05 15 8;  lossy=$out
run plain 40201 12 on off 0.1 0.05 15 8; plain=$out
run off 40202 4 off on 0 0 5 0;          off=$out

check "the plugin's client and the Rust server agree on a link that numbers reliable packets" 'grep -q "confirmed True, reliable numbered True" <<<"$lossy"'
check "stabilized round trip at 10% loss each way: >= 95% delivered, in order, once" \
    '[ "$(echo "$(delivered "$lossy") >= 0.95" | bc)" = 1 ] && grep -q "dup 0 ooo 0" <<<"$lossy"'
check "lost packets are rebuilt on both ends" 'grep -Eq "client stats: rebuilt [1-9]" <<<"$lossy" && grep -Eq "server: .*rebuilt [1-9]" "$root/target/stabilizer-interop/lossy.server"'
check "reliable packets once each and in order, stabilized" 'grep -q "reliable intact True" <<<"$lossy"'
check "a client without the plugin: plain round trip with the link's loss, no stabilizer packets" \
    '[ "$(echo "$(delivered "$plain") < 0.9" | bc)" = 1 ] && grep -q "without the plugin 0" <<<"$plain" && grep -q "server: no link" "$root/target/stabilizer-interop/plain.server"'
check "a server with the stabilizer off: no link, plain and complete" \
    'grep -q "confirmed False" <<<"$off" && [ "$(delivered "$off")" = 1.000 ] && grep -q "reliable intact True" <<<"$off"'

[ "$failed" = 0 ] && echo "ALL PASSED" || { echo "$failed FAILED"; exit 1; }
