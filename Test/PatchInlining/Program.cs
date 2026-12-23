#nullable enable
using System.Diagnostics.Tracing;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.RegularExpressions;

// usage: PatchInlining PLUGIN.dll DIR...
// Patches the game assemblies in DIR (searched with their subfolders) the way the plugin does at start, listens to
// what the JIT builds into Harmony's copies, and fails when the last copy of a method has another patched method
// built in: the patch of that one never runs from there. No game is started.
if (args.Length < 2)
{
    Console.WriteLine("usage: PatchInlining PLUGIN.dll DIR...");
    return 2;
}
string plugin = Path.GetFullPath(args[0]);
Dictionary<string, string> files = new();
foreach (string dir in args.Skip(1).Prepend(Path.GetDirectoryName(plugin)!))
foreach (string file in Directory.EnumerateFiles(dir, "*.dll", SearchOption.AllDirectories))
    files.TryAdd(Path.GetFileNameWithoutExtension(file), file);
AssemblyLoadContext.Default.Resolving += (context, name) =>
    files.TryGetValue(name.Name!, out string? file) ? context.LoadFromAssemblyPath(file) : null;

using Inlinings inlinings = new();
Assembly assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(plugin);
Assembly harmonyLib = AssemblyLoadContext.Default.LoadFromAssemblyName(new("0Harmony"));
Type harmonyType = harmonyLib.GetType("HarmonyLib.Harmony", true)!;
object harmony = Activator.CreateInstance(harmonyType, "PatchInlining")!;
Type loggerType = assembly.GetType("Shared.Logging.IPluginLogger", true)!;
object logger = typeof(DispatchProxy)
    .GetMethod(nameof(DispatchProxy.Create), 2, Type.EmptyTypes)!
    .MakeGenericMethod(loggerType, typeof(Log))
    .Invoke(null, null)!;
bool patched = (bool)
    assembly
        .GetType("Shared.Patches.PatchHelpers", true)!
        .GetMethod("HarmonyPatchAll")!
        .Invoke(null, [logger, harmony])!;
if (!patched)
{
    Console.WriteLine("FAIL the plugin did not patch the game");
    return 1;
}
var targets = (
    (IEnumerable<MethodBase>)harmonyType.GetMethod("GetPatchedMethods")!.Invoke(harmony, null)!
)
    .Select(method =>
        (
            Name: $"{method.DeclaringType!.FullName}.{method.Name}",
            Shape: string.Concat(
                method.GetParameters().Select(x => x.ParameterType.IsArray ? "a" : ".")
            )
        )
    )
    .ToHashSet();

// The runtime hands its events over on a thread of its own.
for (int before = -1; before != inlinings.Count; Thread.Sleep(1000))
    before = inlinings.Count;

int copies = 0,
    skipped = 0;
foreach (var copy in inlinings.All().GroupBy(x => x.Method))
{
    copies++;
    int last = copy.Max(x => x.Copy);
    foreach (
        var inlined in copy.Where(x => x.Copy == last).Select(x => (x.Inlined, x.Shape)).Distinct()
    )
        if (targets.Contains(inlined))
        {
            skipped++;
            Console.WriteLine($"FAIL {copy.Key.Name} has the unpatched {inlined.Inlined} built in");
        }
}

// Without any event the check would pass without having looked.
bool seen = copies > targets.Count / 2;
Console.WriteLine(
    $"{(skipped == 0 && seen ? "PASS" : "FAIL")} {targets.Count} patched methods, {copies} copies seen, {skipped} patches skipped"
);
return skipped == 0 && seen ? 0 : 1;

public class Log : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.ReturnType == typeof(bool))
            return true;
        if (method.Name is "Critical" or "Error" or "Info")
            Console.WriteLine(
                $"{method.Name}: {string.Join(" ", args!.Select(x => x is object[] data ? string.Join(", ", data) : x))}"
            );
        return null;
    }
}

internal sealed class Inlinings : EventListener
{
    private const EventKeywords JitTracing = (EventKeywords)0x1000;
    private readonly List<(
        (string Name, string Signature) Method,
        int Copy,
        string Inlined,
        string Shape
    )> m_all = [];

    public int Count
    {
        get
        {
            lock (m_all)
                return m_all.Count;
        }
    }

    public List<(
        (string Name, string Signature) Method,
        int Copy,
        string Inlined,
        string Shape
    )> All()
    {
        lock (m_all)
            return [.. m_all];
    }

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(source, EventLevel.Verbose, JitTracing);
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        // A refused inlining counts as well: without it a last copy with nothing built in would go unseen, and the
        // one before it be taken for the last.
        bool built = e.EventName?.StartsWith("MethodJitInliningSucceeded") == true;
        if (!built && e.EventName?.StartsWith("MethodJitInliningFailed") != true)
            return;
        string Field(string name) => e.Payload![e.PayloadNames!.IndexOf(name)]!.ToString()!;
        Match copy = Regex.Match(Field("MethodBeingCompiledName"), @"^(.*)_Patch(\d+)$");
        if (!copy.Success)
            return;
        var method = (copy.Groups[1].Value, Field("MethodBeingCompiledNameSignature"));
        string inlined = !built ? "" : $"{Field("InlineeNamespace")}.{Field("InlineeName")}";
        string shape = !built ? "" : Shape(Field("InlineeNameSignature"));
        lock (m_all)
            m_all.Add((method, int.Parse(copy.Groups[2].Value), inlined, shape));
    }

    /// <summary>One letter for each parameter, "a" for an array: tells the game's overloads apart. The signature reads
    /// like "instance bool  (int64,class List`1&lt;A,B&gt;)".</summary>
    private static string Shape(string signature)
    {
        string list = signature[(signature.IndexOf('(') + 1)..^1].Trim();
        if (list == "")
            return "";
        int depth = 0;
        string separated = string.Concat(
            list.Select(c =>
            {
                depth +=
                    c is '<' or '(' ? 1
                    : c is '>' or ')' ? -1
                    : 0;
                return c == ',' && depth == 0 ? '\n' : c;
            })
        );
        return string.Concat(
            separated.Split('\n').Select(x => x.TrimEnd().EndsWith("[]") ? "a" : ".")
        );
    }
}
