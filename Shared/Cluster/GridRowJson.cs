#nullable enable
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ClusterPlugin;

/// <summary>
/// One row of the partition report's "grids" (OfflineGridRows.RowsJson): the registry's OfflineGrid shape without the
/// costly facts, positions in whole metres. Linked into the registry, so its self-test measures the rows it writes. The
/// offline offer (OfflineGridRows.Rows) writes the same keys at full precision with the facts: a key renamed here is
/// renamed there and in the registry's OfflineGrid.
/// </summary>
internal static class GridRowJson
{
    public static void Append(
        StringBuilder rows,
        long id,
        string? name,
        bool large,
        bool isStatic,
        int blocks,
        double x,
        double y,
        double z,
        IEnumerable<long> owners
    ) =>
        rows.Append(rows.Length == 0 ? "" : ",")
            .AppendFormat(
                CultureInfo.InvariantCulture,
                "{{\"id\":{0},\"n\":{1},\"l\":{2},\"s\":{3},\"b\":{4},\"x\":{5:F0},\"y\":{6:F0},\"z\":{7:F0},\"o\":[{8}]}}",
                id,
                JsonSerializer.Serialize(name),
                large ? "true" : "false",
                isStatic ? "true" : "false",
                blocks,
                x,
                y,
                z,
                string.Join(",", owners)
            );
}
