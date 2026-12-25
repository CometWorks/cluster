using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Shared.Patches;
using VRage.Game;
using VRage.ObjectBuilders;
using VRage.Utils;

// SE-3155: the offline credit of two units that load at once asks for the text of the same definition ids on two threads.
// With the game's own cache one of them ends up waiting for itself. "game" as the argument runs the check without the
// patch, which has to fail; without an argument the patch is applied and every thread has to come back.

string dedicated64 = typeof(DefinitionIdTextChecks)
    .Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
    .First(a => a.Key == "Dedicated64Dir")
    .Value;
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    string path = Path.Combine(dedicated64, new AssemblyName(e.Name).Name + ".dll");
    return File.Exists(path) ? Assembly.LoadFrom(path) : null;
};
return DefinitionIdTextChecks.Run(args.Length > 0 && args[0] == "game");

static class DefinitionIdTextChecks
{
    const int Threads = 8;
    const int Ids = 20_000;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Run(bool game)
    {
        MyDefinitionId ore = new(typeof(MyObjectBuilder_Ore), MyStringHash.GetOrCompute("Iron"));
        MyDefinitionId bare = new(typeof(MyObjectBuilder_Ore));
        string[] before = [Text(ore), Text(bare), Text(default(MyDefinitionId))];
        if (!game)
            new Harmony("check").CreateClassProcessor(typeof(MyDefinitionIdPatch)).Patch();
        if (
            !game
            && AccessTools.Field(typeof(MyDefinitionId), "m_cacheFast").GetValue(null) == null
        )
            return Fail("the patch installed no cache");
        MyDefinitionId.DropToStringCache(); // as the game does when it unloads the definitions
        string[] after = [Text(ore), Text(bare), Text(default(MyDefinitionId))];
        Console.WriteLine("texts: " + string.Join(", ", after));
        if (!before.SequenceEqual(after))
            return Fail("the texts differ from the game's: " + string.Join(", ", before));

        object[] ids = Enumerable
            .Range(0, Ids)
            .Select(i =>
                (object)
                    new MyDefinitionId(
                        typeof(MyObjectBuilder_Ore),
                        MyStringHash.GetOrCompute("t" + i)
                    )
            )
            .ToArray();
        int failed = 0;
        using Barrier start = new(Threads);
        Thread[] threads = Enumerable
            .Range(0, Threads)
            .Select(_ => new Thread(() =>
            {
                start.SignalAndWait();
                for (int i = 0; i < Ids; i++)
                    try
                    {
                        if (ids[i].ToString() != "MyObjectBuilder_Ore/t" + i)
                            Interlocked.Increment(ref failed);
                    }
                    catch (ArgumentException)
                    {
                        Interlocked.Increment(ref failed);
                    }
            })
            {
                IsBackground = true,
            })
            .ToArray();
        foreach (Thread thread in threads)
            thread.Start();
        DateTime end = DateTime.UtcNow.AddSeconds(15);
        int stuck = threads.Count(thread =>
            !thread.Join(TimeSpan.FromSeconds(Math.Max(0, (end - DateTime.UtcNow).TotalSeconds)))
        );
        if (stuck > 0 || failed > 0)
            return Fail(
                stuck + " of " + Threads + " threads never came back, " + failed + " wrong texts"
            );
        Console.WriteLine("PASS: " + Threads + " threads read " + Ids + " new ids each");
        return 0;
    }

    static string Text(object id) => id.ToString();

    static int Fail(string why)
    {
        Console.WriteLine("FAIL: " + why);
        return 1;
    }
}
