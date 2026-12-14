using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Sandbox;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using SpaceEngineers.Game.SessionComponents;
using VRage.ObjectBuilders.Private;
using static ClusterPlugin.ShipStorageRecord;
using MyGridStorageRequestResult = Sandbox.ModAPI.MyGridStorageRequestResult;

namespace ClusterPlugin;

/// <summary>
/// SE-2200: a store and a retrieval without the game thread waiting for the World Authority. With wa.asyncCommands
/// the vanilla request is held: a store keeps its grids in the world and the player hears nothing until the WA has
/// the ship, then vanilla closes the grids and reports success; a retrieval takes the ship and fetches its blueprint
/// on the WA outbox, then runs vanilla's retrieval on the game thread. The outcomes stay those of the blocking path.
/// </summary>
internal static partial class ShipStorageService
{
    // Game thread: grids of stores the WA has not answered yet; a second store of one of them is refused.
    private static readonly HashSet<long> HeldGrids = new HashSet<long>();

    [ThreadStatic]
    private static bool s_resuming;

    /// <summary>Takes the store's grids and its conclusion out of vanilla's queues and sends the Store from the outbox.</summary>
    private static void HoldStore(
        MyGridsStorageSessionComponent storage,
        MyGridsStorageSessionComponent.StoreRequest request,
        Guid id,
        Ship ship,
        long[] origins
    )
    {
        // Dispatch runs one request per tick and the closes of the tick before ran already, so the queue is this store's.
        MyCubeGrid[] grids = storage.m_gridsToClose.ToArray();
        storage.m_gridsToClose.Clear();
        Unconclude(storage, request);
        if (origins.Any(HeldGrids.Contains))
        {
            storage.m_storedGridsData.Remove(id);
            request.Notify(MyGridStorageRequestResult.UnspecifiedStorageIssue);
            Console.WriteLine(
                "[ClusterPlugin] ship storage store refused id="
                    + id
                    + ": a store of these grids is in flight"
            );
            return;
        }
        foreach (long grid in origins)
            HeldGrids.Add(grid);
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        void Finish(Exception refusal) =>
            MySandboxGame.Static?.Invoke(
                () => FinishStore(storage, request, id, ship, grids, origins, refusal, started),
                "ClusterPlugin ship storage store"
            );
        WaOutbox.Command(
            Subsystem,
            JsonSerializer.Serialize(new Request("Store", id, ship)),
            _ => Finish(null),
            Finish
        );
    }

    private static void FinishStore(
        MyGridsStorageSessionComponent storage,
        MyGridsStorageSessionComponent.StoreRequest request,
        Guid id,
        Ship ship,
        MyCubeGrid[] grids,
        long[] origins,
        Exception refusal,
        long started
    )
    {
        foreach (long grid in origins)
            HeldGrids.Remove(grid);
        long ms =
            (System.Diagnostics.Stopwatch.GetTimestamp() - started)
            * 1000
            / System.Diagnostics.Stopwatch.Frequency;
        if (refusal != null)
        {
            storage.m_storedGridsData.Remove(id);
            request.Notify(MyGridStorageRequestResult.UnspecifiedStorageIssue);
            Console.WriteLine(
                "[ClusterPlugin] ship storage store refused id="
                    + id
                    + ": "
                    + SecretRedactor.Redact(refusal.Message)
            );
            return;
        }
        // A grid that left this node meanwhile (a handover, a delete) would be stored and still exist: undo the store.
        if (
            grids.Any(grid =>
                grid.Closed
                || grid.MarkedForClose
                || MyEntities.GetEntityById(grid.EntityId) != grid
            )
        )
        {
            storage.m_storedGridsData.Remove(id);
            Send(new Request("Unstore", id));
            request.Notify(MyGridStorageRequestResult.UnspecifiedStorageIssue);
            Console.WriteLine(
                "[ClusterPlugin] ship storage store undone id="
                    + id
                    + ": its grids left this node meanwhile"
            );
            return;
        }
        foreach (MyCubeGrid grid in grids)
            storage.m_gridsToClose.Enqueue(grid);
        storage.m_requestsToConclude.Enqueue(request);
        Console.WriteLine(
            "[ClusterPlugin] ship storage stored id="
                + id
                + " owner="
                + ship.Owner
                + " grids="
                + string.Join(",", origins)
                + " blueprint="
                + ship.Blueprint.Length
                + " async_ms="
                + ms
        );
    }

    private static void Unconclude(
        MyGridsStorageSessionComponent storage,
        MyGridsStorageSessionComponent.StoreRequest request
    )
    {
        var others = storage.m_requestsToConclude.Where(other => other != request).ToArray();
        storage.m_requestsToConclude.Clear();
        foreach (var other in others)
            storage.m_requestsToConclude.Enqueue(other);
    }

    /// <summary>
    /// The take and the blueprint fetch from the outbox, then vanilla's retrieval on the game thread. False while held:
    /// the prefix skips vanilla's Dispatch, which runs again later with <see cref="s_resuming"/> set.
    /// </summary>
    private static bool HoldRetrieve(
        MyGridsStorageSessionComponent.RetrieveRequest request,
        bool ordered
    )
    {
        Guid id = request.Id,
            take = Guid.NewGuid(),
            operation = Guid.NewGuid();
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        WaOutbox.Enqueue(
            Subsystem,
            () =>
            {
                bool taken = false;
                string blueprint = null;
                Exception failure = null;
                try
                {
                    WaOutbox.Answer(
                        Subsystem,
                        () =>
                            Lost(() =>
                                Command(
                                    new Request("Take", id, Take: take, Ordered: ordered),
                                    operation
                                )
                            )
                    );
                    taken = true;
                    blueprint = WaOutbox.Answer(
                        Subsystem,
                        () =>
                            Lost(() =>
                                GlobalStateChannel.SendCommand(
                                    BlueprintSubsystem,
                                    id.ToString(),
                                    CommandTimeoutMilliseconds
                                )
                            )
                    );
                }
                catch (Exception error)
                {
                    failure = error;
                }
                MySandboxGame.Static?.Invoke(
                    () => FinishRetrieve(request, id, take, taken, blueprint, failure, started),
                    "ClusterPlugin ship storage retrieve"
                );
            }
        );
        return false;
    }

    private static string Lost(Func<string> send)
    {
        try
        {
            return send();
        }
        catch (Exception error) when (IsLostAnswer(error))
        {
            throw new TimeoutException(error.Message, error);
        }
    }

    private static void FinishRetrieve(
        MyGridsStorageSessionComponent.RetrieveRequest request,
        Guid id,
        Guid take,
        bool taken,
        string blueprint,
        Exception failure,
        long started
    )
    {
        if (failure == null)
            try
            {
                MyGridStorageHelper.Instance.Delete(id);
                File.WriteAllBytes(SbcPath(id), Unpack(blueprint));
                if (
                    !MyObjectBuilderSerializerKeen.SerializeXML(
                        Path.Combine(MySession.Static.CurrentPath, "gs-" + id + "-detail.sbc"),
                        false,
                        request.Data.SavedGridDetails
                    )
                )
                    throw new IOException("the grid details did not serialize");
            }
            catch (Exception error)
            {
                failure = error;
            }
        if (failure != null)
        {
            Console.WriteLine(
                "[ClusterPlugin] ship storage "
                    + (taken ? "fetch failed" : "take refused")
                    + " id="
                    + id
                    + ": "
                    + SecretRedactor.Redact(failure.Message)
            );
            if (taken)
                Finish(id, take, consumed: false);
            request.Notify(
                !taken && failure.Message.Contains(NotStored)
                    ? MyGridStorageRequestResult.GridNotFound
                    : MyGridStorageRequestResult.UnspecifiedStorageIssue
            );
            return;
        }
        Takes[id] = take;
        Console.WriteLine(
            "[ClusterPlugin] ship storage taken id="
                + id
                + " async_ms="
                + (System.Diagnostics.Stopwatch.GetTimestamp() - started)
                    * 1000
                    / System.Diagnostics.Stopwatch.Frequency
        );
        MyGridsStorageSessionComponent storage =
            MySession.Static?.GetComponent<MyGridsStorageSessionComponent>();
        s_resuming = true;
        try
        {
            request.Dispatch(storage);
        }
        finally
        {
            s_resuming = false;
        }
    }
}
