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
#
# CLUSTER_MR_BED_HOSTS=3 adds a second remote namespace (remote2, 10.219.0.3, STATE_DIR/remote2-runs,
# `ssh mr-remote2`). The three then share a bridge in the main namespace, so each has one egress
# device towards both peers, as hosts on a LAN do. CLUSTER_MR_BED_REMOTE2_SUDO=none gives remote2
# no tc, as on a host without sudo.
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
hosts="${CLUSTER_MR_BED_HOSTS:-2}"
[[ $hosts == 2 || $hosts == 3 ]] || { echo "CLUSTER_MR_BED_HOSTS must be 2 or 3" >&2; exit 2; }
if [[ $hosts == 3 && -n "${CLUSTER_MR_TUNNEL:-}" ]]; then
    echo "CLUSTER_MR_TUNNEL supports two hosts only" >&2
    exit 2
fi
mkdir -p "$state/bin" "$state/remote-runs" "$state/remote-home" "$test_root"
ip link set lo up

# A remote namespace: own network, own mount table with its own run root (STATE_DIR/<name>-runs).
start_remote() {
    local name=$1
    mkdir -p "$state/$name-runs" "$state/$name-home"
    unshare --net --mount --fork -- bash -c \
        'mount --bind "$1" "$2" && ip link set lo up && echo ready > "$3" && exec sleep infinity' \
        _ "$state/$name-runs" "$test_root" "$state/$name.ready" </dev/null >/dev/null 2>&1 &
    for _ in $(seq 1 50); do [[ -s "$state/$name.ready" ]] && break; sleep 0.1; done
    rm -f "$state/$name.ready"
    pgrep -P "$!" sleep || pgrep -P "$!"
}
remote=$(start_remote remote)
remote2=""
[[ $hosts == 3 ]] && remote2=$(start_remote remote2)
# On exit nothing may outlive the bed: every process left in any of the network namespaces (a node or a
# cluster-hostd the scenario's teardown missed) is killed, then the namespaces go with them.
namespaces=" $(readlink /proc/self/ns/net) $(readlink "/proc/$remote/ns/net") "
[[ -n $remote2 ]] && namespaces+="$(readlink "/proc/$remote2/ns/net") "
sweep() {
    local pid ns
    disown -a 2>/dev/null
    for pid in /proc/[0-9]*; do
        pid=${pid#/proc/}
        [[ $pid == "$$" || $pid == "$PPID" ]] && continue  # this shell and its unshare, which return the exit code
        ns=$(readlink "/proc/$pid/ns/net" 2>/dev/null) || continue
        [[ $namespaces == *" $ns "* ]] && kill -9 "$pid" 2>/dev/null
    done
    return 0
}
# The holders (unshare, in this namespace) die in the sweep too.
trap 'sweep' EXIT

ip link add name mr0 type veth peer name mr1
ip link set mr1 netns "$remote"
nsenter -t "$remote" -n -- sh -c 'ip addr add 10.219.0.2/24 dev mr1 && ip link set mr1 up'
links="mr0"
if [[ $hosts == 3 ]]; then
    ip link add name mr2 type veth peer name mr3
    ip link set mr3 netns "$remote2"
    nsenter -t "$remote2" -n -- sh -c 'ip addr add 10.219.0.3/24 dev mr3 && ip link set mr3 up'
    ip link add name mrbr type bridge forward_delay 0
    ip link set mr0 master mrbr && ip link set mr2 master mrbr
    ip link set mr0 up && ip link set mr2 up
    ip addr add 10.219.0.1/24 dev mrbr && ip link set mrbr up
    links="mr0 mr2 mrbr"
else
    ip addr add 10.219.0.1/24 dev mr0 && ip link set mr0 up
fi
# SE-2199 MTU profiles: the link between the "hosts" at a VPN's MTU (both ends of every veth, the bridge).
case "${CLUSTER_MR_IMPAIR:-}" in mtu[0-9]*)
    mtu=${CLUSTER_MR_IMPAIR#mtu}
    for link in $links; do ip link set "$link" mtu "$mtu"; done
    nsenter -t "$remote" -n -- ip link set mr1 mtu "$mtu"
    [[ -n $remote2 ]] && nsenter -t "$remote2" -n -- ip link set mr3 mtu "$mtu" ;;
esac

# SE-2199 CLUSTER_MR_TUNNEL=wg: a WireGuard tunnel over the veth (MTU CLUSTER_MR_TUNNEL_MTU, 1420 by default), and
# the cluster uses the tunnel's addresses; netem stays on the veth, under the tunnel.
main_address=10.219.0.1 remote_address=10.219.0.2 network=10.219.0.0/24
if [[ "${CLUSTER_MR_TUNNEL:-}" == wg ]]; then
    py="${CLUSTER_MR_PYTHON:-python3}"
    read -r priv_a pub_a priv_b pub_b < <("$py" "$here/wgtunnel.py" keys)
    tmtu="${CLUSTER_MR_TUNNEL_MTU:-1420}"
    ip link add name wg0 type wireguard
    "$py" "$here/wgtunnel.py" conf wg0 "$priv_a" 51820 "$pub_b" 10.219.0.2:51820 10.220.0.2/32
    ip addr add 10.220.0.1/24 dev wg0 && ip link set dev wg0 mtu "$tmtu" up
    nsenter -t "$remote" -n -- sh -c "ip link add name wg0 type wireguard && \
        '$py' '$here/wgtunnel.py' conf wg0 '$priv_b' 51820 '$pub_a' 10.219.0.1:51820 10.220.0.1/32 && \
        ip addr add 10.220.0.2/24 dev wg0 && ip link set dev wg0 mtu '$tmtu' up"
    export CLUSTER_MR_UNDERLAY_MAIN=10.219.0.1 CLUSTER_MR_UNDERLAY_REMOTE=10.219.0.2
    main_address=10.220.0.1 remote_address=10.220.0.2 network=10.220.0.0/24
    # A region's players reach its relay on the relay host's public address, not through the cluster's VPN. The relay
    # binds the tunnel address, so the client UDP ports to it (27116 + port base) take the veth instead of wg0; the
    # remote namespace answers ARP for 10.220.0.2 on the veth, and its replies go back on the veth.
    sysctl -qw net.ipv4.conf.all.rp_filter=0 net.ipv4.conf.mr0.rp_filter=0 2>/dev/null || true
    ip route add 10.220.0.2/32 dev mr0 table 100
    ip rule add to 10.220.0.2 ipproto udp dport 27116-27199 table 100 priority 100
fi

# Internet through the uplink, in both namespaces; the cluster's own addresses never use it.
python3 "$here/uplink.py" relay 3128 "$state/uplink.sock" </dev/null >/dev/null 2>&1 &
nsenter -t "$remote" -n -- python3 "$here/uplink.py" relay 3128 "$state/uplink.sock" </dev/null >/dev/null 2>&1 &
if [[ -n $remote2 ]]; then
    nsenter -t "$remote2" -n -- python3 "$here/uplink.py" relay 3128 "$state/uplink.sock" </dev/null >/dev/null 2>&1 &
fi
export HTTPS_PROXY=http://127.0.0.1:3128 HTTP_PROXY=http://127.0.0.1:3128
export https_proxy=$HTTPS_PROXY http_proxy=$HTTP_PROXY
export NO_PROXY=localhost,127.0.0.1,10.219.0.1,10.219.0.2,10.219.0.3,10.220.0.1,10.220.0.2
export no_proxy=$NO_PROXY

cat > "$state/bin/ssh" <<EOF
#!/usr/bin/env bash
# ssh shim of the netns bed: target mr-remote runs in the remote namespace (pid $remote), mr-remote2 in remote2.
args=("\$@"); i=0
while (( i < \${#args[@]} )); do
    case "\${args[i]}" in
        -[bcDEeFIiJLlmOopQRSWw]) i=\$((i + 2)) ;;
        -*) i=\$((i + 1)) ;;
        *) break ;;
    esac
done
case "\${args[i]:-}" in
    mr-remote) exec nsenter -t $remote -n -m -- bash -c "cd ~ 2>/dev/null; \${args[*]:i+1}" ;;
    mr-remote2) exec nsenter -t ${remote2:-0} -n -m -- bash -c "cd ~ 2>/dev/null; \${args[*]:i+1}" ;;
esac
exec /usr/bin/ssh "\$@"
EOF
chmod +x "$state/bin/ssh"

export PATH="$state/bin:$PATH"
export CLUSTER_MR_MAIN_ADDRESS=$main_address CLUSTER_MR_MAIN_SUDO=ns
export CLUSTER_MR_REMOTE_HOST=us-remote CLUSTER_MR_REMOTE_ADDRESS=$remote_address CLUSTER_MR_REMOTE_SUDO="nsenter:$remote"
export CLUSTER_MR_REMOTE_SSH=mr-remote CLUSTER_MR_REMOTE_DIR="$state/remote-home" CLUSTER_MR_NETWORK=$network
export CLUSTER_MR_BED=netns
if [[ $hosts == 3 ]]; then
    export CLUSTER_MR_REMOTE2_HOST=us-remote2 CLUSTER_MR_REMOTE2_ADDRESS=10.219.0.3 CLUSTER_MR_REMOTE2_SSH=mr-remote2
    export CLUSTER_MR_REMOTE2_SUDO="${CLUSTER_MR_BED_REMOTE2_SUDO:-nsenter:$remote2}"
    export CLUSTER_MR_REMOTE2_DIR="$state/remote2-home" CLUSTER_MR_REMOTE2_MAGNETAR="${MAGNETAR_HOME:-$HOME/.config/Magnetar}"
else
    # Set empty, not unset: hostenv would load a real second remote host from host.env again.
    export CLUSTER_MR_REMOTE2_HOST=
fi
# One machine, one Magnetar install for both sides.
export CLUSTER_MR_REMOTE_MAGNETAR="${MAGNETAR_HOME:-$HOME/.config/Magnetar}"
"$@"
