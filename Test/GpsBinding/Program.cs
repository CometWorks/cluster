using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using ClusterPlugin;
using HarmonyLib;
using Sandbox.Game.Screens.Helpers;
using Sandbox.Game.World;
using VRage.Game.Entity;
using VRage.Utils;

// SE-2387: on the live cluster closing a global encounter grid or a drop container froze a node's game thread for up
// to 412 s, running tens of thousands of entity GPS OnClose handlers that each removed themselves from the same list.
// A node re-added every entity GPS on every GPS table from the World Authority, because the coordinates it holds
// follow the entity and the WA's do not. Each re-add bound the new MyGps twice (the Coords getter, then AddPlayerGps),
// and the delete of the next table unbound once. This check runs that cycle on a real MyEntity with the production
// ToGps and From of GpsAuthorityPatch, first without the fix (the known positive: one pair leaks per identity and
// table) and then with MyGpsPatch on, and checks that the snapshot comparison no longer sees the drift as a change.

string dedicated64 = typeof(GpsBindingChecks)
    .Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
    .First(a => a.Key == "Dedicated64Dir")
    .Value;
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    string path = Path.Combine(dedicated64, new AssemblyName(e.Name).Name + ".dll");
    return File.Exists(path) ? Assembly.LoadFrom(path) : null;
};
return GpsBindingChecks.Run();

static class GpsBindingChecks
{
    const int Identities = 50;
    const int Tables = 200;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Run()
    {
        MyUtils.MainThread = System.Threading.Thread.CurrentThread;
        // A bare session: new MyGps() reads MySession.Static.ElapsedPlayTime, and nothing else here needs one
        AccessTools
            .Field(typeof(MySession), "m_static")
            .SetValue(null, RuntimeHelpers.GetUninitializedObject(typeof(MySession)));
        bool ok = true;

        // 1. The fix: one handler per stored GPS, however many tables. Patched before any MyGps code compiles, as the
        // plugin is in the game: a caller compiled earlier may have inlined the unpatched SetEntity.
        var harmony = new Harmony("SE-2387.test");
        harmony
            .CreateClassProcessor(AccessTools.Inner(typeof(Shared.Patches.MyGpsPatch), "SetEntity"))
            .Patch();
        (int kept, double closeMs) = Cycle(1_000_001);
        bool fixedLeak = kept == Identities;
        Console.WriteLine(
            $"{(fixedLeak ? "PASS" : "FAIL")}: patched: {Identities} identities x {Tables} GPS tables leave {kept} OnClose handlers "
                + $"on the entity (expected {Identities}); its close took {closeMs:F2} ms"
        );
        ok &= fixedLeak;

        // 2. A GPS bound to another entity moves its binding
        MyEntity first = Entity(2_000_001),
            second = Entity(2_000_002);
        var moved = new MyGps { EntityId = first.EntityId };
        moved.SetEntity(first);
        moved.SetEntity(second);
        bool rebound = Handlers(first) == 0 && Handlers(second) == 1 && moved.Entity == second;
        Console.WriteLine(
            $"{(rebound ? "PASS" : "FAIL")}: rebinding to another entity leaves {Handlers(first)} handler(s) on the first, {Handlers(second)} on the second"
        );
        ok &= rebound;

        // 3. The known positive, unpatched: the bindings pile up and the close is slow
        harmony.UnpatchAll(harmony.Id);
        (int leaked, double leakedCloseMs) = Cycle(3_000_001);
        bool reproduced = leaked == Identities + Identities * Tables;
        Console.WriteLine(
            $"{(reproduced ? "PASS" : "FAIL")}: unpatched (the known positive): the same tables leave {leaked} OnClose handlers "
                + $"(expected {Identities} + {Identities * Tables}); its close took {leakedCloseMs:F1} ms"
        );
        ok &= reproduced;

        // 4. The snapshot comparison: an entity GPS whose coordinates drifted is not a change, anything else still is
        var wa = new GpsAuthorityEntry(
            7,
            42,
            "Strong Unknown Signal",
            "Strong Unknown Signal",
            "",
            1,
            2,
            3,
            true,
            true,
            true,
            0xFF00FF00u,
            123,
            true,
            false,
            0,
            false
        );
        var node = wa with { X = 501, Y = -77, Z = 9 };
        bool compared =
            wa.HeldAs(node)
            && !wa.HeldAs(node with { Name = "renamed" })
            && !wa.HeldAs(node with { Color = 1 })
            && !(wa with { EntityId = 0 }).HeldAs(node with { EntityId = 0 })
            && (wa with { EntityId = 0 }).HeldAs(wa with { EntityId = 0 });
        Console.WriteLine(
            $"{(compared ? "PASS" : "FAIL")}: a GPS table treats an entity GPS's coordinate drift as no change, and a rename, a colour or a plain GPS's move as one"
        );
        ok &= compared;
        Console.WriteLine(ok ? "PASS" : "FAIL");
        return ok ? 0 : 1;
    }

    /// <summary>
    /// The node's GPS table re-add, <see cref="Tables"/> times for every identity: delete (MyGps.Close in
    /// DeleteGpsLocal), ToGps, From in the Add seam prefix (reads Coords), AddPlayerGps (SetEntity). Returns the
    /// entity's OnClose handlers after the last table and the time its close took.
    /// </summary>
    static (int Handlers, double CloseMs) Cycle(long entityId)
    {
        MyEntity entity = Entity(entityId);
        MethodInfo toGps = AccessTools.Method(typeof(GpsAuthorityPatch), "ToGps");
        MethodInfo from = AccessTools.Method(
            typeof(GpsAuthorityPatch),
            "From",
            [typeof(MyGps), typeof(long), typeof(long)]
        );
        var held = new MyGps[Identities];
        for (int table = 0; table < Tables; table++)
        for (int identity = 0; identity < Identities; identity++)
        {
            held[identity]?.Close();
            var entry = new GpsAuthorityEntry(
                identity + 1,
                0,
                "Strong Unknown Signal",
                "Strong Unknown Signal",
                "",
                table,
                0,
                0,
                true,
                true,
                true,
                0xFF00FF00u,
                entityId,
                true,
                false,
                0,
                false
            );
            var gps = (MyGps)toGps.Invoke(null, [entry]);
            from.Invoke(null, [gps, entry.IdentityId, entityId]);
            gps.SetEntity(entity);
            held[identity] = gps;
        }
        int handlers = Handlers(entity);
        var watch = Stopwatch.StartNew();
        AccessTools.Method(typeof(MyEntity), "CallAndClearOnClose").Invoke(entity, null);
        return (handlers, watch.Elapsed.TotalMilliseconds);
    }

    static MyEntity Entity(long id) => new MyEntity(true) { EntityId = id };

    static int Handlers(MyEntity entity) =>
        ((Delegate)AccessTools.Field(typeof(MyEntity), "OnClose").GetValue(entity))
            ?.GetInvocationList()
            .Length ?? 0;
}
