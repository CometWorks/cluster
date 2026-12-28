using System.Net;
using System.Reflection;
using System.Text.Json;

namespace ClusterRegistry;

/// <summary>
/// SE-2945: plugin blockers prevent idle unload, spread and region moves. A drain or player contact can
/// still move the unit. Placement logs the block once per unit until it clears.
/// </summary>
internal static partial class SelfTest
{
    private static void TestBlockedPlace()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("units-blocked-place: " + what);
        }
        var served = new HashSet<string> { "one", "two" };
        var idle = TimeSpan.FromSeconds(120);
        var free = new UnitPlace(0, 0, 0, 50, false);
        UnitPlace blocked = free with { BlockedBy = "shipyard job 7" };
        var spread = new UnitSpread(
            (from, _) => from == "one" ? "two" : "one",
            (owner, player) => owner != player,
            _ => true,
            500,
            10
        );
        DirectGateway.UnitDecision Decide(
            UnitPlace place,
            DirectGateway.PlayerPlace[] players,
            bool retiring = false
        ) =>
            DirectGateway.DecideUnit(
                PlacedRow(),
                place,
                null,
                players,
                served,
                5000,
                idle,
                idle,
                retiring,
                spread,
                retiring ? "two" : null
            );

        Check(
            JsonSerializer.Deserialize<UnitPlace>(
                """{"x":1,"y":2,"z":3,"radius":50,"aboard":false,"blockedBy":"shipyard job 7"}""",
                new JsonSerializerOptions(JsonSerializerDefaults.Web)
            )
                is { BlockedBy: "shipyard job 7" }
                && JsonSerializer.Deserialize<UnitPlace>(
                    """{"x":1,"y":2,"z":3,"radius":50,"aboard":false}""",
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)
                )
                    is { BlockedBy: null },
            "the heartbeat's blockedBy is read into the place, null when the node sends none"
        );
        Check(
            Decide(free, []).Move == DirectGateway.UnitMove.Unload,
            "an idle unit unloads (the case below differs only by its BlockedBy)"
        );
        Check(
            Decide(blocked, []).Move == DirectGateway.UnitMove.None,
            "a blocked unit is not unloaded for idleness, and its idle time does not run"
        );
        Check(
            Decide(free, [Player("one", 2000)])
                is { Move: DirectGateway.UnitMove.Grant, Spread: true },
            "a unit beyond its player's near range on an overloaded node is spread away"
        );
        Check(
            Decide(blocked, [Player("one", 2000)]).Move == DirectGateway.UnitMove.None,
            "a blocked unit is not spread away"
        );
        Check(
            Decide(blocked, [Player("two", 100)])
                is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "a nearby player can still pull a blocked unit onto their node"
        );
        Check(
            Decide(blocked, [], retiring: true)
                is { Move: DirectGateway.UnitMove.Grant, Node: "two" }
                && Decide(blocked, [Player("one", 100)], retiring: true)
                    is { Move: DirectGateway.UnitMove.Grant, Node: "two" },
            "a drain still moves a blocked unit"
        );

        // The region tier asks NoteBlocked before it moves a carrier; it logs once per unit until the block clears.
        var options = new GatewayOptions(
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeTcpPort()),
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
        MethodInfo note = typeof(DirectGateway).GetMethod(
            "NoteBlocked",
            BindingFlags.NonPublic | BindingFlags.Instance
        )!;
        var log = new StringWriter();
        bool Note(UnitPlace? place)
        {
            TextWriter previous = Console.Out;
            Console.SetOut(log);
            try
            {
                return (bool)note.Invoke(gateway, [9801L, place])!;
            }
            finally
            {
                Console.SetOut(previous);
            }
        }
        Check(
            Note(blocked) && Note(blocked) && !Note(free) && !Note(null),
            "NoteBlocked answers by the place's BlockedBy"
        );
        string text = log.ToString();
        Check(
            text.Split("blocked by shipyard job 7").Length == 2
                && text.Split("is no longer blocked").Length == 2,
            "the block is logged once, and its end once:\n" + text
        );
    }
}
