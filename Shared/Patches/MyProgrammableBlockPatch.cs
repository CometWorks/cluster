using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using ClusterPlugin;
using HarmonyLib;
using Sandbox.Game.Entities.Blocks;
using Sandbox.ModAPI;
using Sandbox.ModAPI.Ingame;
using Shared.Tools;

namespace Shared.Patches;

/// <summary>
/// ProgrammableBlockMigrationPatch.
/// </summary>
[HarmonyPatch(typeof(MyProgrammableBlock))]
public static class MyProgrammableBlockPatch
{
    // The block whose script this thread makes. The program's Me may be another plugin's proxy of it.
    [ThreadStatic]
    private static MyProgrammableBlock creating;

    /// <summary>Transpiler call site: eagerly prepare the transferred PB's IGC context.</summary>
    public static void PrepareProgram(MyProgrammableBlock block, IMyGridProgram program)
    {
        creating = block;
        MyProgrammableBlockSeams.ClusterPrepareProgram?.Invoke(block, program);
    }

    /// <summary>
    /// Eagerly create the transferred PB's IGC context before its constructor so IGC.Me and
    /// constructor-driven Update10 setup use the preserved EntityId. Inserted right after the single
    /// <c>m_instance.IGC_ContextGetter = ...</c> assignment and before the sandboxed constructor call.
    /// A null callback preserves the original lazy IGC context exactly.
    /// </summary>
    [HarmonyTranspiler]
    [HarmonyPatch(
        "CreateInstance",
        new[] { typeof(Assembly), typeof(IEnumerable<string>), typeof(string) }
    )]
    private static IEnumerable<CodeInstruction> CreateInstanceTranspiler(
        IEnumerable<CodeInstruction> instructions,
        MethodBase original
    )
    {
        var il = instructions.ToList();
        var instance =
            AccessTools.Field(typeof(MyProgrammableBlock), "m_instance")
            ?? throw new CodeInstructionNotFound("MyProgrammableBlock.m_instance not found");
        var prepare = AccessTools.Method(typeof(MyProgrammableBlockPatch), nameof(PrepareProgram));

        var setters = il.FindAllIndex(ci =>
            (ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call)
            && ci.operand is MethodInfo mi
            && mi.Name == "set_IGC_ContextGetter"
        );
        if (setters.Count != 1)
            throw new CodeInstructionNotFound(
                $"{original.Name}: expected exactly one IGC_ContextGetter assignment, found {setters.Count}"
            );

        il.InsertRange(
            setters[0] + 1,
            new[]
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldfld, instance),
                new CodeInstruction(OpCodes.Call, prepare),
            }
        );
        return il;
    }

    /// <summary>Call site in the constructor lambda: the script's constructor, unless its memory was restored.</summary>
    public static object Construct(MethodBase constructor, object program, object[] arguments) =>
        creating is { } block
        && program is IMyGridProgram instance
        && MyProgrammableBlockSeams.ClusterRestoreProgram?.Invoke(block, instance) == true
            ? null
            : constructor.Invoke(program, arguments);

    [HarmonyPrefix]
    [HarmonyPatch("Recompile")]
    private static void RecompilePrefix(MyProgrammableBlock __instance, bool instantiate)
    {
        if (instantiate)
            MyProgrammableBlockSeams.ClusterRecompiled?.Invoke(__instance);
    }

    [HarmonyPostfix]
    [HarmonyPatch("Closing")]
    private static void ClosingPostfix(MyProgrammableBlock __instance) =>
        MyProgrammableBlockSeams.ClusterClosed?.Invoke(__instance);
}

/// <summary>SE-3050: CreateInstance runs the script's constructor in a lambda, inside the script sandbox. The call goes
/// through <see cref="MyProgrammableBlockPatch.Construct"/>.</summary>
[HarmonyPatch]
public static class MyProgrammableBlockConstructorPatch
{
    private static bool Invokes(CodeInstruction ci) =>
        ci.operand is MethodInfo { Name: "Invoke" } method
        && method.DeclaringType == typeof(MethodBase)
        && method.GetParameters().Length == 2;

    [HarmonyTargetMethod]
    private static MethodBase Target()
    {
        var found = typeof(MyProgrammableBlock)
            .GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public)
            .SelectMany(type => type.GetMethods(AccessTools.allDeclared))
            .Where(method =>
                method.Name.StartsWith("<CreateInstance>")
                && PatchProcessor.GetOriginalInstructions(method).Any(Invokes)
            )
            .ToList();
        return found.Count == 1
            ? found[0]
            : throw new CodeInstructionNotFound(
                $"MyProgrammableBlock.CreateInstance: expected one constructor lambda, found {found.Count}"
            );
    }

    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> Transpiler(
        IEnumerable<CodeInstruction> instructions
    )
    {
        var construct = AccessTools.Method(
            typeof(MyProgrammableBlockPatch),
            nameof(MyProgrammableBlockPatch.Construct)
        );
        foreach (var ci in instructions)
        {
            if (Invokes(ci))
            {
                ci.opcode = OpCodes.Call;
                ci.operand = construct;
            }
            yield return ci;
        }
    }
}
