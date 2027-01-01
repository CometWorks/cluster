// The node's reports leave out a record they can't write and keep the others, and one failing report service
// doesn't stop the ones after it.
//
//   dotnet run -- [ClusterNode.dll] [DedicatedServer64]
//
// Build ClusterNodePlugin (Release) first. It runs no game: only the codecs of the built plugin.
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;

const BindingFlags Any =
    BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
string repo = Path.GetFullPath(Path.Combine(Source(), "../../.."));
string plugin =
    args.Length > 0
        ? Path.GetFullPath(args[0])
        : Path.Combine(repo, "ClusterNodePlugin/bin/Release/net10.0/ClusterNode.dll");
string game =
    args.Length > 1
        ? args[1]
        : home + "/.steam/steam/steamapps/common/SpaceEngineersDedicatedServer/DedicatedServer64";
string[] folders = [Path.GetDirectoryName(plugin), game];
AssemblyLoadContext.Default.Resolving += (context, name) =>
    folders
        .Select(folder => Path.Combine(folder, name.Name + ".dll"))
        .Where(File.Exists)
        .Select(context.LoadFromAssemblyPath)
        .FirstOrDefault();
Assembly cluster = AssemblyLoadContext.Default.LoadFromAssemblyPath(plugin);
Assembly math = AssemblyLoadContext.Default.LoadFromAssemblyPath(
    Path.Combine(game, "VRage.Math.dll")
);
int failures = 0;
double[] bad = [double.NaN, double.PositiveInfinity, double.NegativeInfinity];

Test(
    "positions: a player without a finite position is left out, the others stay",
    () =>
    {
        Type type = Cluster("ClusterPlayerPosition");
        var players = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(type));
        foreach (double x in bad.Append(1).Append(2))
            players.Add(
                Activator.CreateInstance(type, (long)players.Count + 1, 1UL, 1L, x, 0.0, 0.0)
            );
        var json = (string)
            Cluster("PositionRegistryCodec").GetMethod("Write", Any).Invoke(null, [players]);
        return JsonDocument.Parse(json).RootElement.GetProperty("Players").GetArrayLength() == 2;
    }
);

foreach (double number in bad)
{
    object vector = Activator.CreateInstance(math.GetType("VRageMath.Vector3D"), number, 0.0, 0.0);
    object small = Activator.CreateInstance(
        math.GetType("VRageMath.Vector3"),
        (float)number,
        0f,
        0f
    );
    foreach (object data in new[] { vector, small, new[] { number }, new[] { (float)number } })
        Test(
            $"script message: {data.GetType().Name} with {number} is refused",
            () => !Encodes(data)
        );
}
Test(
    "script message: finite vectors and arrays still go",
    () =>
        Encodes(Activator.CreateInstance(math.GetType("VRageMath.Vector3D"), 1.0, 2.0, 3.0))
        && Encodes(new[] { 1.0, 2.0 })
);

Test(
    "safe zones: a zone at no finite place is reported without one",
    () =>
    {
        Type type = Cluster("SafeZoneLedgerService").GetNestedType("Zone", Any);
        object zone = Activator.CreateInstance(type, 1L, 2L, 3L, null, null, null);
        object center = Activator.CreateInstance(
            math.GetType("VRageMath.Vector3D"),
            double.NaN,
            0.0,
            0.0
        );
        string json = JsonSerializer.Serialize(
            type.GetMethod("At", Any).Invoke(zone, [center]),
            type
        );
        return json == """{"i":1,"o":2,"b":3}""";
    }
);

Test(
    "a failing report service doesn't stop the update",
    () =>
    {
        MethodInfo guarded = Cluster("ClusterRuntime").GetMethod("Guarded", Any);
        int runs = 0;
        for (int i = 0; i < 3; i++)
            guarded.Invoke(
                null,
                [
                    "test",
                    (Action)(
                        () =>
                        {
                            runs++;
                            throw new ArgumentException("a number that can't be written");
                        }
                    ),
                ]
            );
        return runs == 3;
    }
);

Console.WriteLine(failures == 0 ? "PASS" : $"FAIL ({failures})");
return failures == 0 ? 0 : 1;

static string Source([CallerFilePath] string path = "") => path;

Type Cluster(string name)
{
    Type[] types;
    try
    {
        types = cluster.GetTypes();
    }
    catch (ReflectionTypeLoadException exception)
    {
        // Types that need the loader's or a plugin's assemblies; the ones used here don't
        types = exception.Types;
    }
    return types.Single(type => type?.Name == name && !type.IsNested);
}

bool Encodes(object data) =>
    (bool)Cluster("IgcDeliveryCodec").GetMethod("TryEncode", Any).Invoke(null, [data, null, null]);

void Test(string what, Func<bool> body)
{
    string problem = null;
    try
    {
        if (!body())
            problem = "wrong result";
    }
    catch (Exception exception)
    {
        problem = (exception.InnerException ?? exception).GetType().Name;
    }
    Console.WriteLine(
        (problem == null ? "ok   " : "FAIL ") + what + (problem == null ? "" : ": " + problem)
    );
    if (problem != null)
        failures++;
}
