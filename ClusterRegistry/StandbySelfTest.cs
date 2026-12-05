namespace ClusterRegistry;

/// <summary>SE-2096: the warm standby World Authority waits without the lease or a generation, one at a time, and
/// registers as the World Authority only once promoted and the old one is Empty.</summary>
internal static partial class SelfTest
{
    private static void TestStandby()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("wa-standby: " + what);
        }
        static bool Refused(Action action)
        {
            try
            {
                action();
                return false;
            }
            catch (RegistryConflictException)
            {
                return true;
            }
        }
        string directory = Path.Combine(Path.GetTempPath(), "wa-standby-" + Guid.NewGuid());
        DateTimeOffset now = DateTimeOffset.UtcNow;
        try
        {
            using var registry = new GatewayRegistry(directory, Admission, () => now);
            NodeJoinRequest Wa(string node, string endpoint, Guid instance) =>
                Join(node, endpoint, instance) with
                {
                    Role = NodeRole.WA,
                };
            var wa = registry.RegisterNode(Wa("wa-1", "127.0.0.1:28440", Guid.NewGuid()));
            long generation = registry.WorldAuthority().Generation;
            Register(registry, "node-1", "127.0.0.1:28441", Guid.NewGuid());
            var standby = Wa("wa-2", "127.0.0.1:28442", Guid.NewGuid());
            Check(!registry.StandbyPoll(standby), "a standby waits");
            Check(registry.Standby()?.Node == "wa-2", "the standby is listed");
            Check(
                registry.WorldAuthority().Node == "wa-1"
                    && registry.WorldAuthority().Generation == generation,
                "a waiting standby takes neither the lease nor a generation"
            );
            Check(
                !registry.Nodes().Any(node => node.Node == "wa-2"),
                "a waiting standby is no node"
            );
            Check(
                Throws<RegistryBusyException>(() =>
                    registry.StandbyPoll(Wa("wa-3", "127.0.0.1:28443", Guid.NewGuid()))
                ),
                "a second standby waits while the first asks"
            );
            Check(
                Refused(() =>
                    registry.StandbyPoll(Join("node-9", "127.0.0.1:28449", Guid.NewGuid()))
                ),
                "a regular node cannot be the standby"
            );
            Check(
                Refused(() => registry.StandbyPoll(Wa("wa-1", "127.0.0.1:28440", Guid.NewGuid()))),
                "the World Authority cannot be its own standby"
            );
            Check(
                Refused(() => registry.PromoteStandby("wa-2", Guid.NewGuid())),
                "a promotion names the standby's process"
            );
            registry.PromoteStandby("wa-2", standby.Instance);
            Check(registry.StandbyPoll(standby), "the promoted standby is told so");
            // Promoted while the World Authority is live: the registration waits, as any second one does.
            Check(
                Throws<RegistryBusyException>(() => registry.RegisterNode(standby)),
                "the standby cannot register while the World Authority is live"
            );
            registry.CloseNode(wa.Node, wa.Epoch);
            registry.MarkEmpty(wa.Node, wa.Epoch);
            var promoted = registry.RegisterNode(standby);
            Check(
                registry.WorldAuthority().Node == "wa-2"
                    && registry.WorldAuthority().Generation > generation
                    && promoted.AuthorityGeneration == registry.WorldAuthority().Generation,
                "the promoted standby registers as the World Authority under a new generation"
            );
            Check(registry.Standby() == null, "the promoted standby is no longer the standby");
            registry.Heartbeat(wa.Node, wa.Epoch, [], liveness: true);
            Check(
                registry.WorldAuthority().Node == "wa-2",
                "the old World Authority, Empty, still heartbeats while it serves its Final, and holds nothing"
            );
            // Time passes in steps the World Authority's lease outlives, as its heartbeat renews it.
            void Pass(TimeSpan time)
            {
                now += time;
                registry.Heartbeat(promoted.Node, promoted.Epoch, [], liveness: true);
            }
            Pass(GatewayRegistry.StandbyFreshness);
            var next = Wa("wa-1", "127.0.0.1:28440", Guid.NewGuid());
            Check(
                !registry.StandbyPoll(next),
                "the old slot's new process waits as the next standby"
            );
            Pass(GatewayRegistry.StandbyFreshness);
            Check(registry.Standby() == null, "a standby that stops asking is gone");
            var third = Wa("wa-3", "127.0.0.1:28443", Guid.NewGuid());
            Check(!registry.StandbyPoll(third), "another standby may wait once the first is gone");
            // A swap holds the failover: the World Authority's Final comes first.
            var current = registry.Nodes().Single(node => node.Node == "wa-2");
            registry.HoldStandby(true);
            registry.CloseNode(current.Node, current.Epoch);
            Check(!registry.StandbyPoll(third), "no takeover while the World Authority drains");
            registry.MarkEmpty(current.Node, current.Epoch);
            Check(!registry.StandbyPoll(third), "no takeover while a swap holds it");
            registry.HoldStandby(false);
            Check(
                registry.StandbyPoll(third),
                "a standby takes over when no World Authority is left"
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
