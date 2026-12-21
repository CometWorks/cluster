using System.Net;
using System.Reflection;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2943 (SE-2946's rotate run on nas): a retiring node closed while a seated client's session was still on it. The
    /// flip had committed on the receiver and the body's row had moved there, and the node's follow request had not
    /// reached the Gateway yet: no unit row, body alone, follow or body in transit named the node. The follow's next call
    /// to it was refused and the client was force-reconnected. ScaleInPass now keeps a retiring node open while a client
    /// whose body lives has its session there; a session without a living body does not hold it, and after the drain
    /// patience the node closes anyway.
    /// </summary>
    private static void TestRetiringSessionHolds()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("retiring-session-holds: " + what);
        }
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        using var bed = new UnitsOnlyGatewayBed();
        GatewayRegistry registry = bed.Registry;
        NodeRegistration one = registry.Nodes().Single(x => x.Node == "one");
        // Client 501's session is on "two" (the bed's), settled. Its body went to "one" aboard the ship, whose flip
        // committed there.
        object session = ((System.Collections.IDictionary)bed.Field("_clients")!)[501UL]!;
        Type sessionType = session.GetType();
        sessionType.GetField("WorldReady")!.SetValue(session, true);
        sessionType
            .GetField("WorldReadyAt")!
            .SetValue(session, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1));
        registry.CreateUnit(9501, one.Node);
        void Body(long at, bool dead) =>
            registry.ReportCharacters(
                one.Node,
                one.Epoch,
                [
                    new CharacterUnitReport(
                        501,
                        1,
                        5001,
                        dead ? 0 : 9501,
                        true,
                        dead,
                        false,
                        at,
                        0,
                        0,
                        0,
                        0,
                        false
                    ),
                ]
            );
        Body(2, dead: false);
        Check(registry.CharacterUnits()[501].Node == "one", "the body's row moved to one");
        registry.BeginRetiring(["two"], "rotation");
        MethodInfo pass = typeof(DirectGateway).GetMethod("ScaleInPass", flags)!;
        object reports = Array.CreateInstance(
            pass.GetParameters()[0].ParameterType.GetElementType()!,
            0
        );
        object gap = bed.Call("GapModel", bed.Field("_costModel")!)!;
        NodeState State() => registry.Nodes().Single(x => x.Node == "two").State;
        void Pass() =>
            pass.Invoke(
                bed.Gateway,
                [reports, new Dictionary<string, double>(), new HashSet<ulong>(), gap]
            );
        Pass();
        Check(
            State() == NodeState.Active,
            $"two stays open while the session of a client whose body lives is on it, not {State()}"
        );
        Body(3, dead: true);
        Check(
            bed.Call("RetiringNodeHolds", registry, "two") == null,
            "a session without a living body does not hold the node"
        );
        Body(4, dead: false);
        Check(
            bed.Call("RetiringNodeHolds", registry, "two") is string,
            "the body lives again: the session holds it"
        );
        // The drain's patience runs out: the node closes all the same.
        var since = (Dictionary<string, DateTime>)bed.Field("_retiringUnitsSince")!;
        since["two"] = DateTime.UtcNow - TimeSpan.FromMinutes(6);
        Pass();
        Check(State() == NodeState.Closed, $"after the patience two closes, not {State()}");
    }
}
