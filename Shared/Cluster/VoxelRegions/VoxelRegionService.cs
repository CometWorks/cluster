using System;
using System.Collections.Generic;
using Sandbox.Engine.Multiplayer;
using Sandbox.Engine.Voxels;
using Sandbox.Game.Entities;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage;
using VRage.Game.ModAPI;
using VRage.Game.Voxels;
using VRage.ModAPI;
using VRage.Network;
using VRage.Voxels;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-2534: planets for clients that keep their own. A player inside a planet's storage box got the whole saved
/// storage (45.5 MiB for EarthLike on Octahedron) on the ordered reliable channel, and block placements queued
/// behind it for seconds. A client running OctahedronMod says Hello before its session is ready; this node then
/// marks its replication client (<see cref="Marker"/>) so <see cref="VoxelReplicableSerializePatch"/> sends its
/// planets without content, and the client keeps the planet it generated from the seed. Instead this service
/// tells the client the hash of each edited 16^3 region within range, and sends the regions it asks for within
/// a byte budget, nearest first. Clients without the mod keep the vanilla path.
/// </summary>
/// <remarks>
/// The marker lives in the client's cached voxel names, which a handover carries to the next node
/// (<see cref="ClientHandoverState.CachedVoxelNames"/>), so the target serves the client the same way without
/// another Hello. The live voxel broadcasts (cutouts, voxel hands, the journal's cutout relay) still reach the
/// client: they are small, and a region they leave different from this node is announced again with its new
/// hash. The protocol is in <see cref="VoxelRegionCodec"/>, a copy of the mod's.
/// </remarks>
internal static class VoxelRegionService
{
    /// <summary>Not a storage name: the game's own names have no control characters.</summary>
    internal const string Marker = "\u0001voxel-regions-v1";

    private const int SectorShift = 6; // 64 regions, 1 km
    private const double RetireMargin = 500;
    private const int MaxIndexEntries = 1000;
    private const int MaxDataBytes = 12 * 1024;
    private const int MaxQueued = 512;
    private const int HashesPerUpdate = 400;

    private sealed class PlanetIndex
    {
        public MyPlanet Planet;
        public readonly HashSet<long> Edited = new();
        public readonly Dictionary<long, HashSet<long>> Sectors = new();
        public readonly Dictionary<long, ulong> Hashes = new();
    }

    private sealed class Client
    {
        public readonly Dictionary<long, Dictionary<long, ulong>> Announced = new();
        public readonly Queue<(long Planet, long Key)> Requests = new();
        public double Tokens;
        public DateTime NextIndex;
        public long IndexEntries;
        public long Regions;
        public long Bytes;
        public DateTime NextReport;
    }

    private static readonly Dictionary<long, PlanetIndex> Planets = new();
    private static readonly Dictionary<ulong, Client> Clients = new();
    private static readonly HashSet<ulong> Waiting = new();

    /// <summary>Changed storage ranges; a storage may be written off the game thread.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentQueue<(
        long Planet,
        Vector3I Min,
        Vector3I Max
    )> Changes = new();
    private static readonly byte[] Content = new byte[VoxelRegionCodec.Voxels];
    private static readonly byte[] Material = new byte[VoxelRegionCodec.Voxels];
    private static readonly MyStorageData Sample = new(MyStorageDataTypeFlags.ContentAndMaterial);
    private static IMyMultiplayer multiplayer;
    private static DateTime lastUpdate;
    private static DateTime nextAdopt;
    private static int hashBudget;

    internal static long SkippedPlanets;

    private static bool Enabled => ClusterConfig.GetBool("voxelRegions.enabled");

    /// <summary>Game thread, from ClusterRuntime.Update (every 250 ms).</summary>
    public static void Update()
    {
        IMyMultiplayer current =
            MySession.Static != null && MyAPIGateway.Multiplayer?.IsServer == true && Enabled
                ? MyAPIGateway.Multiplayer
                : null;
        if (!ReferenceEquals(current, multiplayer))
        {
            multiplayer?.UnregisterSecureMessageHandler(VoxelRegionCodec.Channel, OnMessage);
            multiplayer = current;
            Clients.Clear();
            Waiting.Clear();
            foreach (PlanetIndex index in Planets.Values)
                index.Planet.RangeChanged -= OnRangeChanged;
            Planets.Clear();
            multiplayer?.RegisterSecureMessageHandler(VoxelRegionCodec.Channel, OnMessage);
        }
        if (
            multiplayer == null
            || MyMultiplayer.Static?.ReplicationLayer is not MyReplicationServer server
        )
            return;

        DateTime now = DateTime.UtcNow;
        double seconds =
            lastUpdate == default ? 0.25 : Math.Min(1, (now - lastUpdate).TotalSeconds);
        lastUpdate = now;
        hashBudget = HashesPerUpdate;
        double range = Range;
        int bytesPerSecond = ClusterConfig.GetInt("voxelRegions.bytesPerSecond");

        ApplyChanges();
        if (Waiting.Count > 0)
            foreach (ulong steamId in new List<ulong>(Waiting))
                if (Mark(server, steamId))
                    Waiting.Remove(steamId);
        // A client handed over from another node arrives with the marker in its carried cache
        if (now >= nextAdopt)
        {
            nextAdopt = now.AddSeconds(1);
            foreach ((Endpoint endpoint, MyClient state) in server.m_clientStates)
                if (Wants(state.m_clientCachedData) && !Clients.ContainsKey(endpoint.Id.Value))
                    Clients[endpoint.Id.Value] = new Client { Tokens = bytesPerSecond };
        }

        List<ulong> gone = null;
        foreach ((ulong steamId, Client client) in Clients)
        {
            if (
                !server.m_clientStates.TryGetValue(
                    new Endpoint(new EndpointId(steamId), 0),
                    out MyClient state
                )
            )
            {
                (gone ??= new()).Add(steamId);
                continue;
            }
            if (state.State?.Position is not Vector3D position)
                continue;
            client.Tokens = Math.Min(bytesPerSecond, client.Tokens + bytesPerSecond * seconds);
            if (now >= client.NextIndex)
            {
                client.NextIndex = now.AddSeconds(1);
                Announce(steamId, client, position, range);
            }
            Send(steamId, client);
            if (now >= client.NextReport && client.IndexEntries > 0)
            {
                client.NextReport = now.AddSeconds(30);
                Console.WriteLine(
                    $"[ClusterPlugin] voxel_regions client={steamId} announced={client.IndexEntries} regions={client.Regions} bytes={client.Bytes} queued={client.Requests.Count} skippedPlanets={SkippedPlanets}"
                );
            }
        }
        if (gone != null)
            foreach (ulong steamId in gone)
                Clients.Remove(steamId);
    }

    internal static double Range
    {
        get
        {
            int configured = ClusterConfig.GetInt("voxelRegions.range");
            return configured > 0 ? configured : MySession.Static?.Settings.SyncDistance ?? 3000;
        }
    }

    private static void OnMessage(ushort channel, byte[] data, ulong sender, bool fromServer)
    {
        if (fromServer || sender == 0 || data == null || data.Length < 2)
            return;
        try
        {
            if (data[0] == VoxelRegionCodec.Hello && data[1] >= 1)
                OnHello(sender);
            else if (data[0] == VoxelRegionCodec.Request && data.Length >= 11)
                OnRequest(sender, data);
        }
        catch (Exception exception)
        {
            Console.WriteLine(
                $"[ClusterPlugin] voxel_regions bad message from {sender}: {exception.Message}"
            );
        }
    }

    private static void OnHello(ulong steamId)
    {
        if (!Clients.ContainsKey(steamId))
        {
            Clients[steamId] = new Client
            {
                Tokens = ClusterConfig.GetInt("voxelRegions.bytesPerSecond"),
            };
            Console.WriteLine($"[ClusterPlugin] voxel_regions hello client={steamId}");
        }
        if (
            MyMultiplayer.Static?.ReplicationLayer is not MyReplicationServer server
            || !Mark(server, steamId)
        )
            Waiting.Add(steamId);
    }

    /// <summary>Tags the replication client, so its planets go without content from now on.</summary>
    private static bool Mark(MyReplicationServer server, ulong steamId)
    {
        if (
            !server.m_clientStates.TryGetValue(
                new Endpoint(new EndpointId(steamId), 0),
                out MyClient client
            )
        )
            return false;
        client.m_clientCachedData.Add(Marker);
        return true;
    }

    internal static bool Wants(HashSet<string> cachedData) =>
        cachedData != null && cachedData.Contains(Marker);

    private static void OnRequest(ulong steamId, byte[] data)
    {
        if (!Clients.TryGetValue(steamId, out Client client))
            return;
        long planet = VoxelRegionCodec.GetLong(data, 1);
        int count = VoxelRegionCodec.GetShort(data, 9);
        if (data.Length < 11 + 8 * count || Index(planet) == null)
            return;
        for (int i = 0; i < count && client.Requests.Count < MaxQueued; i++)
            client.Requests.Enqueue((planet, VoxelRegionCodec.GetLong(data, 11 + 8 * i)));
    }

    /// <summary>Index the planet's stored edits, then track changes as they arrive.</summary>
    private static PlanetIndex Index(long entityId)
    {
        if (Planets.TryGetValue(entityId, out PlanetIndex index))
            return index.Planet.Closed ? null : index;
        if (
            !MyEntities.TryGetEntityById(entityId, out MyPlanet planet)
            || planet.Storage is not MyOctreeStorage storage
        )
            return null;
        index = new PlanetIndex { Planet = planet };
        using (storage.StorageLock.AcquireSharedUsing())
        {
            AddLeaves(index, storage.m_contentLeaves);
            AddLeaves(index, storage.m_materialLeaves);
            AddUniformRegions(index, storage.m_contentNodes);
            AddUniformRegions(index, storage.m_materialNodes);
        }
        planet.RangeChanged += OnRangeChanged;
        Planets[entityId] = index;
        Console.WriteLine(
            $"[ClusterPlugin] voxel_regions index planet={planet.StorageName} edited={index.Edited.Count}"
        );
        return index;
    }

    private static void AddLeaves(PlanetIndex index, Dictionary<ulong, IMyOctreeLeafNode> leaves)
    {
        foreach ((ulong packed, IMyOctreeLeafNode leaf) in leaves)
        {
            if (leaf.ReadOnly)
                continue; // the generator's, as the client has it
            MyCellCoord cell = default;
            cell.SetUnpack(packed);
            // A stored leaf covers 2^lod regions per axis; written leaves are LOD 0
            int span = 1 << Math.Min(cell.Lod, 4);
            Vector3I min = cell.CoordInLod << cell.Lod;
            AddRegions(index, min, min + span - 1);
        }
    }

    // A completely mined region has no leaf. The parent stores its uniform value
    // directly, with the child bit clear. Skipping it leaves generated rock on
    // a joining client. The same collapse can happen again at higher levels.
    private static void AddUniformRegions(PlanetIndex index, Dictionary<ulong, MyOctreeNode> nodes)
    {
        foreach ((ulong packed, MyOctreeNode node) in nodes)
        {
            if (node.ChildMask == byte.MaxValue)
                continue;
            MyCellCoord cell = default;
            cell.SetUnpack(packed);
            // Node LOD 0 has eight 16 m children, LOD 1 has eight 32 m children, etc.
            for (int i = 0; i < 8; i++)
            {
                if (node.HasChild(i))
                    continue;
                Vector3I offset = new(i & 1, (i >> 1) & 1, i >> 2);
                Vector3I min = ((cell.CoordInLod << 1) + offset) << cell.Lod;
                AddRegions(index, min, min + (1 << cell.Lod) - 1);
            }
        }
    }

    private static void Add(PlanetIndex index, long key)
    {
        index.Hashes.Remove(key);
        if (!index.Edited.Add(key))
            return;
        long sector = SectorOf(key);
        if (!index.Sectors.TryGetValue(sector, out HashSet<long> keys))
            index.Sectors[sector] = keys = new HashSet<long>();
        keys.Add(key);
    }

    private static long SectorOf(long key) =>
        VoxelRegionCodec.Key(
            VoxelRegionCodec.X(key) >> SectorShift,
            VoxelRegionCodec.Y(key) >> SectorShift,
            VoxelRegionCodec.Z(key) >> SectorShift
        );

    private static void OnRangeChanged(
        MyVoxelBase voxel,
        Vector3I min,
        Vector3I max,
        MyStorageDataTypeFlags changed
    ) => Changes.Enqueue((voxel.EntityId, min, max));

    private static void ApplyChanges()
    {
        while (Changes.TryDequeue(out (long Planet, Vector3I Min, Vector3I Max) change))
            if (Planets.TryGetValue(change.Planet, out PlanetIndex index))
                AddRegions(index, change.Min >> 4, change.Max >> 4);
    }

    private static void AddRegions(PlanetIndex index, Vector3I from, Vector3I to)
    {
        for (int x = from.X; x <= to.X; x++)
        for (int y = from.Y; y <= to.Y; y++)
        for (int z = from.Z; z <= to.Z; z++)
            Add(index, VoxelRegionCodec.Key(x, y, z));
    }

    private static void Announce(ulong steamId, Client client, Vector3D position, double range)
    {
        foreach (MyVoxelBase voxel in MySession.Static.VoxelMaps.Instances)
        {
            if (voxel is not MyPlanet planet || planet.Closed)
                continue;
            BoundingBoxD box = planet.PositionComp.WorldAABB.GetInflated(range);
            client.Announced.TryGetValue(planet.EntityId, out Dictionary<long, ulong> announced);
            if (box.Contains(position) == ContainmentType.Disjoint)
            {
                if (announced != null)
                    client.Announced.Remove(planet.EntityId);
                continue;
            }
            PlanetIndex index = Index(planet.EntityId);
            if (index == null)
                continue;
            if (announced == null)
                client.Announced[planet.EntityId] = announced = new();
            Vector3D origin = planet.PositionLeftBottomCorner;

            // Forget what left the range, so it is announced again on return (the client restores it meanwhile)
            List<long> retired = null;
            foreach (long key in announced.Keys)
                if (Vector3D.Distance(Center(origin, key), position) > range + RetireMargin)
                    (retired ??= new()).Add(key);
            if (retired != null)
                foreach (long key in retired)
                    announced.Remove(key);

            var entries = new List<(double Distance, long Key, ulong Hash)>();
            Vector3D local = position - origin;
            Vector3I lo = Vector3I.Floor((local - range) / 16) >> SectorShift;
            Vector3I hi = Vector3I.Floor((local + range) / 16) >> SectorShift;
            for (int x = lo.X; x <= hi.X; x++)
            for (int y = lo.Y; y <= hi.Y; y++)
            for (int z = lo.Z; z <= hi.Z; z++)
            {
                if (x < 0 || y < 0 || z < 0)
                    continue;
                if (
                    !index.Sectors.TryGetValue(
                        VoxelRegionCodec.Key(x, y, z),
                        out HashSet<long> keys
                    )
                )
                    continue;
                foreach (long key in keys)
                {
                    double distance = Vector3D.Distance(Center(origin, key), position);
                    if (distance > range)
                        continue;
                    if (!index.Hashes.TryGetValue(key, out ulong hash))
                    {
                        if (hashBudget <= 0)
                            continue; // next second
                        hashBudget--;
                        Read(planet, key);
                        index.Hashes[key] = hash = VoxelRegionCodec.Hash(Content, Material);
                    }
                    if (!announced.TryGetValue(key, out ulong told) || told != hash)
                        entries.Add((distance, key, hash));
                }
            }
            if (entries.Count == 0)
                continue;
            entries.Sort((a, b) => a.Distance.CompareTo(b.Distance));
            int count = Math.Min(entries.Count, MaxIndexEntries);
            var message = new List<byte>(15 + 16 * count) { VoxelRegionCodec.Index };
            VoxelRegionCodec.PutLong(message, planet.EntityId);
            VoxelRegionCodec.PutInt(message, (int)range);
            VoxelRegionCodec.PutShort(message, count);
            for (int i = 0; i < count; i++)
            {
                VoxelRegionCodec.PutLong(message, entries[i].Key);
                VoxelRegionCodec.PutLong(message, (long)entries[i].Hash);
                announced[entries[i].Key] = entries[i].Hash;
            }
            multiplayer.SendMessageTo(VoxelRegionCodec.Channel, message.ToArray(), steamId);
            client.IndexEntries += count;
            client.Bytes += message.Count;
        }
    }

    /// <summary>Answers requests within the client's byte budget, one message per planet and update.</summary>
    private static void Send(ulong steamId, Client client)
    {
        while (client.Requests.Count > 0 && client.Tokens > 0)
        {
            long planetId = client.Requests.Peek().Planet;
            PlanetIndex index = Index(planetId);
            var message = new List<byte>(MaxDataBytes + 2048) { VoxelRegionCodec.Data };
            VoxelRegionCodec.PutLong(message, planetId);
            VoxelRegionCodec.PutShort(message, 0);
            int count = 0;
            while (
                client.Requests.Count > 0
                && client.Requests.Peek().Planet == planetId
                && message.Count < MaxDataBytes
                && message.Count < client.Tokens
            )
            {
                long key = client.Requests.Dequeue().Key;
                if (index == null)
                    continue;
                Read(index.Planet, key);
                ulong hash = VoxelRegionCodec.Hash(Content, Material);
                index.Hashes[key] = hash;
                byte[] packed = VoxelRegionCodec.Pack(Content, Material);
                VoxelRegionCodec.PutLong(message, key);
                VoxelRegionCodec.PutLong(message, (long)hash);
                VoxelRegionCodec.PutShort(message, packed.Length);
                message.AddRange(packed);
                if (client.Announced.TryGetValue(planetId, out Dictionary<long, ulong> announced))
                    announced[key] = hash;
                count++;
            }
            if (count == 0)
            {
                if (index != null)
                    break; // budget spent
                continue;
            }
            message[9] = (byte)count;
            message[10] = (byte)(count >> 8);
            multiplayer.SendMessageTo(VoxelRegionCodec.Channel, message.ToArray(), steamId);
            client.Tokens -= message.Count;
            client.Regions += count;
            client.Bytes += message.Count;
        }
    }

    private static Vector3D Center(Vector3D origin, long key) =>
        origin
        + new Vector3D(
            VoxelRegionCodec.X(key) * 16 + 8,
            VoxelRegionCodec.Y(key) * 16 + 8,
            VoxelRegionCodec.Z(key) * 16 + 8
        );

    private static void Read(MyPlanet planet, long key)
    {
        Vector3I min = new(
            VoxelRegionCodec.X(key) * 16,
            VoxelRegionCodec.Y(key) * 16,
            VoxelRegionCodec.Z(key) * 16
        );
        Vector3I max = min + 15;
        Sample.Resize(min, max);
        planet.Storage.ReadRange(Sample, MyStorageDataTypeFlags.ContentAndMaterial, 0, min, max);
        Array.Copy(Sample[MyStorageDataTypeEnum.Content], Content, VoxelRegionCodec.Voxels);
        Array.Copy(Sample[MyStorageDataTypeEnum.Material], Material, VoxelRegionCodec.Voxels);
    }
}
