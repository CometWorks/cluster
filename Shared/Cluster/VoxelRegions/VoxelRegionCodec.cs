using System.Collections.Generic;

namespace ClusterPlugin
{
    // Planet voxel regions (SE-2534): the messages between VoxelRegionService and OctahedronMod's
    // VoxelRegions (worlds: octahedron/octahedron-mod/Data/Scripts/OctahedronMod/VoxelRegionCodec.cs).
    // This is a copy of the mod's file, which the game compiles as C# 6 without game types: change
    // both together. Test/VoxelRegions and the mod's test check the same vector.
    //
    // A region is a 16^3 voxel cube of a planet's storage at LOD 0, the size of an octree leaf.
    // Its sample is 4096 content bytes then 4096 material bytes, in MyStorageData order.
    public static class VoxelRegionCodec
    {
        public const ushort Channel = 25340;
        public const byte Version = 1;

        public const int Size = 16;
        public const int Voxels = Size * Size * Size;
        public const int SampleBytes = 2 * Voxels;

        // Client to node: [Hello][version]. This client keeps the procedural planets and takes
        // their edited regions from the node instead of the whole saved storage.
        public const byte Hello = 1;

        // Client to node: [Request][planet:8][count:2][key:8]*, nearest first
        public const byte Request = 2;

        // Node to client: [Index][planet:8][range m:4][count:2]([key:8][hash:8])*, the current
        // hash of edited regions within range that changed since the node last told this client
        public const byte Index = 3;

        // Node to client: [Data][planet:8][count:2]([key:8][hash:8][length:2][runs])*
        public const byte Data = 4;

        // 21 bits per axis, enough for a 2^25 m storage at 16 m per region
        public static long Key(int x, int y, int z)
        {
            return ((long)(x & 0x1FFFFF) << 42)
                | ((long)(y & 0x1FFFFF) << 21)
                | (long)(z & 0x1FFFFF);
        }

        public static int X(long key)
        {
            return (int)((key >> 42) & 0x1FFFFF);
        }

        public static int Y(long key)
        {
            return (int)((key >> 21) & 0x1FFFFF);
        }

        public static int Z(long key)
        {
            return (int)(key & 0x1FFFFF);
        }

        // FNV-1a 64 of the content then the material bytes
        public static ulong Hash(byte[] content, byte[] material)
        {
            ulong hash = 14695981039346656037UL;
            for (int i = 0; i < Voxels; i++)
                hash = (hash ^ content[i]) * 1099511628211UL;
            for (int i = 0; i < Voxels; i++)
                hash = (hash ^ material[i]) * 1099511628211UL;
            return hash;
        }

        // Runs of (value, count 1..255) over the content then the material bytes
        public static byte[] Pack(byte[] content, byte[] material)
        {
            var output = new List<byte>(512);
            int run = 0;
            byte value = 0;
            for (int i = 0; i < SampleBytes; i++)
            {
                byte next = i < Voxels ? content[i] : material[i - Voxels];
                if (run > 0 && (next != value || run == 255))
                {
                    output.Add(value);
                    output.Add((byte)run);
                    run = 0;
                }
                value = next;
                run++;
            }
            output.Add(value);
            output.Add((byte)run);
            return output.ToArray();
        }

        // Fills content and material (Voxels bytes each); false unless the runs cover the sample exactly
        public static bool Unpack(
            byte[] packed,
            int offset,
            int length,
            byte[] content,
            byte[] material
        )
        {
            if (length % 2 != 0 || offset + length > packed.Length)
                return false;
            int at = 0;
            for (int i = offset; i < offset + length; i += 2)
            {
                byte value = packed[i];
                int run = packed[i + 1];
                if (run == 0 || at + run > SampleBytes)
                    return false;
                for (int end = at + run; at < end; at++)
                {
                    if (at < Voxels)
                        content[at] = value;
                    else
                        material[at - Voxels] = value;
                }
            }
            return at == SampleBytes;
        }

        public static void PutLong(List<byte> output, long value)
        {
            for (int i = 0; i < 8; i++)
                output.Add((byte)(value >> (8 * i)));
        }

        public static void PutInt(List<byte> output, int value)
        {
            for (int i = 0; i < 4; i++)
                output.Add((byte)(value >> (8 * i)));
        }

        public static void PutShort(List<byte> output, int value)
        {
            output.Add((byte)value);
            output.Add((byte)(value >> 8));
        }

        public static long GetLong(byte[] input, int offset)
        {
            long value = 0;
            for (int i = 7; i >= 0; i--)
                value = (value << 8) | input[offset + i];
            return value;
        }

        public static int GetInt(byte[] input, int offset)
        {
            return input[offset]
                | (input[offset + 1] << 8)
                | (input[offset + 2] << 16)
                | (input[offset + 3] << 24);
        }

        public static int GetShort(byte[] input, int offset)
        {
            return input[offset] | (input[offset + 1] << 8);
        }

        public static byte[] HelloMessage()
        {
            return new[] { Hello, Version };
        }

        public static byte[] RequestMessage(long planet, IList<long> keys)
        {
            var output = new List<byte>(11 + 8 * keys.Count) { Request };
            PutLong(output, planet);
            PutShort(output, keys.Count);
            foreach (var key in keys)
                PutLong(output, key);
            return output.ToArray();
        }
    }
}
