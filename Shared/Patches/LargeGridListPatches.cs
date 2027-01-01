using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Sandbox.Game.EntityComponents;
using VRage.Game.Components;
using VRage.Game.Components.Interfaces;

namespace Shared.Patches;

/// <summary>
/// SE-3440: a parent deletes its children from the last to the first, and each takes itself out of the parent's list
/// with a search from the front. In a grid with tens of thousands of blocks that is most of the list, every time. The
/// search from the back finds the same child at once.
/// </summary>
[HarmonyPatch(typeof(MyHierarchyComponentBase), nameof(MyHierarchyComponentBase.RemoveByJN))]
public static class HierarchyRemoveChildPatch
{
    [HarmonyPrefix]
    private static bool Prefix(
        List<MyHierarchyComponentBase> ___m_children,
        HashSet<MyHierarchyComponentBase> ___m_childrenNeedingWorldMatrix,
        MyHierarchyComponentBase childHierarchy
    )
    {
        int index = ___m_children.LastIndexOf(childHierarchy);
        if (index >= 0)
            ___m_children.RemoveAt(index);
        ___m_childrenNeedingWorldMatrix.Remove(childHierarchy);
        return false;
    }
}

/// <summary>
/// SE-3440: a power distributor that gets a consumer looks for a source in the same block (a battery is both), and asks
/// every source it has for its consumer. That lookup runs once per consumer and source whenever a grid enters the world or
/// changes its group. A component is in one container only, so a source in another block can't have this consumer.
/// </summary>
[HarmonyPatch(typeof(MyResourceDistributorComponent), "AddSinkLazy")]
public static class SinkSourcePairPatch
{
    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> Transpiler(
        IEnumerable<CodeInstruction> instructions,
        MethodBase original
    )
    {
        List<CodeInstruction> il = new List<CodeInstruction>(instructions);
        int at = il.IndexOfSingle(
            original,
            "Container.Get<MyResourceSinkComponent>",
            ci =>
                ci.operand is MethodInfo { Name: "Get", IsGenericMethod: true } method
                && method.GetGenericArguments()[0] == typeof(MyResourceSinkComponent)
        );
        // The source's container is on the stack; the consumer is the first argument.
        il[at].opcode = OpCodes.Call;
        il[at].operand = AccessTools.Method(typeof(SinkSourcePairPatch), nameof(SinkOf));
        il.Insert(at, new CodeInstruction(OpCodes.Ldarg_1).MoveLabelsFrom(il[at]));
        return il;
    }

    public static MyResourceSinkComponent SinkOf(
        IMyComponentContainer source,
        MyResourceSinkComponent sink
    ) => source == sink.Container ? source.Get<MyResourceSinkComponent>() : null;
}
