namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2661: at a cold start with two World Authority slots, both start as the standby. Only the slot that wrote the
    /// newest World Authority generation is promoted, because each slot keeps its own voxel journal and global saves.
    /// The other waits for it, and takes over only once <see cref="GatewayRegistry.NewestWorldAuthorityWait"/> has
    /// passed without it. Red before SE-2661: the first slot to ask was promoted, so on the nas rehearsal the stale slot
    /// served and the Registry dropped 263 voxel journal entries. During a swap the newest slot, the old World Authority
    /// restarting, never takes the place of the standby the swap promotes.
    /// </summary>
    private static void TestStandbyNewestSlot()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("wa-standby-newest-slot: " + what);
        }
        const string revision = "config";
        ManagedSlot Wa(string node, int port) =>
            new(node, "host-1", node, "127.0.0.1:" + port, NodeRole.WA);
        ManagedDeployment deployment = new(
            revision,
            Guid.NewGuid(),
            [
                new("r1", "host-1", "r1", "127.0.0.1:28560", NodeRole.Regular),
                Wa("wa-1", 28561),
                Wa("wa-2", 28562),
            ]
        );
        string root = Path.Combine(Path.GetTempPath(), "cluster-standby-newest-" + Guid.NewGuid());
        try
        {
            using var fleet = new RollFleet(root, deployment);
            NodeJoinRequest Asks(string node) =>
                Join(
                    node,
                    deployment.Slots.Single(slot => slot.Node == node).Endpoint,
                    Guid.NewGuid()
                ) with
                {
                    Role = NodeRole.WA,
                    ClusterConfigHash = revision,
                };
            void Serve(NodeJoinRequest wa)
            {
                fleet.Revisions[wa.Node] = revision;
                fleet.Registry.RegisterNode(wa);
            }
            void StopWorldAuthority()
            {
                NodeRegistration wa = fleet.Live(fleet.Registry.WorldAuthority().Node!);
                fleet.Registry.CloseNode(wa.Node, wa.Epoch);
                fleet.Registry.MarkEmpty(wa.Node, wa.Epoch);
            }

            fleet.Register("r1", revision);
            Serve(Asks("wa-1"));
            fleet.Tick(2);
            StopWorldAuthority(); // the keep-world stop: wa-1 wrote the newest generation and its Final
            fleet.Restart(); // the cold start

            NodeJoinRequest stale = Asks("wa-2");
            Check(
                !fleet.Registry.StandbyPoll(stale),
                "the slot without the newest generation is not promoted at a cold start"
            );
            fleet.Tick(3);
            Check(
                !fleet.Registry.StandbyPoll(stale),
                "and keeps waiting while the newest slot starts"
            );
            NodeJoinRequest newest = Asks("wa-1");
            Check(
                fleet.Registry.StandbyPoll(newest),
                "the newest slot takes the waiting standby's place and is promoted"
            );
            Check(
                Throws<RegistryBusyException>(() => fleet.Registry.StandbyPoll(stale)),
                "the other slot waits behind it"
            );
            Serve(newest);
            Check(
                fleet.Registry.WorldAuthority().Node == "wa-1",
                "the newest slot serves: " + fleet.Registry.WorldAuthority().Node
            );
            fleet.Tick(6); // the old standby process stops asking
            NodeJoinRequest parked = Asks("wa-2");
            Check(!fleet.Registry.StandbyPoll(parked), "the other slot parks as the standby");

            // A swap onto the parked standby. The old World Authority is the newest slot, and its slot restarts to park
            // as the standby again. If its new process asks before the swap promotes the standby, it must not take the
            // standby's place: PromoteStandby would refuse and the swap would fail into recovery.
            fleet.Registry.HoldStandby(true);
            StopWorldAuthority(); // its Final is registered
            Check(
                Throws<RegistryBusyException>(() => fleet.Registry.StandbyPoll(Asks("wa-1"))),
                "during a swap the restarted newest slot waits behind the standby the swap promotes"
            );
            fleet.Registry.PromoteStandby(parked.Node, parked.Instance);
            fleet.Registry.HoldStandby(false);
            Check(fleet.Registry.StandbyPoll(parked), "the swap promotes the parked standby");
            Serve(parked);
            Check(
                fleet.Registry.WorldAuthority().Node == "wa-2",
                "the standby serves after the swap: " + fleet.Registry.WorldAuthority().Node
            );

            // The newest slot, wa-2 since the swap, never comes back: the other one takes over after the wait.
            fleet.Tick(2);
            StopWorldAuthority();
            fleet.Restart();
            NodeJoinRequest fallback = Asks("wa-1");
            bool promoted = false;
            int waited = 0;
            for (; waited <= GatewayRegistry.NewestWorldAuthorityWait.TotalSeconds + 5; waited++)
            {
                if (promoted = fleet.Registry.StandbyPoll(fallback))
                    break;
                fleet.Tick(1);
            }
            Check(
                promoted && waited >= GatewayRegistry.NewestWorldAuthorityWait.TotalSeconds,
                $"the other slot takes over once the newest one has not asked for the wait (after {waited} s)"
            );
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }
}
