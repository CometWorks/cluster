namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2943: the hot spare replaces a dead regular node with partitions off. PromoteSparesForDeadNodes was keyed on the
    /// partitions the dead node held, so with units nothing promoted the spare: capacity stayed one node short and, in a
    /// managed deployment, no slot became the new spare. Now a dead regular node is replaced whatever it held, the units
    /// reassigned from it may land on the promoted node, and a managed slot that restarts holding units is replaced too.
    /// </summary>
    private static void TestSparePromotionUnits()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("spare-promotion-units: " + what);
        }
        TextWriter console = Console.Out;
        Console.SetOut(TextWriter.Null);
        string directory = Directory.CreateTempSubdirectory("spare-units-").FullName;
        DateTimeOffset now = DateTimeOffset.UnixEpoch;
        try
        {
            using (
                var registry = new GatewayRegistry(
                    Path.Combine(directory, "plain"),
                    Admission,
                    () => now,
                    TimeSpan.FromSeconds(10)
                )
            )
            {
                registry.SetHandoverConfig(
                    new Dictionary<string, string?>
                    {
                        [GatewayRegistry.PartitionsEnabledKey] = "false",
                    }
                );
                Check(registry.SetNodeSpare("spare", true) == null, "spare designated");
                NodeRegistration one = Register(registry, "one", "127.0.0.1:28471", Guid.NewGuid());
                NodeRegistration two = Register(registry, "two", "127.0.0.1:28472", Guid.NewGuid());
                NodeRegistration spare = Register(
                    registry,
                    "spare",
                    "127.0.0.1:28473",
                    Guid.NewGuid()
                );
                Check(spare.Spare, "the spare registers as one");
                registry.CreateUnit(9201, one.Node);
                registry.CreateUnit(9202, two.Node);
                registry.CreateUnit(9203, two.Node);
                Elapse(
                    ref now,
                    TimeSpan.FromSeconds(11),
                    () =>
                    {
                        registry.Heartbeat(two.Node, two.Epoch, [], serving: true);
                        registry.Heartbeat(spare.Node, spare.Epoch, [], serving: true);
                    }
                );
                registry.ExpireLeases();
                NodeRegistration promoted = registry.Nodes().Single(x => x.Node == "spare");
                Check(
                    !promoted.Spare && promoted.Activated == now,
                    "the spare replaces the dead node of units"
                );
                Check(
                    registry.UnitOwner(9201)!.Owner.Node == "spare",
                    $"the dead node's unit lands on the promoted node, not {registry.UnitOwner(9201)!.Owner.Node}"
                );
            }

            // A managed deployment: its slot pool is fixed, so the dead slot comes back as the spare. A slot that
            // restarts before its lease ran out, holding units, is replaced in the same way (#1195).
            now = DateTimeOffset.UnixEpoch;
            var deployment = new ManagedDeployment(
                "deployment-units",
                Guid.NewGuid(),
                [
                    new("r1", "host-1", "r1", "127.0.0.1:28474", NodeRole.Regular),
                    new("r2", "host-1", "r2", "127.0.0.1:28475", NodeRole.Regular),
                    new("s1", "host-1", "s1", "127.0.0.1:28476", NodeRole.Regular, Spare: true),
                    new("wa", "host-1", "wa", "127.0.0.1:28477", NodeRole.WA),
                ]
            );
            using (
                var registry = new GatewayRegistry(
                    Path.Combine(directory, "managed"),
                    Admission,
                    () => now,
                    TimeSpan.FromSeconds(10),
                    managedDeployment: deployment
                )
            )
            {
                registry.SetHandoverConfig(
                    new Dictionary<string, string?>
                    {
                        [GatewayRegistry.PartitionsEnabledKey] = "false",
                    }
                );
                NodeRegistration r1 = Register(registry, "r1", "127.0.0.1:28474", Guid.NewGuid());
                NodeRegistration r2 = Register(registry, "r2", "127.0.0.1:28475", Guid.NewGuid());
                NodeRegistration s1 = Register(registry, "s1", "127.0.0.1:28476", Guid.NewGuid());
                Check(s1.Spare, "the managed spare slot registers as the spare");
                registry.CreateUnit(9301, r1.Node);
                registry.CreateUnit(9302, r2.Node);
                registry.CreateUnit(9303, r2.Node);
                now += TimeSpan.FromSeconds(2);
                NodeRegistration again = Register(
                    registry,
                    "r1",
                    "127.0.0.1:28474",
                    Guid.NewGuid()
                );
                NodeRegistration[] rows = registry.Nodes();
                Check(
                    !rows.Single(x => x.Node == "s1").Spare,
                    "the spare replaces the restarted slot that held a unit"
                );
                Check(again.Spare, "the restarted slot registers as the new spare");
                registry.ExpireLeases();
                Check(
                    registry.UnitOwner(9301)!.Owner.Node == "s1",
                    $"the restarted slot's unit lands on the promoted slot, not {registry.UnitOwner(9301)!.Owner.Node}"
                );
            }
        }
        finally
        {
            Console.SetOut(console);
            try
            {
                Directory.Delete(directory, true);
            }
            catch (IOException) { }
        }
    }
}
