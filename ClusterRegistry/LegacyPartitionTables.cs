using System.Text.Json.Serialization;

namespace ClusterRegistry;

/// <summary>
/// SE-2946: the rows of the partition tables a registry before unit format 2 holds, as far as the unit converter
/// (UnitConverter.cs) reads them. Nothing but the converter and the store reads these: a registry that still holds
/// partitions refuses to serve (GatewayRegistry.RequireUnitFormat), and the converter leaves the tables empty.
/// </summary>
/// <remarks>An offline partition (T-0193): a partition no node hosted, whose Final save was its whole state, with the
/// facts its owner captured at the freeze.</remarks>
internal sealed class OfflinePartition
{
    public ulong Partition { get; set; }

    /// <summary>The Final save the partition went offline with.</summary>
    public SaveId Save { get; set; }

    /// <summary>Per-member bounding spheres, [x,y,z,r] rows in <see cref="Members"/> order.</summary>
    public double[][] MemberSpheres { get; set; } = [];
    public long[] Members { get; set; } = [];

    /// <summary>AntennaGraphEntry[] JSON as the owner captured it at the freeze.</summary>
    public string? Antennas { get; set; }

    /// <summary>ClusterRespawnPoint[] JSON as the owner captured it at the freeze.</summary>
    public string? RespawnPoints { get; set; }

    /// <summary>#1354: the NPC grids among the members at the freeze; the converter seeds the units' census rows from them.</summary>
    public NpcGrid[] Npc { get; set; } = [];

    /// <summary>SE-1921: the global encounters among the members at the freeze, id -> removal deadline (unix s, 0 = none).</summary>
    public Dictionary<long, long>? Encounters { get; set; }

    /// <summary>SE-810: every grid among the members at the freeze; null while not known.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OfflineGrid[]? Grids { get; set; }
}
