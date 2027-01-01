using System;
using System.Diagnostics;
using System.IO;
using Sandbox.Engine.Voxels;
using Sandbox.Game.Entities;
using Sandbox.Game.Gui;
using Sandbox.Game.World;
using VRage;
using VRageMath;

namespace ClusterPlugin;

internal sealed partial class VoxelJournalService
{
    private readonly StorageBuilds encounterBuilds = new("MES asteroid");
    private BaseState encounterBase;

    internal void ForgetEncounter(string name)
    {
        m_storages.TryRemove(name, out _);
        m_drained.TryRemove(name, out _);
    }

    private MyStorageBase LoadEncounter(EncounterRock rock, BaseState basis)
    {
        if (basis == null)
            return MyGuiScreenDebugSpawnMenu.CreatePredefinedDataStorage(rock.Prefab, null);
        if (!Path.IsPathFullyQualified(basis.Path) || !File.Exists(basis.Path))
        {
            string local = FetchBase(rock.Name, basis, canFallback: false);
            if (local == null)
                return null;
            basis = basis with { Path = local };
        }
        return LoadBase(rock.Name, basis);
    }

    // Only the entity registration runs on the game thread. A retirement or
    // compaction while the worker was loading invalidates its result.
    internal bool PollEncounter(EncounterRock rock, bool wanted, out MyVoxelMap added)
    {
        added = null;
        string name = rock.Name;
        m_bases.TryGetValue(name, out var basis);
        if (!encounterBuilds.IsBuilding(name))
        {
            if (!wanted)
                return true;
            // A closing instance can occupy the ID until the next entity removal pass.
            if (MyEntityIdentifier.ExistsById(rock.Id))
                return true;
            encounterBase = basis;
        }
        var storage = encounterBuilds.Poll(name, () => LoadEncounter(rock, basis));
        if (storage == null)
            return !encounterBuilds.IsBuilding(name);
        if (!wanted || basis != encounterBase)
        {
            storage.Close();
            return true;
        }
        var matrix = MatrixD.CreateWorld(
            new Vector3D(rock.X, rock.Y, rock.Z),
            Vector3D.Forward,
            Vector3D.Up
        );
        long start = Stopwatch.GetTimestamp();
        added = MyWorldGenerator.AddVoxelMap(
            name,
            storage,
            matrix,
            rock.Id,
            lazyPhysics: true,
            useVoxelOffset: false
        );
        if (added == null)
        {
            storage.Close();
            return true;
        }
        added.Save = true;
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Console.WriteLine(
            $"[ClusterPlugin] MES asteroid installed name={name} id={rock.Id} register_ms={ms:F3}"
        );
        if (basis != null)
        {
            m_appliedInstance[name] = new WeakReference<MyVoxelBase>(added);
            m_applied[name] = basis.TailSequence;
        }
        return true;
    }
}
