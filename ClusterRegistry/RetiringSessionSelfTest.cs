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

    /// <summary>A scale-in pass doesn't wait for the switch of a dead player's session off the node it closes: the pass
    /// runs on the unit control thread, and the switch calls both nodes (up to the HTTP timeout each). The close waits
    /// for the switch, so the node still answers for the session's view (Models/BodylessDrain HoldClose).</summary>
    private static void TestRetiringBodyless()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("retiring-bodyless: " + what);
        }
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        using var release = new ManualResetEventSlim();
        using var bed = new UnitsOnlyGatewayBed();
        int views = 0;
        bed.Answer = route =>
        {
            if (!route.StartsWith("two/character-bodyless"))
                return null;
            Interlocked.Increment(ref views);
            release.Wait(TimeSpan.FromSeconds(20));
            return (409, "no player");
        };
        GatewayRegistry registry = bed.Registry;
        NodeRegistration two = registry.Nodes().Single(x => x.Node == "two");
        object session = ((System.Collections.IDictionary)bed.Field("_clients")!)[501UL]!;
        Type type = session.GetType();
        type.GetField("WorldReady")!.SetValue(session, true);
        type.GetField("WorldReadyAt")!
            .SetValue(session, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1));
        FieldInfo ready = type.GetField("PlayerReady")!;
        ready.SetValue(
            session,
            System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(ready.FieldType)
        );
        registry.ReportCharacters(
            two.Node,
            two.Epoch,
            [new CharacterUnitReport(501, 1, 0, 0, true, true, false, 2, 0, 0, 0, 0, false)]
        );
        Check(registry.CharacterUnitOf(501) is { Dead: true }, "the player is dead");
        bed.OneRegion();
        registry.BeginRetiring(["two"], "rotation");
        MethodInfo pass = typeof(DirectGateway).GetMethod("ScaleInPass", flags)!;
        Array reports = bed.Served("one");
        object gap = bed.Call("GapModel", bed.Field("_costModel")!)!;
        NodeState State() => registry.Nodes().Single(x => x.Node == "two").State;
        double Pass()
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            pass.Invoke(
                bed.Gateway,
                [reports, new Dictionary<string, double>(), new HashSet<ulong>(), gap]
            );
            return watch.Elapsed.TotalSeconds;
        }
        double seconds = Pass();
        Check(
            SpinWait.SpinUntil(() => Volatile.Read(ref views) == 1, 5000),
            "the pass starts the switch of the dead player's session"
        );
        Check(seconds < 5, $"the pass doesn't wait for the node's answer, it took {seconds:f1} s");
        Pass();
        Check(State() == NodeState.Active, $"two stays open meanwhile, not {State()}");
        Check(Volatile.Read(ref views) == 1, "one switch per session");
        release.Set();
        Check(
            SpinWait.SpinUntil(
                () =>
                {
                    Pass();
                    return State() == NodeState.Closed;
                },
                5000
            ),
            "once the switch ended, two closes"
        );
    }

    /// <summary>An offline player's body alone leaves a retiring node as the node's live body. The Registry's save, up to
    /// unit.saveMaxSeconds old, is loaded elsewhere only when no node holds the body (Models/CharacterUnits OfflineSend).
    /// Neither starts while a maintenance pause holds, and a body that died offline stays dead.</summary>
    private static void TestRetiringOfflineBody()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("retiring-offline-body: " + what);
        }
        using var bed = new UnitsOnlyGatewayBed();
        var asked = new System.Collections.Concurrent.ConcurrentQueue<string>();
        bed.Answer = route =>
        {
            if (!route.Contains("client=502"))
                return null;
            asked.Enqueue(route.Split('?')[0]);
            return route.StartsWith("two/character-send")
                ? (409, "no living body of this client here")
                : (200, "{}");
        };
        GatewayRegistry registry = bed.Registry;
        NodeRegistration two = registry.Nodes().Single(x => x.Node == "two");
        void Report(long at, bool dead, string? body) =>
            registry.ReportCharacters(
                two.Node,
                two.Epoch,
                [
                    new CharacterUnitReport(
                        502,
                        2,
                        5002,
                        0,
                        false,
                        dead,
                        false,
                        at,
                        0,
                        0,
                        0,
                        0,
                        false
                    )
                    {
                        Body = body,
                    },
                ]
            );
        Report(1, false, "saved-body");
        Check(registry.CharacterSaveOf(502)?.Body == "saved-body", "the Registry holds a save");
        bed.OneRegion();
        registry.BeginRetiring(["two"], "rotation");
        MethodInfo drain = typeof(DirectGateway).GetMethod(
            "DrainBodiesAlone",
            BindingFlags.NonPublic | BindingFlags.Instance
        )!;
        Array reports = bed.Served("one");
        var follows = (System.Collections.ICollection)bed.Field("_characterFollows")!;
        void Drain()
        {
            // Without the pace of one try per body every 10 s.
            ((System.Collections.IDictionary)bed.Field("_bodySendAsked")!).Clear();
            drain.Invoke(bed.Gateway, [registry, reports, new HashSet<string> { "two" }]);
            Check(SpinWait.SpinUntil(() => follows.Count == 0, 5000), "the move ends");
        }
        string Asked() => string.Join(",", asked);

        registry.SetMaintenance("pause");
        Drain();
        Thread.Sleep(200);
        Check(asked.IsEmpty, "no body move starts while a maintenance pause holds: " + Asked());
        registry.SetMaintenance(null);

        Drain();
        Check(
            Asked() == "two/character-send",
            "the node is asked for its live body first, the save stays: " + Asked()
        );
        Drain();
        Check(
            Asked() == "two/character-send",
            "nothing more before every node was heard from: " + Asked()
        );
        // A heartbeat of every node after the answer: no node holds the body.
        DateTime until = DateTime.UtcNow.AddSeconds(10);
        while (!asked.Contains("one/character-arrive") && DateTime.UtcNow < until)
        {
            Thread.Sleep(250);
            foreach (NodeRegistration row in registry.Nodes())
                registry.Heartbeat(row.Node, row.Epoch, [], serving: true);
            Drain();
        }
        Check(
            Asked() == "two/character-send,two/character-send,one/character-arrive",
            "then the save loads on the receiver: " + Asked()
        );

        asked.Clear();
        Report(2, true, null);
        Check(registry.CharacterUnitOf(502) is { Dead: true }, "the offline death is on the row");
        Drain();
        Check(asked.IsEmpty, "a body that died offline does not come back: " + Asked());
    }

    /// <summary>SE-2974: a node that refuses a hop has changed nothing, so the player keeps the session. A hop that
    /// fails otherwise still ends in a reconnect.</summary>
    private static void TestCharacterHopRefused()
    {
        (int Posts, int Reconnects) Hop(int status)
        {
            using var bed = new UnitsOnlyGatewayBed();
            int posts = 0;
            bed.Answer = route =>
            {
                Interlocked.Increment(ref posts);
                return route.StartsWith("one/character-hop") && !route.Contains("cancel=true")
                    ? (status, "{\"hop\":false}")
                    : (200, "{}");
            };
            // The hop before took the body and its session from "one" to "two".
            object hop = Activator.CreateInstance(
                typeof(DirectGateway).GetNestedType("CharacterFollow", BindingFlags.NonPublic)!,
                501UL,
                "one",
                "two",
                7L,
                -1L,
                DateTime.UtcNow
            )!;
            ((Task)bed.Call("FollowBody", hop)!).Wait(10_000);
            bool connected = ((System.Collections.IDictionary)bed.Field("_clients")!).Contains(
                501UL
            );
            return (posts, connected ? 0 : 1);
        }
        var refused = Hop(409);
        if (refused != (1, 0))
            throw new InvalidOperationException(
                $"character-hop-refused: posts and reconnects after a refusal: {refused}"
            );
        var failed = Hop(500);
        if (failed.Reconnects != 1)
            throw new InvalidOperationException(
                $"character-hop-refused: a hop that failed must reconnect: {failed}"
            );
    }
}
