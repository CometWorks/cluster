using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using ClusterPlugin;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Game.Entities.Blocks;
using Sandbox.ModAPI.Ingame;

// SE-3050: compiles Script.cs twice, as two nodes do. The first copy runs, its memory goes into the second, and both
// must return the same lines from there on. Also: memory that can't be carried is refused, and a restore that fails
// leaves an instance the constructor can run on.

string dedicated64 = typeof(ScriptMemoryChecks)
    .Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
    .First(a => a.Key == "Dedicated64Dir")
    .Value;
AppDomain.CurrentDomain.AssemblyResolve += (_, e) =>
{
    string path = Path.Combine(dedicated64, new AssemblyName(e.Name).Name + ".dll");
    return File.Exists(path) ? Assembly.LoadFrom(path) : null;
};
return ScriptMemoryChecks.Run(dedicated64);

static class ScriptMemoryChecks
{
    static int failed;
    static int compiled;
    static string folder;

    static void Check(string name, bool ok, string detail = "")
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + name + (ok ? "" : ": " + detail));
        if (!ok)
            failed++;
    }

    static Assembly Compile(string text)
    {
        string[] game =
        {
            "Sandbox.Common",
            "Sandbox.Game",
            "VRage",
            "VRage.Game",
            "VRage.Library",
            "VRage.Math",
            "VRage.Scripting",
        };
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))
            .Split(Path.PathSeparator)
            .Where(path =>
                Path.GetFileName(path) is { } file
                && (file.StartsWith("System.") || file == "netstandard.dll")
            )
            .Concat(new[] { typeof(object).Assembly.Location })
            .Concat(game.Select(name => Path.Combine(folder, name + ".dll")))
            .Distinct()
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path));
        var output = new MemoryStream();
        var result = CSharpCompilation
            .Create(
                "script" + compiled++,
                new[] { CSharpSyntaxTree.ParseText(text) },
                references,
                new CSharpCompilationOptions(
                    OutputKind.DynamicallyLinkedLibrary,
                    optimizationLevel: OptimizationLevel.Release
                )
            )
            .Emit(output);
        if (!result.Success)
            throw new Exception(
                string.Join(
                    "\n",
                    result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
                )
            );
        return Assembly.Load(output.ToArray());
    }

    static readonly MyProgrammableBlock Block = (MyProgrammableBlock)
        RuntimeHelpers.GetUninitializedObject(typeof(MyProgrammableBlock));

    sealed class RunInfo : IMyGridProgramRuntimeInfo
    {
        public TimeSpan TimeSinceLastRun => default;
        public double LastRunTimeMs => 0;
        public int MaxInstructionCount => 0;
        public int CurrentInstructionCount => 0;
        public int MaxCallChainDepth => 0;
        public int CurrentCallChainDepth => 0;
        public UpdateFrequency UpdateFrequency { get; set; }
        public long LifetimeTicks => 0;
    }

    static MyGridProgram Blank(string text)
    {
        var program = (MyGridProgram)
            RuntimeHelpers.GetUninitializedObject(Compile(text).GetType("Program"));
        var wired = (Sandbox.ModAPI.IMyGridProgram)program;
        wired.Me = Block;
        wired.Runtime = new RunInfo();
        return program;
    }

    static MyGridProgram Constructed(string text)
    {
        MyGridProgram program = Blank(text);
        program.GetType().GetConstructor(Type.EmptyTypes).Invoke(program, null);
        return program;
    }

    static string Step(MyGridProgram program) =>
        (string)program.GetType().GetMethod("Step").Invoke(program, null);

    static string Refusal(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (ScriptMemoryException error)
        {
            return error.Message;
        }
    }

    static string Small(string members) =>
        "using System; using System.Collections.Generic; using System.Linq; using Sandbox.ModAPI.Ingame;"
        + " public class Program : MyGridProgram { "
        + members
        + " public void Main() {} }";

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Run(string dedicated64)
    {
        folder = dedicated64;
        string text = new StreamReader(
            typeof(ScriptMemoryChecks).Assembly.GetManifestResourceStream("Script.cs")
        ).ReadToEnd();

        // Handed over at different points of its loops, and again from the copy.
        foreach (int steps in new[] { 0, 1, 4, 9, 40 })
        {
            MyGridProgram source = Constructed(text);
            for (int i = 0; i < steps; i++)
                Step(source);
            string difference = null;
            for (int hop = 0; hop < 2 && difference == null; hop++)
            {
                MyGridProgram target = Blank(text);
                ScriptMemoryCodec.Decode(Block, target, ScriptMemoryCodec.Encode(Block, source));
                for (int i = 0; i < 30 && difference == null; i++)
                {
                    string[] want = Step(source).Split('|'),
                        got = Step(target).Split('|');
                    for (int part = 0; part < want.Length && difference == null; part++)
                        if (want[part] != got[part])
                            difference =
                                $"hop {hop} step {i} part {part}: {want[part]} became {got[part]}";
                }
                source = target;
            }
            Check("goes on the same after " + steps + " steps", difference == null, difference);
        }

        {
            MyGridProgram source = Constructed(text);
            Step(source);
            ScriptMemoryCodec.Encode(Block, source);
            byte[] data = null;
            var clock = Stopwatch.StartNew();
            for (int i = 0; i < 20; i++)
                data = ScriptMemoryCodec.Encode(Block, source);
            Console.WriteLine(
                $"encode {clock.Elapsed.TotalMilliseconds / 20:F2} ms, {data.Length} bytes"
            );

            // Cut anywhere, a restore fails and leaves what the constructor needs.
            string fresh = Step(Constructed(text)).Split('|')[20];
            int broken = 0;
            for (int length = data.Length - 1; length > 0; length -= data.Length / 12)
            {
                MyGridProgram target = Blank(text);
                try
                {
                    ScriptMemoryCodec.Decode(Block, target, data.Take(length).ToArray());
                    broken++;
                }
                catch (Exception)
                {
                    target.GetType().GetConstructor(Type.EmptyTypes).Invoke(target, null);
                    if (Step(target).Split('|')[20] != fresh)
                        broken++;
                }
            }
            Check(
                "a failed restore leaves the constructor a clean instance",
                broken == 0,
                broken + " did not"
            );
        }

        foreach (
            string field in new[]
            {
                "System.Threading.Thread held = System.Threading.Thread.CurrentThread;",
                "System.Collections.Hashtable held = new System.Collections.Hashtable();",
                "ILookup<string, int> held = new[] { 1 }.ToLookup(x => \"\" + x);",
                "List<int[]> held = Enumerable.Range(0, 300000).Select(x => new int[1]).ToList();",
            }
        )
        {
            MyGridProgram source = Constructed(Small(field));
            string why = Refusal(() => ScriptMemoryCodec.Encode(Block, source));
            Check("refused: " + field.Split(' ')[0], why != null, "it was carried");
        }

        {
            MyGridProgram source = Constructed(Small("int a = 1;"));
            MyGridProgram target = Blank(Small("int b = 1; string c;"));
            byte[] data = ScriptMemoryCodec.Encode(Block, source);
            bool threw = false;
            try
            {
                ScriptMemoryCodec.Decode(Block, target, data);
            }
            catch (Exception)
            {
                threw = true;
            }
            Check("memory of another program is refused", threw);
        }

        Console.WriteLine(failed == 0 ? "ALL PASS" : failed + " FAILED");
        return failed == 0 ? 0 : 1;
    }
}
