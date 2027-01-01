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

    /// <summary>
    /// SE-3067: each World Authority slot has its own voxel journal and mod Storage. The slot that takes the role over
    /// is told whose data to copy, and is the data slot only once it confirmed the copy, so a crash before that makes
    /// the next one copy from the old slot again. Red before SE-3067: a swap promoted a slot with a stale journal and
    /// nothing told it. A swap onto a standby that cannot copy is refused.
    /// </summary>
    private static void TestWorldAuthorityData()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("wa-data: " + what);
        }
        const string revision = "config";
        ManagedSlot Wa(string node, int port) =>
            new(node, "host-1", node, "127.0.0.1:" + port, NodeRole.WA);
        ManagedDeployment deployment = new(
            revision,
            Guid.NewGuid(),
            [
                new("r1", "host-1", "r1", "127.0.0.1:28570", NodeRole.Regular),
                Wa("wa-1", 28571),
                Wa("wa-2", 28572),
            ]
        );
        string root = Path.Combine(Path.GetTempPath(), "cluster-wa-data-" + Guid.NewGuid());
        try
        {
            using var fleet = new RollFleet(root, deployment);
            NodeJoinRequest Asks(string node, string? data, string host = "host-1") =>
                Join(
                    node,
                    deployment.Slots.Single(slot => slot.Node == node).Endpoint,
                    Guid.NewGuid()
                ) with
                {
                    Role = NodeRole.WA,
                    ClusterConfigHash = revision,
                    Host = host,
                    DataRoot = data,
                };
            NodeRegistration Serve(NodeJoinRequest wa)
            {
                fleet.Revisions[wa.Node] = revision;
                return fleet.Registry.RegisterNode(wa);
            }
            void StopWorldAuthority()
            {
                NodeRegistration wa = fleet.Live(fleet.Registry.WorldAuthority().Node!);
                fleet.Registry.CloseNode(wa.Node, wa.Epoch);
                fleet.Registry.MarkEmpty(wa.Node, wa.Epoch);
            }
            WorldAuthorityDataSource? Source(NodeRegistration wa) =>
                fleet.Registry.WorldAuthorityDataSource(wa);
            string? Refusal(NodeJoinRequest standby)
            {
                Check(!fleet.Registry.StandbyPoll(standby), standby.Node + " parks");
                string? refusal = fleet.Registry.StandbyDataRefusal(fleet.Registry.Standby()!);
                fleet.Tick(6); // it stops asking
                return refusal;
            }

            fleet.Register("r1", revision);
            NodeRegistration first = Serve(Asks("wa-1", "/data/1"));
            Check(Source(first) is null, "the first World Authority has its own data");
            Check(
                Refusal(Asks("wa-2", null)) != null,
                "a standby of a build that cannot copy is refused"
            );
            Check(
                Refusal(Asks("wa-2", "/data/2")) is null,
                "a standby that can copy is not refused"
            );
            Check(
                Refusal(Asks("wa-2", "/data/2", "machine")) is null,
                "the slot's host counts, not the machine name a process reports"
            );
            Check(
                fleet.Registry.StandbyDataRefusal(
                    new("wa-2", Guid.NewGuid(), "", null, default, null, "host-2", "/data/2")
                ) != null,
                "a standby on another host is refused"
            );

            StopWorldAuthority();
            NodeRegistration second = Serve(Asks("wa-2", "/data/2"));
            Check(
                Source(second) == new WorldAuthorityDataSource("wa-1", "/data/1"),
                "the promoted slot copies from the old one: " + Source(second)
            );
            fleet.Restart(); // a Gateway swap while it copies
            Check(Source(second) != null, "still after a Gateway restart");

            // It dies before it has the data: the old slot is still the newest one, whatever the generations say.
            StopWorldAuthority();
            fleet.Restart();
            Check(
                !fleet.Registry.StandbyPoll(Asks("wa-2", "/data/2")),
                "a slot that never had the data waits for the one that has"
            );
            NodeJoinRequest old = Asks("wa-1", "/data/1");
            Check(fleet.Registry.StandbyPoll(old), "the slot with the data is promoted");
            first = Serve(old);
            Check(Source(first) is null, "and keeps its data");

            StopWorldAuthority();
            second = Serve(Asks("wa-2", "/data/2"));
            Check(Source(second) != null, "the next promotion copies again");
            fleet.Registry.ConfirmWorldAuthorityData(second.Node, second.Epoch, "/data/2");
            Check(Source(second) is null, "a confirmed copy is not made twice");
            Check(
                Throws<RegistryConflictException>(() =>
                    fleet.Registry.ConfirmWorldAuthorityData(first.Node, first.Epoch, "/data/1")
                ),
                "only the World Authority confirms"
            );
            fleet.Restart();
            StopWorldAuthority();
            first = Serve(Asks("wa-1", "/data/1"));
            Check(
                Source(first) == new WorldAuthorityDataSource("wa-2", "/data/2"),
                "the rollback copies back: " + Source(first)
            );
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, true);
        }
    }
}
