using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ZstdSharp;
using ZstdSharp.Unsafe;

namespace ClusterPlugin;

public static class ClientHandoverCodec
{
    private const uint Magic = 0x31564843; // CHV1

    /// <summary>SE-3007: a zstd frame with the state follows. Only for a node that said it takes a kept view.</summary>
    private const uint PackedMagic = 0x32564843; // CHV2

    /// <summary>SE-3241: as CHV2, but smaller. The frame behind the state, with the names, is compressed too. A network
    /// id that follows from the object's key is left out (0), and what belongs to a replicable names it by its place in
    /// the list. Only for a node that said it reads it (<see cref="KeptView.Status"/>).</summary>
    private const uint SmallMagic = 0x33564843; // CHV3
    private const int MaxPayloadBytes = 4 * 1024 * 1024;
    private const int MaxReplicables = 100000;
    private const int MaxStrings = 100000;
    private const int MaxStringBytes = 4096;
    private const int MaxInventoryGroups = 64;
    private const int MaxVoxelGroups = 8;
    private const int MaxHeldItems = 100000;
    private const int MaxUnsentDeltas = 1024;

    /// <summary>SE-1554: written in place of the mirror section's count when the source did not say what the client
    /// holds of the player mirror (MirrorHeld null) and a later section follows.</summary>
    private const int NoMirror = -1;

    public static string Write(ClientHandoverState state) =>
        Convert.ToBase64String(Write(state, small: false));

    internal static byte[] WriteSmall(ClientHandoverState state) => Write(state, small: true);

    private static byte[] Write(ClientHandoverState state, bool small)
    {
        Dictionary<ClientReplicableState, uint> places = new();
        if (small)
            foreach (ClientReplicableState item in state.Replicables)
                places[item] = (uint)places.Count;
        uint NameOf(ClientReplicableState item) => small ? places[item] : item.NetworkId;
        using MemoryStream stream = new MemoryStream();
        using BinaryWriter writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(state.StateSyncPacketId);
        writer.Write(state.StreamingPacketId);
        writer.Write(state.LastReceivedAckId);
        writer.Write(state.LastClientStreamingAck);
        writer.Write(state.LastProcessedClientPacketId);
        writer.Write(state.ClientTimestampMilliseconds);
        writer.Write(state.PriorityMultiplier);
        writer.Write(state.PCULimit.HasValue);
        if (state.PCULimit.HasValue)
            writer.Write(state.PCULimit.Value);
        writer.Write(state.WantsBatchCompleteConfirmation);
        writer.Write(state.ForcePlayoutDelayBuffer);
        writer.Write(state.UsePlayoutDelayBufferForCharacter);
        writer.Write(state.UsePlayoutDelayBufferForJetpack);
        writer.Write(state.UsePlayoutDelayBufferForGrids);
        writer.Write(state.ControlledReplicableId);
        writer.Write(state.CharacterReplicableId);
        writer.Write(state.ControlledEntityId);
        writer.Write(state.CharacterEntityId);
        writer.Write(state.Seated);
        WriteCount(writer, state.Replicables.Count, MaxReplicables);
        foreach (ClientReplicableState replicable in state.Replicables)
        {
            writer.Write(small && Derived(replicable) ? 0 : replicable.NetworkId);
            writer.Write(replicable.IsPending);
            writer.Write(replicable.IsStreaming);
            writer.Write(replicable.Layer);
            writer.Write(replicable.PermanentLayer.HasValue);
            if (replicable.PermanentLayer.HasValue)
                writer.Write(replicable.PermanentLayer.Value);
        }
        WriteCount(writer, state.CachedVoxelNames.Count, MaxStrings);
        foreach (string name in state.CachedVoxelNames)
            WriteString(writer, name);
        WriteCount(writer, state.KnownSectors.Count, MaxStrings);
        foreach ((long planet, HashSet<long> sectors) in state.KnownSectors)
        {
            writer.Write(planet);
            WriteCount(writer, sectors.Count, MaxStrings);
            foreach (long sector in sectors)
                writer.Write(sector);
        }
        // T-0265: inventory message counters, an optional trailing section (a state without it reads as none).
        List<ClientReplicableState> withInventory = state.Replicables.FindAll(x =>
            x.InventoryMessageIds.Count != 0
        );
        // T-0368: carried asteroids, a second optional trailing section; the inventory section precedes it even when empty.
        List<ClientReplicableState> withVoxel = state.Replicables.FindAll(x =>
            x.VoxelEntityId != 0
        );
        // SE-1192: the player mirror's delivered set, a third optional trailing section after the other two.
        bool mirror = state.MirrorHeld != null;
        // SE-1554: what a client holds of inventories whose changes had not all reached it, a fourth optional trailing section.
        List<ClientReplicableState> withHeld = state.Replicables.FindAll(x =>
            x.InventoryHeld.Count != 0
        );
        // SE-3007: what the client keeps, a fifth optional trailing section. Only for a node that said it reads it.
        bool kept = small || state.Replicables.Exists(x => x.Key != 0);
        bool held = withHeld.Count != 0 || kept;
        if (withInventory.Count != 0 || withVoxel.Count != 0 || mirror || held)
        {
            WriteCount(writer, withInventory.Count, MaxReplicables);
            foreach (ClientReplicableState replicable in withInventory)
            {
                writer.Write(NameOf(replicable));
                WriteCount(writer, replicable.InventoryMessageIds.Count, MaxInventoryGroups);
                foreach (uint id in replicable.InventoryMessageIds)
                    writer.Write(id);
            }
        }
        if (withVoxel.Count != 0 || mirror || held)
        {
            WriteCount(writer, withVoxel.Count, MaxReplicables);
            foreach (ClientReplicableState replicable in withVoxel)
            {
                writer.Write(NameOf(replicable));
                writer.Write(replicable.VoxelEntityId);
                writer.Write(replicable.VoxelApplied);
                WriteCount(writer, replicable.VoxelGroupIds.Count, MaxVoxelGroups);
                foreach (uint id in replicable.VoxelGroupIds)
                    writer.Write(id);
            }
        }
        if (mirror)
        {
            WriteCount(writer, state.MirrorHeld.Count, MaxStrings);
            foreach (MirrorHolding holding in state.MirrorHeld)
            {
                writer.Write(holding.SteamId);
                writer.Write(holding.SerialId);
                writer.Write((byte)((holding.Member ? 1 : 0) | (holding.Player ? 2 : 0)));
            }
        }
        else if (held)
            writer.Write(NoMirror);
        if (held)
        {
            List<string> definitions = new List<string>();
            Dictionary<string, int> index = new Dictionary<string, int>();
            foreach (ClientReplicableState replicable in withHeld)
            foreach (InventoryHeld inventory in replicable.InventoryHeld)
            foreach (InventoryHeldItem item in inventory.Items)
                if (
                    index.TryAdd(
                        item.Definition
                            ?? throw new InvalidDataException("Held item without a definition"),
                        definitions.Count
                    )
                )
                    definitions.Add(item.Definition);
            WriteCount(writer, definitions.Count, MaxStrings);
            foreach (string definition in definitions)
                WriteString(writer, definition);
            WriteCount(writer, withHeld.Count, MaxReplicables);
            foreach (ClientReplicableState replicable in withHeld)
            {
                writer.Write(NameOf(replicable));
                WriteCount(writer, replicable.InventoryHeld.Count, MaxInventoryGroups);
                foreach (InventoryHeld inventory in replicable.InventoryHeld)
                {
                    writer.Write(inventory.Group);
                    writer.Write(inventory.ItemsSaid);
                    WriteCount(writer, inventory.Unsent.Count, MaxUnsentDeltas);
                    foreach (byte[] delta in inventory.Unsent)
                    {
                        WriteCount(writer, delta.Length, MaxPayloadBytes);
                        writer.Write(delta);
                    }
                    WriteCount(writer, inventory.Items.Count, MaxHeldItems);
                    foreach (InventoryHeldItem item in inventory.Items)
                    {
                        writer.Write(item.ItemId);
                        writer.Write(item.AmountRaw);
                        writer.Write(item.Gas);
                        writer.Write(index[item.Definition]);
                    }
                }
            }
        }
        if (kept)
            WriteKept(writer, state);
        if (small)
            writer.Write(IdHash(state));
        if (stream.Length > MaxPayloadBytes)
            throw new InvalidDataException("Client handover state exceeds limit");
        if (!kept)
            return stream.ToArray();
        // The blocks of a large base are more than a megabyte, several round trips between regions.
        using Compressor compressor = new Compressor(1);
        byte[] packed =
        [
            .. BitConverter.GetBytes(small ? SmallMagic : PackedMagic),
            .. compressor.Wrap(stream.ToArray()),
        ];
        byte[] names = Names(state.Grids);
        // An empty frame says that they were left out.
        if (packed.Length + names.Length > MaxPayloadBytes)
            names = Names([]);
        if (small)
            names = compressor.Wrap(names).ToArray();
        return packed.Length + names.Length > MaxPayloadBytes ? packed : [.. packed, .. names];
    }

    /// <summary>For the log of both nodes: how many network ids the state has, how many of them follow from a key, and a
    /// hash over all.</summary>
    internal static string IdsOf(ClientHandoverState state) =>
        $"ids={state.Replicables.Count} calculated={state.Replicables.Count(Derived)} idHash={IdHash(state):x16}";

    private static ulong IdHash(ClientHandoverState state)
    {
        ulong hash = 14695981039346656037;
        foreach (ClientReplicableState item in state.Replicables)
            hash = (hash ^ item.NetworkId) * 1099511628211;
        return hash;
    }

    private static bool Derived(ClientReplicableState item) =>
        item.Key != 0 && item.NetworkId == StableNetworkIds.IdOf(item.Key);

    /// <summary>SE-3107: the hashes of the kept blocks' texts, as a skippable zstd frame behind the state. A node
    /// from before it passes over the frame.</summary>
    private const uint NamesMagic = 0x184D2A53;

    private static byte[] Names(IEnumerable<GridBlocks> grids)
    {
        using MemoryStream stream = new MemoryStream();
        using BinaryWriter writer = new BinaryWriter(stream);
        writer.Write(NamesMagic);
        writer.Write(0); // the length, below
        foreach (GridBlocks grid in grids.Where(grid => grid.Names != null))
        {
            writer.Write(grid.Grid);
            writer.Write(grid.Names.Count);
            foreach ((VRageMath.Vector3I at, uint hash) in grid.Names)
            {
                writer.Write((short)at.X);
                writer.Write((short)at.Y);
                writer.Write((short)at.Z);
                writer.Write(hash);
            }
        }
        writer.Seek(4, SeekOrigin.Begin);
        writer.Write((int)stream.Length - 8);
        return stream.ToArray();
    }

    private const int MaxGridBlocks = 200000;

    /// <summary>The most that what a client keeps may take, without the lists of blocks. The rest of the state and the
    /// names of held items need little of what is left.</summary>
    internal const int MaxKeptBytes = 3 * 1024 * 1024;

    /// <summary>At least what these take in the state, without the names of held items.</summary>
    internal static long KeptBytes(IEnumerable<ClientReplicableState> kept) =>
        kept.Sum(one =>
            48L
            + (one.InventoryMessageIds.Count == 0 ? 0 : 8 + 4 * one.InventoryMessageIds.Count)
            + (one.InventoryHeld.Count == 0 ? 0 : 8)
            + one.InventoryHeld.Sum(held =>
                13L + 20 * held.Items.Count + held.Unsent.Sum(delta => 4L + delta.Length)
            )
        );

    private static void WriteKept(BinaryWriter writer, ClientHandoverState state)
    {
        writer.Write(state.ReadyLog);
        writer.Write(state.ReadyAt);
        writer.Write(state.Doubtful.Count);
        foreach (uint id in state.Doubtful)
            writer.Write(id);
        // A root stands before what hangs under it, so its key is not repeated.
        foreach (ClientReplicableState item in state.Replicables)
        {
            writer.Write(item.Key);
            if (item.Key == 0)
                continue;
            // An older reader skips the bits it doesn't know.
            writer.Write(
                (byte)(
                    (item.Key == item.RootKey ? 1 : 0)
                    | (item.IsBody ? 2 : 0)
                    | (item.IsLoose ? 4 : 0)
                    | (item.IsZone ? 8 : 0)
                    | (item.IsOpen ? 16 : 0)
                )
            );
            writer.Write(item.Groups);
            writer.Write(item.Stamp);
            if (item.IsBody)
                writer.Write(item.Identity);
        }
        WriteCount(writer, state.Grids.Count, MaxReplicables);
        long free = MaxPayloadBytes - writer.BaseStream.Position - 40L * state.Grids.Count;
        long left = Math.Min(MaxGridBlocks, free / 10);
        HashSet<GridBlocks> lists = new HashSet<GridBlocks>();
        // The largest go without a list when there is no room for all: a changed block means a new stream then.
        foreach (
            GridBlocks grid in state
                .Grids.Where(grid => grid.Blocks != null)
                .OrderBy(grid => grid.Count)
        )
            if ((left -= grid.Blocks.Count) >= 0)
                lists.Add(grid);
        foreach (GridBlocks grid in state.Grids)
        {
            writer.Write(grid.Grid);
            writer.Write(grid.Count);
            bool listed =
                lists.Contains(grid)
                && grid.Blocks.TrueForAll(block =>
                    block.At
                    == new VRageMath.Vector3I(
                        (short)block.At.X,
                        (short)block.At.Y,
                        (short)block.At.Z
                    )
                );
            // Without the list the true sum: another one would mean a new stream.
            HashSet<VRageMath.Vector3I> unsure = listed ? grid.Unsure : null;
            writer.Write(unsure == null ? grid.Sum : ~grid.Sum);
            writer.Write(grid.Texts);
            writer.Write(listed);
            if (!listed)
                continue;
            WriteCount(writer, grid.Blocks.Count, MaxGridBlocks);
            foreach ((VRageMath.Vector3I at, uint hash) in grid.Blocks)
            {
                writer.Write((short)at.X);
                writer.Write((short)at.Y);
                writer.Write((short)at.Z);
                writer.Write(unsure?.Contains(at) == true ? hash ^ 0xffff : hash);
            }
        }
    }

    private static void ReadKept(BinaryReader reader, ClientHandoverState state)
    {
        state.ReadyLog = reader.ReadUInt64();
        state.ReadyAt = reader.ReadUInt32();
        for (int left = reader.ReadInt32(); left > 0; left--)
            state.Doubtful.Add(reader.ReadUInt32());
        ulong root = 0;
        foreach (ClientReplicableState item in state.Replicables)
        {
            item.Key = reader.ReadUInt64();
            if (item.Key == 0)
                continue;
            byte flags = reader.ReadByte();
            item.IsBody = (flags & 2) != 0;
            item.IsLoose = (flags & 4) != 0;
            item.IsZone = (flags & 8) != 0;
            if ((flags & 1) != 0)
                root = item.Key;
            else if (root == 0)
                throw new InvalidDataException("Kept replicable without a root " + item.NetworkId);
            item.RootKey = root;
            item.Groups = reader.ReadByte();
            item.Stamp = reader.ReadDouble();
            if (item.IsBody)
                item.Identity = reader.ReadInt64();
            item.IsOpen = (flags & 16) != 0;
        }
        for (int i = ReadCount(reader, MaxReplicables); i > 0; i--)
        {
            GridBlocks grid = new GridBlocks
            {
                Grid = reader.ReadInt64(),
                Count = reader.ReadInt32(),
                Sum = reader.ReadUInt64(),
                Texts = reader.ReadUInt64(),
            };
            if (reader.ReadBoolean())
                for (int j = ReadCount(reader, MaxGridBlocks); j > 0; j--)
                    grid.Blocks.Add(
                        (
                            new VRageMath.Vector3I(
                                reader.ReadInt16(),
                                reader.ReadInt16(),
                                reader.ReadInt16()
                            ),
                            reader.ReadUInt32()
                        )
                    );
            else
                grid.Blocks = null;
            state.Grids.Add(grid);
        }
    }

    private static unsafe int FrameLength(ReadOnlySpan<byte> frame)
    {
        fixed (byte* start = frame)
        {
            nuint length = Methods.ZSTD_findFrameCompressedSize(start, (nuint)frame.Length);
            return Methods.ZSTD_isError(length)
                ? throw new InvalidDataException("Malformed client handover state")
                : (int)length;
        }
    }

    private static void ReadNames(ArraySegment<byte> frame, ClientHandoverState state)
    {
        if (frame.Count == 0)
            return;
        using MemoryStream stream = new MemoryStream(frame.Array, frame.Offset, frame.Count, false);
        using BinaryReader reader = new BinaryReader(stream);
        if (reader.ReadUInt32() != NamesMagic || reader.ReadInt32() != frame.Count - 8)
            throw new InvalidDataException("Malformed names in client handover state");
        foreach (GridBlocks grid in state.Grids)
            grid.NamesLeftOut = true;
        while (stream.Position != stream.Length)
        {
            long id = reader.ReadInt64();
            GridBlocks grid =
                state.Grids.Find(one => one.Grid == id)
                ?? throw new InvalidDataException("Names of an unknown grid " + id);
            grid.NamesLeftOut = false;
            grid.Names = new();
            for (int i = ReadCount(reader, MaxGridBlocks); i > 0; i--)
                grid.Names[
                    new VRageMath.Vector3I(
                        reader.ReadInt16(),
                        reader.ReadInt16(),
                        reader.ReadInt16()
                    )
                ] = reader.ReadUInt32();
        }
    }

    public static ClientHandoverState Read(string encoded)
    {
        if (string.IsNullOrEmpty(encoded) || encoded.Length > ((MaxPayloadBytes + 2) / 3) * 4)
            throw new InvalidDataException("Client handover state is absent or exceeds limit");
        try
        {
            return Read(Convert.FromBase64String(encoded));
        }
        catch (FormatException e)
        {
            throw new InvalidDataException("Malformed client handover Base64", e);
        }
    }

    internal static ClientHandoverState Read(byte[] bytes)
    {
        ArraySegment<byte> names = default;
        uint form = bytes.Length > 4 ? BitConverter.ToUInt32(bytes) : 0;
        bool small = form == SmallMagic;
        if (small || form == PackedMagic)
            try
            {
                int state = 4 + FrameLength(bytes.AsSpan(4));
                names = new ArraySegment<byte>(bytes, state, bytes.Length - state);
                using Decompressor decompressor = new Decompressor();
                bytes = decompressor.Unwrap(bytes.AsSpan(4, state - 4), MaxPayloadBytes).ToArray();
                if (small && names.Count != 0)
                    names = decompressor.Unwrap(names, MaxPayloadBytes).ToArray();
            }
            catch (ZstdException e)
            {
                throw new InvalidDataException("Malformed or too large client handover state", e);
            }
        if (bytes.Length > MaxPayloadBytes)
            throw new InvalidDataException("Client handover state exceeds limit");
        using MemoryStream stream = new MemoryStream(bytes, writable: false);
        using BinaryReader reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        try
        {
            if (reader.ReadUInt32() != Magic)
                throw new InvalidDataException("Unsupported client handover version");
            ClientHandoverState state = new ClientHandoverState
            {
                StateSyncPacketId = reader.ReadByte(),
                StreamingPacketId = reader.ReadByte(),
                LastReceivedAckId = reader.ReadByte(),
                LastClientStreamingAck = reader.ReadByte(),
                LastProcessedClientPacketId = reader.ReadByte(),
                ClientTimestampMilliseconds = reader.ReadDouble(),
                PriorityMultiplier = reader.ReadSingle(),
            };
            if (reader.ReadBoolean())
                state.PCULimit = reader.ReadInt32();
            state.WantsBatchCompleteConfirmation = reader.ReadBoolean();
            state.ForcePlayoutDelayBuffer = reader.ReadBoolean();
            state.UsePlayoutDelayBufferForCharacter = reader.ReadBoolean();
            state.UsePlayoutDelayBufferForJetpack = reader.ReadBoolean();
            state.UsePlayoutDelayBufferForGrids = reader.ReadBoolean();
            state.ControlledReplicableId = reader.ReadUInt32();
            state.CharacterReplicableId = reader.ReadUInt32();
            state.ControlledEntityId = reader.ReadInt64();
            state.CharacterEntityId = reader.ReadInt64();
            state.Seated = reader.ReadBoolean();
            HashSet<uint> ids = new HashSet<uint>();
            void CheckId(ClientReplicableState item)
            {
                if (item.NetworkId == 0 || !ids.Add(item.NetworkId))
                    throw new InvalidDataException(
                        "Duplicate or invalid client replicable NetworkId"
                    );
            }
            for (int i = ReadCount(reader, MaxReplicables); i > 0; i--)
            {
                ClientReplicableState item = new ClientReplicableState
                {
                    NetworkId = reader.ReadUInt32(),
                    IsPending = reader.ReadBoolean(),
                    IsStreaming = reader.ReadBoolean(),
                    Layer = reader.ReadInt32(),
                };
                if (!(small && item.NetworkId == 0))
                    CheckId(item);
                if (reader.ReadBoolean())
                    item.PermanentLayer = reader.ReadByte();
                state.Replicables.Add(item);
            }
            for (int i = ReadCount(reader, MaxStrings); i > 0; i--)
                state.CachedVoxelNames.Add(ReadString(reader));
            for (int i = ReadCount(reader, MaxStrings); i > 0; i--)
            {
                long planet = reader.ReadInt64();
                if (!state.KnownSectors.TryAdd(planet, new HashSet<long>()))
                    throw new InvalidDataException("Duplicate known-sector planet");
                for (int j = ReadCount(reader, MaxStrings); j > 0; j--)
                    if (!state.KnownSectors[planet].Add(reader.ReadInt64()))
                        throw new InvalidDataException("Duplicate known sector");
            }
            if (stream.Position != stream.Length)
            {
                Dictionary<uint, ClientReplicableState> byId =
                    new Dictionary<uint, ClientReplicableState>();
                foreach (ClientReplicableState item in state.Replicables)
                    byId[small ? (uint)byId.Count : item.NetworkId] = item;
                for (int i = ReadCount(reader, MaxReplicables); i > 0; i--)
                {
                    uint networkId = reader.ReadUInt32();
                    if (
                        !byId.TryGetValue(networkId, out ClientReplicableState owner)
                        || owner.InventoryMessageIds.Count != 0
                    )
                        throw new InvalidDataException(
                            "Inventory counters for an unknown or repeated replicable " + networkId
                        );
                    for (int j = ReadCount(reader, MaxInventoryGroups); j > 0; j--)
                        owner.InventoryMessageIds.Add(reader.ReadUInt32());
                }
                if (stream.Position != stream.Length)
                    for (int i = ReadCount(reader, MaxReplicables); i > 0; i--)
                    {
                        uint networkId = reader.ReadUInt32();
                        if (
                            !byId.TryGetValue(networkId, out ClientReplicableState owner)
                            || owner.VoxelEntityId != 0
                        )
                            throw new InvalidDataException(
                                "Carried voxel for an unknown or repeated replicable " + networkId
                            );
                        owner.VoxelEntityId = reader.ReadInt64();
                        owner.VoxelApplied = reader.ReadInt64();
                        if (owner.VoxelEntityId == 0)
                            throw new InvalidDataException(
                                "Carried voxel without an entity id " + networkId
                            );
                        for (int j = ReadCount(reader, MaxVoxelGroups); j > 0; j--)
                            owner.VoxelGroupIds.Add(reader.ReadUInt32());
                    }
                if (stream.Position != stream.Length)
                {
                    int mirrored = reader.ReadInt32();
                    if (mirrored != NoMirror)
                    {
                        if ((uint)mirrored > MaxStrings)
                            throw new InvalidDataException(
                                "Invalid client handover collection count"
                            );
                        state.MirrorHeld = new List<MirrorHolding>();
                        for (int i = mirrored; i > 0; i--)
                        {
                            ulong steamId = reader.ReadUInt64();
                            int serialId = reader.ReadInt32();
                            byte held = reader.ReadByte();
                            state.MirrorHeld.Add(
                                new MirrorHolding(
                                    steamId,
                                    serialId,
                                    (held & 1) != 0,
                                    (held & 2) != 0
                                )
                            );
                        }
                    }
                    if (stream.Position != stream.Length)
                    {
                        string[] definitions = new string[ReadCount(reader, MaxStrings)];
                        for (int i = 0; i < definitions.Length; i++)
                            definitions[i] = ReadString(reader);
                        for (int i = ReadCount(reader, MaxReplicables); i > 0; i--)
                        {
                            uint networkId = reader.ReadUInt32();
                            if (
                                !byId.TryGetValue(networkId, out ClientReplicableState owner)
                                || owner.InventoryHeld.Count != 0
                            )
                                throw new InvalidDataException(
                                    "Held inventory items for an unknown or repeated replicable "
                                        + networkId
                                );
                            for (int j = ReadCount(reader, MaxInventoryGroups); j > 0; j--)
                            {
                                InventoryHeld inventory = new InventoryHeld
                                {
                                    Group = reader.ReadInt32(),
                                };
                                if ((uint)inventory.Group >= MaxInventoryGroups)
                                    throw new InvalidDataException(
                                        "Invalid held inventory group " + inventory.Group
                                    );
                                inventory.ItemsSaid = reader.ReadBoolean();
                                for (int k = ReadCount(reader, MaxUnsentDeltas); k > 0; k--)
                                {
                                    int length = ReadCount(reader, MaxPayloadBytes);
                                    byte[] delta = reader.ReadBytes(length);
                                    if (delta.Length != length)
                                        throw new EndOfStreamException();
                                    inventory.Unsent.Add(delta);
                                }
                                for (int k = ReadCount(reader, MaxHeldItems); k > 0; k--)
                                {
                                    uint itemId = reader.ReadUInt32();
                                    long amount = reader.ReadInt64();
                                    float gas = reader.ReadSingle();
                                    int definition = reader.ReadInt32();
                                    if ((uint)definition >= definitions.Length)
                                        throw new InvalidDataException(
                                            "Invalid held item definition index"
                                        );
                                    inventory.Items.Add(
                                        new InventoryHeldItem(
                                            itemId,
                                            amount,
                                            gas,
                                            definitions[definition]
                                        )
                                    );
                                }
                                owner.InventoryHeld.Add(inventory);
                            }
                        }
                    }
                }
            }
            if (stream.Position != stream.Length)
                ReadKept(reader, state);
            foreach (ClientReplicableState item in state.Replicables)
                if (item.NetworkId == 0)
                {
                    item.NetworkId = item.Key == 0 ? 0 : StableNetworkIds.IdOf(item.Key);
                    CheckId(item);
                }
            // A client that is told of another object by an id it knows has the wrong thing on its screen from then on.
            if (small && reader.ReadUInt64() != IdHash(state))
                throw new InvalidDataException("The calculated network ids are not the source's");
            ReadNames(names, state);
            if (stream.Position != stream.Length)
                throw new InvalidDataException("Trailing bytes in client handover state");
            return state;
        }
        catch (EndOfStreamException e)
        {
            throw new InvalidDataException("Truncated client handover state", e);
        }
    }

    private static void WriteCount(BinaryWriter writer, int count, int max)
    {
        if ((uint)count > max)
            throw new InvalidDataException("Client handover collection exceeds limit");
        writer.Write(count);
    }

    private static int ReadCount(BinaryReader reader, int max)
    {
        int count = reader.ReadInt32();
        if ((uint)count > max)
            throw new InvalidDataException("Invalid client handover collection count");
        return count;
    }

    private static void WriteString(BinaryWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(
            value ?? throw new InvalidDataException("Null cached voxel name")
        );
        if (bytes.Length > MaxStringBytes)
            throw new InvalidDataException("Client handover string exceeds limit");
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static string ReadString(BinaryReader reader)
    {
        int length = ReadCount(reader, MaxStringBytes);
        byte[] bytes = reader.ReadBytes(length);
        if (bytes.Length != length)
            throw new EndOfStreamException();
        return Encoding.UTF8.GetString(bytes);
    }
}
