#!/usr/bin/env bash
# Single-host stand-in for the two-host rig: runs a command (rig.py --inside) in a "main" network and
# mount namespace with a sibling "remote" namespace joined by a veth pair, both inside an
# unprivileged user namespace. Needs no sudo and leaves nothing behind: the namespaces, the veth
# and its netem die with the last process in them. Called by rig.py --bed netns; not by hand.
#
#   netns-bed.sh STATE_DIR TEST_ROOT -- COMMAND...
#
# The remote namespace sees STATE_DIR/remote-runs at TEST_ROOT, so the two "hosts" have separate run
# roots under the same path, as hosts file v2 requires. `ssh mr-remote CMD` (the ssh shim in
# STATE_DIR/bin, first on PATH) runs CMD in the remote namespace; any other ssh target goes to ssh.
set -euo pipefail
export PATH="$PATH:/usr/sbin:/sbin"  # ip and tc, on hosts where a plain login lacks them

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
if [[ "${MR_BED_STAGE:-}" != inner ]]; then
    # The uplink proxy stays in the host's network; the namespaces reach it through its socket.
    mkdir -p "$1"
    rm -f "$1/uplink.sock"
    python3 "$here/uplink.py" proxy "$1/uplink.sock" </dev/null >"$1/uplink.log" 2>&1 &
    proxy=$!
    trap 'kill "$proxy" 2>/dev/null || true' EXIT
    disown "$proxy"
    env MR_BED_STAGE=inner unshare --user --map-root-user --net --mount --fork -- bash "$0" "$@"
    exit $?
fi

state="$1" test_root="$2"
shift 3  # STATE_DIR TEST_ROOT --
mkdir -p "$state/bin" "$state/remote-runs" "$state/remote-home" "$test_root"
ip link set lo up

# The remote namespace: own network, own mount table with its own run root.
unshare --net --mount --fork -- bash -c \
    'mount --bind "$1" "$2" && ip link set lo up && echo ready > "$3" && exec sleep infinity' \
    _ "$state/remote-runs" "$test_root" "$state/remote.ready" </dev/null >/dev/null 2>&1 &
holder=$!
for _ in $(seq 1 50); do [[ -s "$state/remote.ready" ]] && break; sleep 0.1; done
remote=$(pgrep -P "$holder" sleep || pgrep -P "$holder")
rm -f "$state/remote.ready"
# On exit nothing may outlive the bed: every process left in either network namespace (a node or a
# cluster-hostd the scenario's teardown missed) is killed, then the namespaces go with them.
main_ns=$(readlink /proc/self/ns/net) remote_ns=$(readlink "/proc/$remote/ns/net")
sweep() {
    local pid ns
    disown -a 2>/dev/null
    for pid in /proc/[0-9]*; do
        pid=${pid#/proc/}
        [[ $pid == "$$" ]] && continue
        ns=$(readlink "/proc/$pid/ns/net" 2>/dev/null) || continue
        [[ $ns == "$main_ns" || $ns == "$remote_ns" ]] && kill -9 "$pid" 2>/dev/null
    done
    return 0
}
trap 'sweep; kill "$holder" 2>/dev/null || true' EXIT

ip link add name mr0 type veth peer name mr1
ip link set mr1 netns "$remote"
ip addr add 10.219.0.1/24 dev mr0 && ip link set mr0 up
nsenter -t "$remote" -n -- sh -c 'ip addr add 10.219.0.2/24 dev mr1 && ip link set mr1 up'
# SE-2199 MTU profiles: the link between the "hosts" at a VPN's MTU (both ends of the veth).
case "${CLUSTER_MR_IMPAIR:-}" in mtu[0-9]*)
    mtu=${CLUSTER_MR_IMPAIR#mtu}
    ip link set mr0 mtu "$mtu" && nsenter -t "$remote" -n -- ip link set mr1 mtu "$mtu" ;;
esac

# Internet through the uplink, in both namespaces; the cluster's own addresses never use it.
python3 "$here/uplink.py" relay 3128 "$state/uplink.sock" </dev/null >/dev/null 2>&1 &
nsenter -t "$remote" -n -- python3 "$here/uplink.py" relay 3128 "$state/uplink.sock" </dev/null >/dev/null 2>&1 &
export HTTPS_PROXY=http://127.0.0.1:3128 HTTP_PROXY=http://127.0.0.1:3128
export https_proxy=$HTTPS_PROXY http_proxy=$HTTP_PROXY
export NO_PROXY=localhost,127.0.0.1,10.219.0.1,10.219.0.2 no_proxy=localhost,127.0.0.1,10.219.0.1,10.219.0.2

cat > "$state/bin/ssh" <<EOF
#!/usr/bin/env bash
# ssh shim of the netns bed: target mr-remote runs in the remote namespace (pid $remote).
args=("\$@"); i=0
while (( i < \${#args[@]} )); do
    case "\${args[i]}" in
        -[bcDEeFIiJLlmOopQRSWw]) i=\$((i + 2)) ;;
        -*) i=\$((i + 1)) ;;
        *) break ;;
    esac
done
if [[ "\${args[i]:-}" == mr-remote ]]; then
    exec nsenter -t $remote -n -m -- bash -c "cd ~ 2>/dev/null; \${args[*]:i+1}"
fi
exec /usr/bin/ssh "\$@"
EOF
chmod +x "$state/bin/ssh"

export PATH="$state/bin:$PATH"
export CLUSTER_MR_MAIN_ADDRESS=10.219.0.1 CLUSTER_MR_MAIN_SUDO=ns
export CLUSTER_MR_REMOTE_HOST=us-remote CLUSTER_MR_REMOTE_ADDRESS=10.219.0.2 CLUSTER_MR_REMOTE_SUDO="nsenter:$remote"
export CLUSTER_MR_REMOTE_SSH=mr-remote CLUSTER_MR_REMOTE_DIR="$state/remote-home" CLUSTER_MR_NETWORK=10.219.0.0/24
export CLUSTER_MR_BED=netns
# One machine, one Magnetar install for both sides.
export CLUSTER_MR_REMOTE_MAGNETAR="${MAGNETAR_HOME:-$HOME/.config/Magnetar}"
"$@"
