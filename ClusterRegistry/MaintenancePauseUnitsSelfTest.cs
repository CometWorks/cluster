using System.Net;
using System.Reflection;
using ClusterPlugin;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2943: the maintenance pause on units. With partitions off no node owns a partition, so the barrier skipped every
    /// regular node and a swap went ahead while the nodes still simulated and saved units. Now it waits for a unit's
    /// owner, a grant's target and a node holding a living body; a lost owner's unit goes to no node while the pause
    /// holds, and after it as usual; a node acknowledges only once its writes and its held reports reached the Registry; and the Gateway
    /// starts no body move while the pause holds.
    /// </summary>
    private static void TestMaintenancePauseUnits()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("maintenance-pause-units: " + what);
        }
        string directory = Directory.CreateTempSubdirectory("maintenance-units-").FullName;
        DateTimeOffset now = DateTimeOffset.UnixEpoch;
        TextWriter console = Console.Out;
        Console.SetOut(TextWriter.Null);
        try
        {
            using var registry = new GatewayRegistry(
                directory,
                Admission,
                () => now,
                TimeSpan.FromSeconds(10)
            );
            registry.SetHandoverConfig(
                new Dictionary<string, string?> { [GatewayRegistry.PartitionsEnabledKey] = "false" }
            );
            var wa = registry.RegisterNode(
                Join("wa", "127.0.0.1:28460", Guid.NewGuid()) with
                {
                    Role = NodeRole.WA,
                }
            );
            var owner = Register(registry, "owner", "127.0.0.1:28461", Guid.NewGuid());
            var walker = Register(registry, "walker", "127.0.0.1:28462", Guid.NewGuid());
            var target = Register(registry, "target", "127.0.0.1:28463", Guid.NewGuid());
            var idle = Register(registry, "idle", "127.0.0.1:28464", Guid.NewGuid());
            NodeRegistration[] all = [wa, owner, walker, target, idle];
            registry.CreateUnit(9101, owner.Node);
            registry.CreateUnit(9102, owner.Node);
            registry.GrantUnit(9102, target.Node);
            // A player walking on a planet: the body alone is simulated and saved on "walker", which owns no unit.
            registry.ReportCharacters(
                walker.Node,
                walker.Epoch,
                [new CharacterUnitReport(77, 1, 5001, 0, true, false, false, 1, 0, 0, 0, 0, false)]
            );
            long pulse = 0;
            HashSet<string> silent = [];
            void Beats(string? id, params NodeRegistration[] acknowledging)
            {
                pulse++;
                foreach (NodeRegistration n in all.Where(n => !silent.Contains(n.Node)))
                {
                    bool acknowledges = acknowledging.Contains(n);
                    registry.Heartbeat(
                        n.Node,
                        n.Epoch,
                        [],
                        simulationFrame: 42,
                        serving: true,
                        liveness: true,
                        maintenanceId: acknowledges ? id : null,
                        maintenancePulse: acknowledges ? pulse : 0
                    );
                }
            }
            registry.SetMaintenance("pause");
            Beats("pause", wa);
            Check(
                !registry.AllPaused(),
                "the owner of a unit, the target of a grant and the node of a body alone are waited for"
            );
            Beats("pause", wa, owner, target);
            Check(!registry.AllPaused(), "the node of a body alone is waited for");
            Beats("pause", wa, owner, target, walker);
            Check(registry.AllPaused(), "a node that simulates nothing is not waited for");
            Check(
                Throws<RegistryConflictException>(() => registry.GrantUnit(9101, idle.Node)),
                "no grant to a node the pause does not wait for"
            );

            // The owner is lost during the pause. Its unit goes to no node while the pause holds, not even to one that
            // acknowledged: the rows stay as the held nodes simulate them.
            silent.Add(owner.Node);
            Elapse(ref now, TimeSpan.FromSeconds(11), () => Beats("pause", wa, target, walker));
            registry.ExpireLeases();
            UnitRow waiting = registry.UnitOwner(9101)!;
            Check(
                waiting.Owner == new UnitNode(owner.Node, owner.Epoch),
                $"the lost owner's unit is not reassigned during the pause, it went to {waiting.Owner.Node}"
            );
            registry.SetMaintenance(null);
            Elapse(ref now, TimeSpan.FromSeconds(1), () => Beats(null));
            registry.ExpireLeases();
            string? next = registry.UnitOwner(9101)!.Owner.Node;
            Check(
                next is "target" or "walker" or "idle",
                $"after the pause the first sweep gives it on, not {next}"
            );

            // The node side: the pause is acknowledged only once no Registry write is on its way and a heartbeat
            // with the held reports was answered.
            var gate = new MaintenancePause();
            gate.Request("p1");
            Check(gate.BeforeFrame(true) && gate.Held == "p1", "the game thread holds");
            Check(
                gate.Acknowledgment(true) == null,
                "no acknowledgment before the held reports went out"
            );
            long hold = gate.Frozen;
            Check(hold != 0, "a heartbeat built now carries the held state");
            gate.Answered(hold);
            Check(
                gate.Acknowledgment(false) == null,
                "no acknowledgment while a write is on its way"
            );
            Check(gate.Acknowledgment(true) == "p1", "acknowledged once both are through");
            gate.Request("p2");
            gate.WhileWaiting();
            Check(
                gate.Acknowledgment(true) == "p2",
                "a renewed ID in the same hold needs no new report"
            );
            gate.Request(null);
            Check(!gate.BeforeFrame(true) && gate.Frozen == 0, "the hold ends");
            gate.Request("p3");
            Check(gate.BeforeFrame(true), "held again");
            Check(gate.Acknowledgment(true) == null, "a new hold reports again first");
            gate.Answered(0);
            Check(
                gate.Acknowledgment(true) == null,
                "a heartbeat built while running proves nothing"
            );
            gate.Answered(gate.Frozen);
            Check(gate.Acknowledgment(true) == "p3", "acknowledged after its own report");

            // The Gateway starts no body move while the pause holds, and one that was about to start waits.
            registry.SetMaintenance("gate");
            var options = new GatewayOptions(
                new(IPAddress.Loopback, FreeUdpPort()),
                new(IPAddress.Loopback, FreeUdpPort()),
                null,
                false,
                null,
                null,
                null,
                null,
                TimeSpan.FromMinutes(10),
                Admission,
                null,
                []
            );
            using var gateway = new DirectGateway(options);
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            typeof(DirectGateway).GetField("_registry", flags)!.SetValue(gateway, registry);
            object? Call(string method, params object[] args) =>
                typeof(DirectGateway).GetMethod(method, flags)!.Invoke(gateway, args);
            int Moves() =>
                (int)typeof(DirectGateway).GetField("_bodyMoves", flags)!.GetValue(gateway)!;
            Check(
                Call("SendBodyAlone", 77UL, walker.Node, target.Node, "self-test") is false,
                "no body alone is sent while the pause holds"
            );
            var move = (Task)Call("BeginBodyMove")!;
            Thread.Sleep(600);
            Check(!move.IsCompleted && Moves() == 0, "a body move waits for the pause to end");
            registry.SetMaintenance(null);
            Check(move.Wait(TimeSpan.FromSeconds(5)) && Moves() == 1, "and starts after it");
            Call("EndBodyMove");
            Check(Moves() == 0, "the move is counted out");
        }
        finally
        {
            Console.SetOut(console);
            Directory.Delete(directory, true);
        }
    }
}
