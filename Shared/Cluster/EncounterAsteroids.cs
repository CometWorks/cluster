using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using VRage;
using VRage.Utils;

namespace ClusterPlugin;

internal static class EncounterAsteroids
{
    private const string Channel = "mes-asteroids";
    private const string Slot = "CometWorks.Cluster.MesAsteroids.v1";
    private static readonly ConcurrentQueue<string> Incoming = new();
    private static readonly Dictionary<long, (EncounterRock Rock, Action<long> Spawn)> Pending =
        new();
    private static readonly Dictionary<long, MyVoxelMap> Installed = new();
    private static readonly Dictionary<long, long> ByGrid = new();
    private static readonly Queue<EncounterRock> Work = new();
    private static volatile Dictionary<long, EncounterRock> active;
    private static volatile string snapshot = "null";
    private static Task<string> saving;
    private static volatile Task<Dictionary<long, EncounterRock>> reading;
    private static volatile string latest;
    private static string path;
    private static EncounterManifest manifest;
    private static long retryAt,
        sendAt;
    private static bool dirty;
    private static EncounterRock building,
        ready;
    private static long checkAt;

    internal static void Install()
    {
        if (!ClusterRuntime.IsClustered)
            return;
        if (ClusterRuntime.IsWorldAuthority)
        {
            string root = Environment.GetEnvironmentVariable("CLUSTER_DATA_ROOT");
            path = Path.Combine(
                string.IsNullOrWhiteSpace(root) ? AppContext.BaseDirectory : root,
                "cluster",
                "voxel",
                "mes-asteroids.json"
            );
            GlobalStateChannel.RegisterAuthorityHandler(
                Channel,
                (_, payload) => Incoming.Enqueue(payload)
            );
        }
        else
        {
            AppDomain.CurrentDomain.SetData(
                Slot,
                (Func<string, double, double, double, Action<long>, bool>)Request
            );
            AppDomain.CurrentDomain.SetData(Slot + ".Remove", (Action<long>)Remove);
            AppDomain.CurrentDomain.SetData(Slot + ".Bind", (Action<long, long>)Bind);
            AppDomain.CurrentDomain.SetData(Slot + ".Despawn", (Func<long, bool>)Despawn);
            GlobalStateChannel.RegisterReplicaHandler(Channel, Receive);
        }
        GlobalStateChannel.RegisterSnapshot(Channel, () => snapshot, Receive);
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static bool Request(string prefab, double x, double y, double z, Action<long> spawn)
    {
        if (active == null || Pending.Count >= 32 || !ClusterRuntime.IsServing)
            return false;
        long id = MyEntityIdentifier.AllocateId(MyEntityIdentifier.ID_OBJECT_TYPE.ASTEROID);
        Pending.Add(id, (new(id, prefab, x, y, z, Now + EncounterManifest.Lifetime), spawn));
        sendAt = 0;
        return true;
    }

    private static void Bind(long id, long grid)
    {
        if (active == null || !active.TryGetValue(id, out var rock) || Pending.ContainsKey(id))
            return;
        ByGrid[grid] = id;
        Pending[id] = (rock with { GridId = grid }, null);
        sendAt = 0;
    }

    private static bool Despawn(long grid)
    {
        if (!ByGrid.TryGetValue(grid, out long id))
            return false;
        Remove(id);
        return true;
    }

    internal static void Swept(MyCubeGrid grid)
    {
        if (Despawn(grid.EntityId))
            return;
        if (
            Installed.Count != 0
            && AppDomain.CurrentDomain.GetData(Slot + ".Sweep") is Action<MyCubeGrid> cleanup
        )
            cleanup(grid);
    }

    private static void Remove(long id)
    {
        Pending[id] = (new(id, null, 0, 0, 0, 0), null);
        sendAt = 0;
    }

    private static void Send(long tick)
    {
        if (Pending.Count == 0 || tick < sendAt)
            return;
        sendAt = tick + 2000;
        foreach (var (rock, _) in Pending.Values.ToArray())
        {
            if (!rock.Remove && rock.GridId == 0 && rock.Expires <= Now)
            {
                MyLog.Default.WriteLineAndConsole(
                    $"[ClusterPlugin] MES spawn timed out: {rock.Name}"
                );
                Remove(rock.Id);
                continue;
            }
            GlobalStateChannel.SendRequest(Channel, JsonSerializer.Serialize(rock));
        }
    }

    // One writer. A failed disk write leaves the previous snapshot published and the batch dirty.
    private static string Commit()
    {
        bool initial = manifest == null;
        manifest ??= EncounterManifest.Load(path);
        long now = Now;
        for (int i = 0; i < 64 && Incoming.TryDequeue(out var payload); i++)
        {
            var row = JsonSerializer.Deserialize<EncounterRock>(payload);
            if (row != null)
                dirty |= manifest.Apply(row, now);
        }
        if (!dirty)
            return initial ? manifest.Snapshot() : null;
        manifest.Save(path, now);
        string result = manifest.Snapshot();
        dirty = false;
        return result;
    }

    private static void Publish(long tick)
    {
        if (saving != null)
        {
            if (!saving.IsCompleted)
                return;
            if (saving.IsFaulted)
            {
                MyLog.Default.WriteLineAndConsole(
                    "[ClusterPlugin] MES manifest failed: " + saving.Exception
                );
                retryAt = tick + 10000;
            }
            else if (saving.Result is string payload)
            {
                snapshot = payload;
                Receive(payload);
                GlobalStateChannel.Publish(Channel, payload);
            }
            saving = null;
        }
        if (tick >= retryAt && (manifest == null || dirty || !Incoming.IsEmpty))
            saving = Task.Run(Commit);
    }

    private static void Receive(string payload)
    {
        latest = payload;
    }

    internal static bool Loading(Func<string, bool> loaded) =>
        active is { } current && current.Values.Any(r => !loaded(r.Name));

    internal static bool Settled(Func<string, bool> loaded)
    {
        var current = active;
        return !ClusterRuntime.IsClustered
            || (
                current != null
                && latest == null
                && reading == null
                && GlobalStateChannel.SnapshotReceived(Channel)
                && current.Values.All(r => loaded(r.Name))
            );
    }

    internal static void Update()
    {
        if (!ClusterRuntime.IsClustered || MySession.Static?.Ready != true)
            return;
        long tick = Environment.TickCount64;
        if (ClusterRuntime.IsWorldAuthority)
            Publish(tick);
        else
            Send(tick);
        if (!ReadSnapshot())
            return;
        if (tick >= checkAt && CloseOne(tick))
            return;
        // MES can submit a large prefab. Give it a separate update from voxel registration.
        if (ready != null)
        {
            var rock = ready;
            ready = null;
            if (
                active.ContainsKey(rock.Id)
                && Installed.TryGetValue(rock.Id, out var map)
                && !map.MarkedForClose
                && !map.Closed
            )
                Spawn(rock);
            return;
        }
        Materialize();
    }

    private static bool ReadSnapshot()
    {
        if (reading is { IsCompleted: true })
        {
            if (reading.IsFaulted)
                MyLog.Default.WriteLineAndConsole(
                    "[ClusterPlugin] MES snapshot failed: " + reading.Exception
                );
            else if (latest == null)
            {
                active = reading.Result;
                Work.Clear();
                ByGrid.Clear();
                foreach (var row in active.Values)
                {
                    if (row.GridId != 0)
                        ByGrid[row.GridId] = row.Id;
                    if (!Installed.ContainsKey(row.Id) && row.Id != building?.Id)
                        Work.Enqueue(row);
                }
                foreach (var (row, _) in Pending.Values.ToArray())
                {
                    bool exists = active.TryGetValue(row.Id, out var current);
                    if (
                        row.Remove && !exists
                        || row.GridId != 0 && (!exists || current.GridId != 0)
                    )
                        Pending.Remove(row.Id);
                    else if (row.GridId != 0)
                        ByGrid[row.GridId] = row.Id;
                }
            }
            reading = null;
        }
        if (reading != null || latest == null)
            return active != null && reading == null;
        var payload = Interlocked.Exchange(ref latest, null);
        if (payload == "null")
        {
            // The new authority is still reading its manifest. Keep installed rocks
            // until it publishes a definite list, including an empty one.
            active = null;
            return false;
        }
        reading = Task.Run(() =>
            JsonSerializer.Deserialize<EncounterRock[]>(payload).ToDictionary(r => r.Id)
        );
        return false;
    }

    private static bool CloseOne(long tick)
    {
        checkAt = tick + 1000;
        foreach (var (id, map) in Installed)
        {
            if (active.ContainsKey(id) && !map.MarkedForClose && !map.Closed)
                continue;
            Installed.Remove(id);
            if (!map.MarkedForClose && !map.Closed)
                map.Close();
            VoxelJournalService.Instance.ForgetEncounter(map.StorageName);
            if (active.TryGetValue(id, out var missing))
                Work.Enqueue(missing);
            checkAt = 0;
            return true;
        }
        return false;
    }

    private static void Materialize()
    {
        if (building == null && !Work.TryDequeue(out building))
            return;
        var rock = building;
        bool wanted = active.ContainsKey(rock.Id);
        if (!VoxelJournalService.Instance.PollEncounter(rock, wanted, out var added))
            return;
        building = null;
        if (!wanted)
            return;
        if (added == null)
        {
            Work.Enqueue(rock);
            return;
        }
        Installed.Add(rock.Id, added);
        if (Pending.ContainsKey(rock.Id))
            ready = rock;
    }

    private static void Spawn(EncounterRock rock)
    {
        if (Pending.TryGetValue(rock.Id, out var request) && request.Spawn != null)
        {
            if (rock.Expires <= Now || !ClusterRuntime.IsServing)
            {
                Remove(rock.Id);
                return;
            }
            Pending.Remove(rock.Id);
            try
            {
                request.Spawn(rock.Id);
            }
            catch (Exception e)
            {
                MyLog.Default.WriteLineAndConsole("[ClusterPlugin] MES prefab failed: " + e);
                Remove(rock.Id);
            }
        }
    }
}
