using System;
using System.Collections.Generic;
using System.Reflection;
using Sandbox.Game.Entities;
using Sandbox.Game.EntityComponents.Interfaces;
using SpaceEngineers.Game.SessionComponents;
using VRage;
using VRage.Game;
using VRage.ObjectBuilders.Private;
using VRageMath;
using MyGridStorageRequestResult = Sandbox.ModAPI.MyGridStorageRequestResult;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// SE-2466: the vanilla ship storage terminal must not store a grid that a handover or a drain froze. The tee
    /// already carries it on, and vanilla closes the stored grid here, so it would be in the storage and in the world.
    /// Runs <see cref="ShipStorageService.Storing"/>, the StoreRequest.Dispatch prefix, on a grid of its own: it lets
    /// the store run while the grid is not frozen and refuses it, telling the caller, while it is. KNOWN POSITIVE:
    /// without the prefix (the code before SE-2466) nothing refuses the frozen grid's store. Runs on the game thread;
    /// the grid is never added to the scene and is closed again.
    /// </summary>
    private static void ShipStorageFrozen()
    {
        Exception failure = null;
        using var done = new System.Threading.ManualResetEventSlim();
        Sandbox.MySandboxGame.Static.Invoke(
            () =>
            {
                try
                {
                    ShipStorageFrozenOnGameThread();
                }
                catch (Exception error)
                {
                    failure = error;
                }
                finally
                {
                    done.Set();
                }
            },
            "self-test ship-storage-frozen"
        );
        if (!done.Wait(TimeSpan.FromSeconds(30)))
            throw new InvalidOperationException(
                "ship-storage-frozen: the game thread did not run the section within 30 s"
            );
        if (failure != null)
            throw failure;
    }

    private static void ShipStorageFrozenOnGameThread()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("ship-storage-frozen: " + message);
        }
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Small;
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            new Vector3D(0, 0, -1e7),
            Vector3.Forward,
            Vector3.Up
        );
        builder.CubeBlocks.Add(
            new MyObjectBuilder_CubeBlock { SubtypeName = "SmallBlockArmorBlock" }
        );
        var grid = (MyCubeGrid)MyEntities.CreateFromObjectBuilder(builder, fadeIn: false);
        Check(grid != null, "the grid was not created");
        var heard = new List<MyGridStorageRequestResult>();
        var request = new MyGridsStorageSessionComponent.StoreRequest(
            DispatchProxy.Create<IMyGridStorageProxy, NoCaller>(),
            null,
            heard.Add
        )
        {
            GridToStore = grid,
            Name = "self-test",
        };
        Guid transfer = Guid.NewGuid();
        try
        {
            Check(
                ShipStorageService.Storing(request) && heard.Count == 0,
                "the store of a grid that is not frozen was refused"
            );
            ClusterRuntime.MarkFrozen(grid.EntityId, transfer);
            Check(!ShipStorageService.Storing(request), "the store of a frozen grid went on");
            Check(
                heard.Count == 1 && heard[0] == MyGridStorageRequestResult.UnspecifiedStorageIssue,
                "the caller did not hear the refusal: " + string.Join(",", heard)
            );
        }
        finally
        {
            ClusterRuntime.ClearFrozen(grid.EntityId, transfer);
            grid.Close();
        }
    }

    /// <summary>A ship storage terminal that answers every call with nothing.</summary>
    public class NoCaller : DispatchProxy
    {
        protected override object Invoke(MethodInfo method, object[] args) =>
            method.ReturnType.IsValueType && method.ReturnType != typeof(void)
                ? Activator.CreateInstance(method.ReturnType)
                : null;
    }
}
