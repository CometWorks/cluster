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
        MethodInfo pass = typeof(DirectGateway).GetMethod("ScaleInPass", flags)!;
        object reports = Array.CreateInstance(
            pass.GetParameters()[0].ParameterType.GetElementType()!,
            0
        );
        NodeState State() => registry.Nodes().Single(x => x.Node == "two").State;
        void Pass() => pass.Invoke(bed.Gateway, [reports]);
        // An earlier retirement of "two" ran out of patience, and it came back. Its next one waits anew: with the old start
        // it closed within a second, with two players and 61 units on it.
        var since = (Dictionary<string, DateTime>)bed.Field("_retiringUnitsSince")!;
        since["two"] = DateTime.UtcNow - TimeSpan.FromHours(2);
        Pass();
        registry.BeginRetiring(["two"], "rotation");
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
        // SE-2947: the node still simulates a unit, so the switch starts during the drain, not with the close.
        registry.CreateUnit(9502, "two");
        registry.BeginRetiring(["two"], "rotation");
        MethodInfo pass = typeof(DirectGateway).GetMethod("ScaleInPass", flags)!;
        Array reports = bed.Served("one");
        NodeState State() => registry.Nodes().Single(x => x.Node == "two").State;
        double Pass()
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            pass.Invoke(bed.Gateway, [reports]);
            return watch.Elapsed.TotalSeconds;
        }
        double seconds = Pass();
        Check(
            SpinWait.SpinUntil(() => Volatile.Read(ref views) == 1, 5000),
            "the pass starts the switch of the dead player's session while the node holds a unit"
        );
        typeof(GatewayRegistry)
            .GetMethod("EndUnit", flags)!
            .Invoke(registry, [registry.UnitOwner(9502), "self-test"]);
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

    /// <summary>SE-3098: what the Gateway makes of the old node's answer about a room selected late. The client is held
    /// meanwhile, so a node that hangs or is gone costs it 2 s at most.</summary>
    private static void TestLateRoom()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("late-room: " + what);
        }
        using var release = new ManualResetEventSlim();
        using var bed = new UnitsOnlyGatewayBed();
        NodeRegistration two = bed.Registry.Nodes().Single(x => x.Node == "two");
        string? Ask(NodeRegistration node)
        {
            try
            {
                (string? room, string? respawn) = (
                    (Task<(string?, string?)>)bed.Call("LateRoom", node, 501UL)!
                )
                    .GetAwaiter()
                    .GetResult();
                return respawn == null ? room : room + "+" + respawn;
            }
            catch (Exception)
            {
                return "no answer";
            }
        }
        bed.Answer = route =>
            route == "two/character-late-room?client=501" ? (200, "{\"preview\":\"room\"}") : null;
        Check(Ask(two) == "room", "the room selected late");
        bed.Answer = _ => (200, "{\"preview\":\"room\",\"respawn\":\"press\"}");
        Check(Ask(two) == "room+press", "a respawn pressed late");
        bed.Answer = _ => (200, "{\"preview\":null}");
        Check(Ask(two) == null, "none was selected");
        bed.Answer = null;
        Check(Ask(two) == "no answer", "an older node has no such route");
        Check(
            Ask(two with { ControlEndpoint = $"http://127.0.0.1:{FreeTcpPort()}/two" })
                == "no answer",
            "the node is gone"
        );
        bed.Answer = _ =>
        {
            release.Wait(TimeSpan.FromSeconds(20));
            return (200, "{\"preview\":\"room\"}");
        };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Check(Ask(two) == "no answer", "the node hangs");
        Check(
            watch.Elapsed.TotalSeconds < 4,
            $"a hanging node took {watch.Elapsed.TotalSeconds:f1} s"
        );
        release.Set();
        TestAskedRoom(Check);
    }

    /// <summary>SE-3104: the Gateway reads the room requests on their way to the node.</summary>
    private static void TestAskedRoom(Action<bool, string> check)
    {
        static byte[] Frame(long entity, bool add, long medical, long used)
        {
            var bits = new System.Collections.Generic.List<bool>();
            void Write(ulong value, int count)
            {
                for (int i = 0; i < count; i++)
                    bits.Add((value >> i & 1) != 0);
            }
            Write((ulong)entity, 64);
            Write(add ? 1UL : 0, 1);
            Write(medical != 0 ? 1UL : 0, 1);
            Write(used != 0 ? 1UL : 0, 1);
            if (add)
                Write(3, 8);
            if (medical != 0)
                Write((ulong)medical, 64);
            if (used != 0)
                Write((ulong)used, 64);
            byte[] frame = new byte[10 + (bits.Count + 7) / 8];
            for (int i = 0; i < bits.Count; i++)
                if (bits[i])
                    frame[10 + i / 8] |= (byte)(1 << i % 8);
            return frame;
        }
        const long grid = 0x7123_4567_89AB_CDEF,
            room = -0x0123_4567_89AB_CDEF;
        check(
            ReplicationRequest.TryRead(Frame(grid, true, room, 0), out var asked)
                && asked == new ReplicationRequest(grid, true, room, 3),
            $"a room's request: {asked}"
        );
        check(
            ReplicationRequest.TryRead(Frame(grid, false, 0, grid), out asked)
                && asked == new ReplicationRequest(grid, false, 0, 0),
            $"a request taken back: {asked}"
        );
        check(
            !ReplicationRequest.TryRead(Frame(grid, true, room, 0)[..^3], out _),
            "a request that is cut off"
        );
    }

    /// <summary>A dead player whose switch off the retiring node was refused, because it had respawned there, is switched
    /// when it dies there again.</summary>
    private static void TestRetiringBodylessAgain()
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        using var bed = new UnitsOnlyGatewayBed();
        int views = 0;
        bed.Answer = route =>
        {
            if (!route.StartsWith("two/character-bodyless"))
                return null;
            Interlocked.Increment(ref views);
            return (409, "the player has a living character");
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
        void Report(long at, bool dead) =>
            registry.ReportCharacters(
                two.Node,
                two.Epoch,
                [
                    new CharacterUnitReport(
                        501,
                        1,
                        dead ? 0 : 5000 + at,
                        0,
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
        var source = (System.Collections.IList)Array.CreateInstance(type, 1);
        source[0] = session;
        void Switch() =>
            (
                (Task)
                    bed.Call(
                        "SwitchClientsOff",
                        two,
                        source,
                        "one",
                        IPEndPoint.Parse(two.Endpoint)
                    )!
            ).Wait(5000);
        TimeSpan retry = DirectGateway.BodylessSwitchRetry;
        try
        {
            Report(2, dead: true);
            Switch();
            Switch();
            if (views != 1)
                throw new InvalidOperationException(
                    $"retiring-bodyless-again: a refused switch is not repeated at once: {views}"
                );
            Report(3, dead: false);
            Report(4, dead: true);
            DirectGateway.BodylessSwitchRetry = TimeSpan.Zero;
            Switch();
            if (views != 2)
                throw new InvalidOperationException(
                    $"retiring-bodyless-again: the second death is switched too: {views}"
                );
        }
        finally
        {
            DirectGateway.BodylessSwitchRetry = retry;
        }
    }

    /// <summary>SE-3139: a target that stands still is known to take over views, and the client keeps its own. One that has
    /// never answered, or not since it started again, isn't.</summary>
    private static void TestKeepsViews()
    {
        using var bed = new UnitsOnlyGatewayBed();
        void Check(bool wanted, string what)
        {
            var answer =
                (Task<(bool Keeps, string? Why)>)bed.Call("KeepsViews", bed.Registry, "two")!;
            if (answer.Result.Keeps != wanted || answer.Result.Why == null != wanted)
                throw new InvalidOperationException("keeps-views: " + what);
        }
        void Learn() => ((Task)bed.Call("LearnWhoKeepsViews")!).Wait();
        (int, string)? yes = (200, "{\"keeps\":true}"),
            starting = (500, "{}");
        Check(false, "a node from before the question takes nothing over");
        bed.KeepView = () => yes;
        Check(true, "a node says yes now and said no before");
        bed.KeepView = () => null;
        Check(true, "a node that stands still does what it said");
        NodeRegistration two = bed.Registry.Nodes().Single(x => x.Node == "two");
        bed.Registry.RegisterNode(
            Join("two", two.Endpoint, Guid.NewGuid()) with
            {
                ControlEndpoint = two.ControlEndpoint,
            }
        );
        TimeSpan patience = DirectGateway.KeepsViewsPatience;
        DirectGateway.KeepsViewsPatience = TimeSpan.Zero;
        try
        {
            Check(false, "a node that started again hasn't said anything yet");
        }
        finally
        {
            DirectGateway.KeepsViewsPatience = patience;
        }
        int asked = 0;
        bed.KeepView = () => ++asked < 3 ? starting : yes;
        Check(true, "a node that has never answered is asked until it does");
        bed.Registry.RegisterNode(
            Join("two", two.Endpoint, Guid.NewGuid()) with
            {
                ControlEndpoint = two.ControlEndpoint,
            }
        );
        bed.KeepView = () => starting;
        Learn();
        bed.KeepView = () => yes;
        Learn();
        bed.KeepView = () => null;
        Check(true, "it was asked before anyone went there, until it answered");
    }

    /// <summary>A flip's follow failed and the source still marks the body as sent (Models/CharacterUnits SentSettles):
    /// a body no node reported since goes to the unit's owner, with its death. A copy of a body another node has is
    /// dropped, after its death went there. Nothing happens while the flip is open.</summary>
    private static void TestCharacterFollowRetry()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("character-follow-retry: " + what);
        }
        using var bed = new UnitsOnlyGatewayBed();
        var asked = new System.Collections.Concurrent.ConcurrentQueue<string>();
        bed.Answer = route =>
        {
            asked.Enqueue(route.Split('?')[0]);
            return route.StartsWith("two/character-release")
                ? (
                    200,
                    "{\"state\":null,\"body\":\"Ym9keQ==\",\"death\":\"character=5002&cause=Suicide&attacker=0\"}"
                )
                : (200, "{}");
        };
        GatewayRegistry registry = bed.Registry;
        NodeRegistration one = registry.Nodes().Single(x => x.Node == "one");
        NodeRegistration two = registry.Nodes().Single(x => x.Node == "two");
        void Report(NodeRegistration node, long at, bool transit) =>
            registry.ReportCharacters(
                node.Node,
                node.Epoch,
                [
                    new CharacterUnitReport(
                        502,
                        2,
                        5002,
                        7,
                        false,
                        false,
                        transit,
                        at,
                        0,
                        0,
                        0,
                        0,
                        false,
                        SentAt: transit ? 10 : 0
                    ),
                ]
            );
        var follows = (System.Collections.ICollection)bed.Field("_characterFollows")!;
        string Retry(bool seated = false)
        {
            asked.Clear();
            object follow = Activator.CreateInstance(
                typeof(DirectGateway).GetNestedType("CharacterFollow", BindingFlags.NonPublic)!,
                502UL,
                "two",
                "one",
                7L,
                2L,
                DateTime.UtcNow,
                false
            )!;
            bed.Call("RetryFollow", follow, 10L, seated);
            Check(SpinWait.SpinUntil(() => follows.Count == 0, 5000), "the retry ends");
            return string.Join(",", asked);
        }
        Report(two, 5, false);
        Report(two, 11, true);
        registry.CreateUnit(7, "two");
        Check(Retry() == "", "the source has the unit: nothing to do");
        long grant = registry.GrantUnit(7, "one");
        Check(Retry() == "", "the flip is open: nothing to do");
        registry.Heartbeat(one.Node, one.Epoch, serving: true);
        registry.UnitHeartbeat(one.Node, one.Epoch, [new UnitReport(7, UnitReport.Sim, grant)]);
        string all = Retry();
        Check(
            all
                == "two/character-release,one/character-die,one/character-arrive,two/character-drop",
            "the body goes to the unit's owner: " + all
        );
        Report(one, 20, false);
        Report(two, 21, true);
        Check(
            registry.CharacterUnitOf(502) is { Node: "one", Transit: false },
            "the source's copy no longer takes the row"
        );
        all = Retry();
        Check(
            all == "two/character-release,one/character-die,two/character-drop",
            "another node has the body, only the death goes there: " + all
        );
        // SE-3007: the unit docked on the target before the follow looked: the body goes there all the same.
        registry.RegroupUnits(
            "one",
            one.Epoch,
            new UnitRegroup([RegroupPart(3, 0, 100, 1)], [new UnitRegroupEnd(7, grant)])
        );
        Check(registry.UnitOwner(7) == null, "the unit ended");
        string Follow(string source, string target)
        {
            asked.Clear();
            object follow = Activator.CreateInstance(
                typeof(DirectGateway).GetNestedType("CharacterFollow", BindingFlags.NonPublic)!,
                502UL,
                source,
                target,
                7L,
                grant,
                DateTime.UtcNow,
                false
            )!;
            ((Task)bed.Call("FollowBody", follow)!).Wait(10_000);
            return string.Join(",", asked);
        }
        all = Follow("two", "one");
        Check(
            all.StartsWith("two/character-release") && all.EndsWith("two/character-drop"),
            "the follow of a unit that docked on the target goes on: " + all
        );
        all = Follow("one", "two");
        Check(all == "", "a unit that ended on the source leaves the body there: " + all);

        // The unit moved on while the client's follow still ran: the newest of the calls runs next.
        registry.CreateUnit(8, "two");
        registry.CreateUnit(9, "one");
        object Next(string source, string target, long unit, long epoch) =>
            Activator.CreateInstance(
                typeof(DirectGateway).GetNestedType("CharacterFollow", BindingFlags.NonPublic)!,
                502UL,
                source,
                target,
                unit,
                epoch,
                DateTime.UtcNow,
                false
            )!;
        using var release = new ManualResetEventSlim();
        Func<string, (int, string)?> answer = bed.Answer;
        bed.Answer = route =>
        {
            if (route.StartsWith("one/character-release"))
                release.Wait(5000);
            return answer(route);
        };
        asked.Clear();
        bool Start(object follow) =>
            (bool)
                bed.Call(
                    "StartFollow",
                    follow,
                    Delegate.CreateDelegate(
                        typeof(DirectGateway)
                            .GetMethod(
                                "StartFollow",
                                BindingFlags.NonPublic | BindingFlags.Instance
                            )!
                            .GetParameters()[1]
                            .ParameterType,
                        bed.Gateway,
                        "FollowBody"
                    ),
                    true
                )!;
        Check(Start(Next("one", "two", 8, 1)), "a follow starts");
        Check(!Start(Next("one", "two", 8, 1)), "its repeated call is not another follow");
        Check(Start(Next("two", "one", 9, 1)), "a follow of another unit is remembered");
        Check(Start(Next("two", "one", 9, 1)), "and so is a newer one");
        release.Set();
        Check(SpinWait.SpinUntil(() => follows.Count == 0, 5000), "both end");
        all = string.Join(",", asked.Where(x => x.EndsWith("release")));
        Check(
            all == "one/character-release,two/character-release",
            "one follow after the other: " + all
        );

        // The target died before the follow began, and the source has the unit back: the follow ends all the same.
        asked.Clear();
        Check(Start(Next("one", "gone", 9, 0)), "a follow to a node that is gone starts");
        Check(SpinWait.SpinUntil(() => follows.Count == 0, 5000), "and ends");
        Check(asked.IsEmpty, "the body stays where it is: " + string.Join(",", asked));
    }

    /// <summary>SE-3135: a source that doesn't drop its copy in time fails the follow, which costs the player its
    /// connection, only while the client is still on the source.</summary>
    private static void TestLateDrop()
    {
        using var bed = new UnitsOnlyGatewayBed();
        bed.Answer = route =>
            route.StartsWith("two/character-drop") ? (500, "the game thread is busy") : null;
        object follow = Activator.CreateInstance(
            typeof(DirectGateway).GetNestedType("CharacterFollow", BindingFlags.NonPublic)!,
            502UL,
            "two",
            "one",
            7L,
            2L,
            DateTime.UtcNow,
            false
        )!;
        NodeRegistration two = bed.Registry.Nodes().Single(x => x.Node == "two");
        bool Fails(bool switched) =>
            ((Task)bed.Call("DropCopy", follow, two, switched)!)
                .ContinueWith(x => x.IsFaulted)
                .Result;
        if (Fails(switched: true) || !Fails(switched: false))
            throw new InvalidOperationException(
                "late-drop: a failed drop fails the follow before the switch, and only then"
            );
    }

    /// <summary>SE-3167: the client left while its follow ran and is back already. The follow of the old session neither
    /// switches nor ends the new one, and the body still arrives.</summary>
    private static void TestFollowEndsWithSession()
    {
        const BindingFlags flags =
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
        string Follow(bool released, bool leftBefore, out object? reason)
        {
            using var bed = new UnitsOnlyGatewayBed();
            var clients = (System.Collections.IDictionary)bed.Field("_clients")!;
            object old = clients[501UL]!;
            object next = Activator.CreateInstance(
                old.GetType(),
                flags,
                null,
                [501UL, IPEndPoint.Parse(bed.Registry.Nodes().First().Endpoint), null],
                null
            )!;
            Type channel = typeof(DirectGateway)
                .Assembly.GetTypes()
                .First(x => !x.IsAbstract && x.IsSubclassOf(typeof(ClientChannel)));
            old.GetType()
                .GetField("Client", flags)!
                .SetValue(
                    old,
                    System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(channel)
                );
            var asked = new System.Collections.Concurrent.ConcurrentQueue<string>();
            bed.KeepView = () =>
            {
                if (leftBefore)
                    clients.Remove(501UL);
                return (200, "{\"keeps\":true}");
            };
            bed.Answer = route =>
            {
                asked.Enqueue(route.Split('?')[0]);
                if (!route.StartsWith("two/character-release"))
                    return (200, "{}");
                if (route.Contains("online=true") == leftBefore)
                    return (500, "{}");
                clients[501UL] = next;
                return released
                    ? (200, "{\"state\":\"view\",\"body\":\"Ym9keQ==\",\"death\":null}")
                    : (500, "{}");
            };
            bed.Registry.CreateUnit(7, "one");
            object follow = Activator.CreateInstance(
                typeof(DirectGateway).GetNestedType("CharacterFollow", BindingFlags.NonPublic)!,
                501UL,
                "two",
                "one",
                7L,
                0L,
                DateTime.UtcNow,
                false
            )!;
            ((Task)bed.Call("FollowBody", follow)!).Wait(10_000);
            reason = next.GetType().GetField("DisconnectReason", flags)!.GetValue(next);
            return string.Join(",", asked);
        }
        string all = Follow(released: true, leftBefore: false, out object? reason);
        if (
            all != "two/character-release,one/character-arrive,two/character-drop"
            || reason != null
        )
            throw new InvalidOperationException(
                $"follow-ends-with-session: only the body moves, not {all}, new session: {reason}"
            );
        all = Follow(released: false, leftBefore: false, out reason);
        if (all != "two/character-release" || reason != null)
            throw new InvalidOperationException(
                $"follow-ends-with-session: a failure leaves the new session alone: {all}, {reason}"
            );
        all = Follow(released: true, leftBefore: true, out reason);
        if (all != "two/character-release,one/character-arrive,two/character-drop")
            throw new InvalidOperationException(
                $"follow-ends-with-session: gone before the target answered, the body goes as an offline one: {all}"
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
                registry.Heartbeat(row.Node, row.Epoch, serving: true);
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

    /// <summary>SE-3431: a node that still builds the ship answers a body's arrival later than any other call may take, and
    /// the Gateway waits for it. The other calls keep their limit.</summary>
    private static void TestLateArrival()
    {
        using var bed = new UnitsOnlyGatewayBed();
        bed.Answer = _ =>
        {
            Thread.Sleep(900);
            return (200, "{\"state\":\"view\"}");
        };
        ((HttpClient)bed.Field("_http")!).Timeout = TimeSpan.FromMilliseconds(300);
        NodeRegistration one = bed.Registry.Nodes().Single(x => x.Node == "one");
        foreach (
            (string route, string body, bool waits) in new[]
            {
                ("character-arrive?client=501", "body", true),
                ("character-arrive?client=501&saved=1", "body", true),
                ("character-bind?client=501", "view", true),
                ("character-bind?client=501", "", false),
                ("character-drop?client=501", "", false),
                ("adopt-ready?client=501", "view", false),
            }
        )
        {
            bool answered = true;
            try
            {
                ((Task)bed.Call("PostNode", one, route, body)!).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                answered = false;
            }
            if (answered != waits)
                throw new InvalidOperationException(
                    $"late-arrival: {route} with \"{body}\" {(answered ? "waited for" : "gave up on")} a late answer"
                );
        }
        // A node that fell silent, or whose epoch is over, isn't waited for.
        foreach (string end in new[] { "silent", "closed" })
        {
            using var other = new UnitsOnlyGatewayBed(TimeSpan.FromSeconds(1));
            other.Answer = _ =>
            {
                Thread.Sleep(5000);
                return (200, "{}");
            };
            ((HttpClient)other.Field("_http")!).Timeout = TimeSpan.FromMilliseconds(300);
            NodeRegistration gone = other.Registry.Nodes().Single(x => x.Node == "one");
            other.Registry.Heartbeat(gone.Node, gone.Epoch, serving: true);
            var call = (Task)other.Call("PostNode", gone, "character-arrive?client=501", "body")!;
            var waited = System.Diagnostics.Stopwatch.StartNew();
            // While it is heard from, it is waited for.
            while (!call.IsCompleted && waited.ElapsedMilliseconds < 2000)
            {
                other.Registry.Heartbeat(gone.Node, gone.Epoch, serving: true);
                Thread.Sleep(100);
            }
            bool early = call.IsCompleted;
            if (end == "closed")
                other.Registry.CloseNode(gone.Node, gone.Epoch);
            int limit = end == "closed" ? 800 : 2000;
            if (early || !SpinWait.SpinUntil(() => call.IsCompleted, limit))
                throw new InvalidOperationException(
                    $"late-arrival: {(early ? "gave up on a node that was heard from" : $"still waits for a {end} node")}"
                );
            if (call.Exception?.InnerException is not TimeoutException)
                throw new InvalidOperationException($"late-arrival, {end}: {call.Exception}");
        }
        // The node holds an arrival for 20 s.
        if (DirectGateway.ArrivalTimeout < TimeSpan.FromSeconds(25))
            throw new InvalidOperationException(
                $"late-arrival: the Gateway gives up after {DirectGateway.ArrivalTimeout}"
            );
    }

    /// <summary>SE-3445: a body that waits for the grids around it keeps its receiver while another node comes to have the
    /// fewest units, so it waits for flip.readyWaitSeconds once. A receiver that retires or serves no more is replaced, and the
    /// hot spare a rotation put in the node's place goes first.
    /// </summary>
    private static void TestRetiringBodyReceiver()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("retiring-body-receiver: " + what);
        }
        const BindingFlags flags =
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
        using var bed = new UnitsOnlyGatewayBed();
        var asked = new System.Collections.Concurrent.ConcurrentQueue<string>();
        bed.Answer = route =>
        {
            asked.Enqueue(route.Split('?')[0]);
            return (409, "{}");
        };
        GatewayRegistry registry = bed.Registry;
        NodeRegistration one = registry.Nodes().Single(x => x.Node == "one");
        NodeRegistration three = registry.RegisterNode(
            Join("three", "127.0.0.1:28482", Guid.NewGuid()) with
            {
                ControlEndpoint = one.ControlEndpoint!.Replace("/one", "/three"),
            }
        );
        registry.Heartbeat(three.Node, three.Epoch, serving: true);
        bed.Gateway.TestNodeRegions = new[] { "one", "two", "three" }.ToDictionary(
            x => x,
            _ => GatewayOptions.HomeRegion
        );
        // Client 501 is connected and ready; its body stands alone on "two". Both receivers say what they lack, and no
        // list was made for the body yet: it waits.
        object session = ((System.Collections.IDictionary)bed.Field("_clients")!)[501UL]!;
        FieldInfo channel = session.GetType().GetField("Client", flags)!;
        channel.SetValue(
            session,
            System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
                typeof(DirectClientChannel)
            )
        );
        session.GetType().GetField("WorldReady", flags)!.SetValue(session, true);
        var lacked = (System.Collections.Concurrent.ConcurrentDictionary<
            string,
            (long, DirectGateway.LackedGrids)
        >)
            bed.Field("_lackedGrids")!;
        foreach (NodeRegistration node in new[] { one, three })
            lacked[node.Node] = (node.Epoch, new(0, []));
        registry.BeginRetiring(["two"], "rotation");

        MethodInfo drain = typeof(DirectGateway).GetMethod("DrainBodiesAlone", flags)!;
        var follows = (System.Collections.ICollection)bed.Field("_characterFollows")!;
        void Drain(string[] serving, params string[] retiring)
        {
            Array[] each = [.. serving.Select(bed.Served)];
            Array reports = Array.CreateInstance(
                each[0].GetType().GetElementType()!,
                serving.Length
            );
            for (int i = 0; i < each.Length; i++)
                reports.SetValue(each[i].GetValue(0), i);
            drain.Invoke(bed.Gateway, [registry, reports, new HashSet<string>(retiring)]);
            Check(SpinWait.SpinUntil(() => follows.Count == 0, 5000), "the move ends");
        }
        object Waiting() =>
            ((System.Collections.IDictionary)bed.Field("_bodiesToCome")!)[501UL]
            ?? throw new InvalidOperationException("retiring-body-receiver: the body waits");
        string Receiver() =>
            (string)Waiting().GetType().GetField("Receiver", flags)!.GetValue(Waiting())!;
        FieldInfo since = typeof(DirectGateway)
            .GetNestedType("BodyToCome", BindingFlags.NonPublic)!
            .GetField("Since", flags)!;
        void Age(int seconds) =>
            since.SetValue(Waiting(), (long)since.GetValue(Waiting())! - seconds * 1000L);

        string[] both = ["one", "three"];
        registry.CreateUnit(9601, "three");
        Drain(both, "two");
        Check(Receiver() == "one", "the node with the fewest units is the receiver");
        Age(20);
        registry.CreateUnit(9602, "one");
        registry.CreateUnit(9603, "one");
        Drain(both, "two");
        Check(Receiver() == "one", "it stays the receiver when another node has fewer units");
        Check(asked.IsEmpty, "the body still waits: " + string.Join(",", asked));

        Drain(both, "two", "one");
        Check(Receiver() == "three", "a receiver that retires is replaced");
        registry.CreateUnit(9604, "three");
        registry.CreateUnit(9605, "three");
        Drain(both, "two");
        Check(Receiver() == "three", "and the new one stays");
        Drain(["one"], "two");
        Check(Receiver() == "one", "a receiver that serves no more is replaced");

        Age(20);
        registry.CreateUnit(9606, "one");
        registry.CreateUnit(9607, "one");
        Drain(both, "two");
        Age(11);
        Drain(both, "two");
        Check(
            asked.Any(x => x.StartsWith("one/")) && !asked.Any(x => x.StartsWith("three/")),
            "31 s after the wait began the body is sent to its receiver: " + string.Join(",", asked)
        );

        // The hot spare that a rotation put in the node's place goes first: a body that got another receiver while the
        // spare was missing from a pass, as after a Gateway restart, goes to the spare again, where the units go.
        foreach (string waits in new[] { "_bodiesToCome", "_bodySendAsked" })
            ((System.Collections.IDictionary)bed.Field(waits)!).Clear();
        object state = typeof(GatewayRegistry).GetField("_state", flags)!.GetValue(registry)!;
        state
            .GetType()
            .GetProperty("ManagedRotation", flags)!
            .SetValue(
                state,
                new ManagedRecycle(
                    "two",
                    registry.Nodes().Single(x => x.Node == "two").Epoch,
                    "three",
                    DateTimeOffset.UtcNow
                )
            );
        Drain(both, "two");
        Check(Receiver() == "three", "the rotation's spare is the receiver");
        Drain(["one"], "two");
        Check(Receiver() == "one", "a spare that doesn't serve is replaced");
        Drain(both, "two");
        Check(Receiver() == "three", "the body goes to the spare again when it serves");
    }

    /// <summary>SE-3032: an online body's target is woken before the source lets go of anything, and a target that
    /// can't be woken still gets the body.</summary>
    private static void TestCharacterHopWakes()
    {
        foreach (int status in new[] { 200, 404 })
        {
            using var bed = new UnitsOnlyGatewayBed();
            var asked = new System.Collections.Concurrent.ConcurrentQueue<string>();
            bed.Answer = route =>
            {
                asked.Enqueue(route.Split('?')[0]);
                return route.StartsWith("one/character-wake") ? (status, "{}")
                    : route.StartsWith("two/character-hop") ? (409, "{}")
                    : (200, "{}");
            };
            object hop = Activator.CreateInstance(
                typeof(DirectGateway).GetNestedType("CharacterFollow", BindingFlags.NonPublic)!,
                501UL,
                "two",
                "one",
                7L,
                -1L,
                DateTime.UtcNow,
                false
            )!;
            ((Task)bed.Call("FollowBody", hop)!).Wait(10_000);
            string all = string.Join(",", asked);
            if (all != "one/character-wake,two/character-hop")
                throw new InvalidOperationException(
                    $"character-hop-wakes: the wake answered {status}: {all}"
                );
        }
    }

    /// <summary>SE-2974: a node that refuses a hop has changed nothing, so the player keeps the session. A hop that
    /// fails otherwise still ends in a reconnect.</summary>
    private static void TestCharacterHopRefused()
    {
        (int Posts, int Reconnects) Hop(int status, string source = "one", string target = "two")
        {
            using var bed = new UnitsOnlyGatewayBed();
            int posts = 0;
            bed.Answer = route =>
            {
                Interlocked.Increment(ref posts);
                return route.StartsWith(source + "/character-hop") && !route.Contains("cancel=true")
                    ? (status, "{\"hop\":false}")
                    : (200, "{}");
            };
            // Client 501's session is on "two": by default the hop before took it and its body there from "one".
            object hop = Activator.CreateInstance(
                typeof(DirectGateway).GetNestedType("CharacterFollow", BindingFlags.NonPublic)!,
                501UL,
                source,
                target,
                7L,
                -1L,
                DateTime.UtcNow,
                false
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
        // SE-2985: a repeat of a finished hop that fails in any other way.
        var repeated = Hop(500);
        if (repeated.Reconnects != 0)
            throw new InvalidOperationException(
                $"character-hop-refused: the session is on the target already: {repeated}"
            );
        var failed = Hop(500, "two", "one");
        if (failed.Reconnects != 1)
            throw new InvalidOperationException(
                $"character-hop-refused: a hop that failed must reconnect: {failed}"
            );
    }
}
