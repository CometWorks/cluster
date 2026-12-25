namespace ClusterRegistry;

/// <summary>The game's REPLICATION_REQUEST: a client asks for a grid, or takes that back. Written by the game's
/// MyReplicationClient.RequestReplicable as a bit stream, the lowest bit first.</summary>
internal readonly record struct ReplicationRequest(long Entity, bool Add, long Medical, byte Flags)
{
    public const byte MessageId = 19;

    /// <summary>The game frame's header, with the message id and the player's index behind it.</summary>
    private const int Header = 10;

    public static bool TryRead(ReadOnlySpan<byte> frame, out ReplicationRequest request)
    {
        request = default;
        if (frame.Length < Header + 9)
            return false;
        ReadOnlySpan<byte> bits = frame[Header..];
        int at = 0;
        long entity = (long)Read(bits, ref at, 64);
        bool add = Read(bits, ref at, 1) != 0,
            medical = Read(bits, ref at, 1) != 0;
        at++; // whether a block the player uses follows
        if (bits.Length * 8 < at + (add ? 8 : 0) + (medical ? 64 : 0))
            return false;
        byte flags = add ? (byte)Read(bits, ref at, 8) : (byte)0;
        request = new(entity, add, medical ? (long)Read(bits, ref at, 64) : 0, flags);
        return true;
    }

    private static ulong Read(ReadOnlySpan<byte> bits, ref int at, int count)
    {
        ulong value = 0;
        for (int i = 0; i < count; i++, at++)
            value |= (ulong)(bits[at >> 3] >> (at & 7) & 1) << i;
        return value;
    }
}
