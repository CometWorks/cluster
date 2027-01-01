using System;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.GameSystems.Conveyors;
using VRage.Game.Components;
using VRage.Game.Components.Interfaces;

namespace Shared.Patches;

/// <summary>
/// SE-3440: a closing grid drops the event handlers of its blocks in one pass.
///
/// Every block listens to the components of its grid (<c>MyHierarchyComponentBase.Parent</c>), and every block with a
/// conveyor port to the power of the grid's conveyor system (<c>MyMultilineConveyorEndpoint</c>). When the grid closes,
/// each block removes its own handler, and each removal copies the list of all the others. For a base of 32,010
/// blocks that was about half of the 5 s its close took, in one frame.
///
/// The blocks close with the grid, so none of them needs these events any more. Their own removals still run and find
/// nothing. Handlers of others (the grid's own systems, mods) stay.
/// </summary>
[HarmonyPatch(typeof(MyCubeGrid), "BeforeDelete")]
public static class GridCloseHandlersPatch
{
    private static readonly AccessTools.FieldRef<
        MyEntityComponentContainer,
        Action<Type, IMyEntityComponentBase>
    > Added = AccessTools.FieldRefAccess<
        MyEntityComponentContainer,
        Action<Type, IMyEntityComponentBase>
    >("ComponentAdded");

    private static readonly AccessTools.FieldRef<
        MyEntityComponentContainer,
        Action<Type, IMyEntityComponentBase>
    > Removed = AccessTools.FieldRefAccess<
        MyEntityComponentContainer,
        Action<Type, IMyEntityComponentBase>
    >("ComponentRemoved");

    private static readonly AccessTools.FieldRef<MyResourceSinkComponent, Action> PoweredChanged =
        AccessTools.FieldRefAccess<MyResourceSinkComponent, Action>("IsPoweredChanged");

    [HarmonyPrefix]
    private static void Prefix(MyCubeGrid __instance)
    {
        DropChildren(__instance.Components);
        if (__instance.GridSystems?.ConveyorSystem?.ResourceSink is { } sink)
        {
            ref Action handlers = ref PoweredChanged(sink);
            handlers = Without(handlers, target => target is MyMultilineConveyorEndpoint);
        }
    }

    /// <summary>Takes the handlers of the entity's children out of its component events.</summary>
    internal static void DropChildren(IMyEntityComponentContainer components)
    {
        MyEntityComponentContainer container = (MyEntityComponentContainer)components;
        bool IsChild(object target) =>
            target is MyHierarchyComponentBase child && child.Container != container;
        ref var added = ref Added(container);
        added = Without(added, IsChild);
        ref var removed = ref Removed(container);
        removed = Without(removed, IsChild);
    }

    /// <summary>How many handlers the two component events have, for the self-test.</summary>
    internal static int Handlers(IMyEntityComponentContainer container) =>
        (Added((MyEntityComponentContainer)container)?.GetInvocationList().Length ?? 0)
        + (Removed((MyEntityComponentContainer)container)?.GetInvocationList().Length ?? 0);

    internal static T Without<T>(T handlers, Predicate<object> goes)
        where T : Delegate =>
        handlers == null
            ? null
            : (T)
                Delegate.Combine(
                    Array.FindAll(handlers.GetInvocationList(), one => !goes(one.Target))
                );
}
