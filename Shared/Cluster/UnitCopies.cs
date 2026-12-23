using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sandbox.Game.Multiplayer;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// SE-2942: this host's copies of the unit saves (ClusterRegistry/UnitSaveDurability.cs). Every host that runs regular
/// nodes keeps a copy of every unit's save, so a unit loads from a local file on any host and the saves outlive the
/// Registry host (<c>ClusterRegistry --import-unit-copies</c>). The copies are files
/// <c>unit-copies/U-&lt;unit&gt;-&lt;stamp&gt;.json</c> in the node's data folder, the newest <see cref="Keep"/> per unit.
/// The Registry paces them per host and hands none to a node in a unit flip; the node takes none while its
/// simulation lags, so the copies use what the game leaves of the link. Beside them the folder keeps the newest
/// <see cref="Keep"/> copies of the unit index, <c>I-&lt;revision&gt;.json</c>: the rows, ledgers and character rows the
/// import needs to rebuild the units without the Registry.
/// </summary>
internal static class UnitCopies
{
    /// <summary>Copies kept per unit on this node.</summary>
    internal const int Keep = 10;

    /// <summary>Below this simulation ratio the node makes no copies.</summary>
    private const float LaggingRatio = 0.9f;

    private static string Gateway =>
        Environment.GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")?.TrimEnd('/');

    /// <summary>The copy folder: with the host save store (T-0340) <c>&lt;runRoot&gt;/unit-copies/&lt;host&gt;</c>, which
    /// every node of the host reads, else <c>&lt;dataRoot&gt;/cluster/unit-copies</c> of this node alone.</summary>
    internal static string Folder
    {
        get
        {
            string data = Environment.GetEnvironmentVariable("CLUSTER_DATA_ROOT");
            string world = Environment.GetEnvironmentVariable("CLUSTER_WORLD");
            if (ClusterRuntime.HostStore && !string.IsNullOrWhiteSpace(data))
                return Path.Combine(
                    Path.GetDirectoryName(
                        Path.GetFullPath(data).TrimEnd(Path.DirectorySeparatorChar)
                    ) ?? data,
                    "unit-copies",
                    ClusterHttp.NodeHost
                );
            string root =
                !string.IsNullOrWhiteSpace(data) ? Path.GetFullPath(data)
                : !string.IsNullOrWhiteSpace(world) ? Path.GetFullPath(world)
                : AppContext.BaseDirectory;
            return Path.Combine(root, "cluster", "unit-copies");
        }
    }

    private static string FileOf(long unit, long stamp) =>
        Path.Combine(
            Folder,
            "U-"
                + unit.ToString(CultureInfo.InvariantCulture)
                + "-"
                + stamp.ToString(CultureInfo.InvariantCulture)
                + ".json"
        );

    /// <summary>Background thread: makes the copies the Registry hands this node, for a second at most.</summary>
    internal static void Work(HttpClient client, string node, long epoch, Func<bool> stopping)
    {
        Stopwatch slice = Stopwatch.StartNew();
        while (
            !stopping()
            && slice.ElapsedMilliseconds < 1000
            && Sync.ServerSimulationRatio >= LaggingRatio
        )
        {
            try
            {
                if (!CopyOne(client, node, epoch, stopping))
                    return;
            }
            catch (Exception exception)
                when (exception
                        is HttpRequestException
                            or IOException
                            or InvalidDataException
                            or JsonException
                            or InvalidOperationException
                            or KeyNotFoundException
                            or FormatException
                )
            {
                MyLog.Default?.WriteLineAndConsole(
                    "[ClusterPlugin] unit copy unavailable: "
                        + SecretRedactor.Redact(exception.Message)
                );
                return;
            }
        }
    }

    private static bool CopyOne(HttpClient client, string node, long epoch, Func<bool> stopping)
    {
        string next = client
            .GetStringAsync(
                Gateway
                    + "/registry/unit-copies/next?node="
                    + Uri.EscapeDataString(node)
                    + "&epoch="
                    + epoch.ToString(CultureInfo.InvariantCulture)
            )
            .GetAwaiter()
            .GetResult();
        using JsonDocument directive = JsonDocument.Parse(next);
        if (directive.RootElement.ValueKind != JsonValueKind.Object)
            return false;
        if (
            directive.RootElement.TryGetProperty("Index", out JsonElement isIndex)
            && isIndex.ValueKind == JsonValueKind.True
        )
            return CopyIndex(client, node, epoch, stopping);
        long unit = directive.RootElement.GetProperty("Unit").GetInt64();
        long stamp = directive.RootElement.GetProperty("SaveId").GetProperty("Sequence").GetInt64();
        string checksum = directive.RootElement.GetProperty("Checksum").GetString();
        using HttpResponseMessage response = client
            .GetAsync(
                Gateway
                    + "/registry/unit-copies/save?unit="
                    + unit.ToString(CultureInfo.InvariantCulture)
                    + "&stamp="
                    + stamp.ToString(CultureInfo.InvariantCulture)
            )
            .GetAwaiter()
            .GetResult();
        if ((int)response.StatusCode == 409)
            return true; // a newer save replaced it: the next directive names that one
        response.EnsureSuccessStatusCode();
        string json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        using (JsonDocument save = JsonDocument.Parse(json))
            if (!Intact(save.RootElement, checksum))
                throw new InvalidDataException(
                    "unit " + unit + ": the body does not match its hash"
                );
        Directory.CreateDirectory(Folder);
        string path = FileOf(unit, stamp);
        WriteWhole(path, node, Encoding.UTF8.GetBytes(json));
        try
        {
            TrimFiles("U-" + unit.ToString(CultureInfo.InvariantCulture) + "-");
        }
        catch (IOException)
        {
            // another node of the host trims the same unit
        }
        if (stopping())
            return false;
        client
            .PostAsync(
                Gateway
                    + "/registry/unit-copies/holders?unit="
                    + unit.ToString(CultureInfo.InvariantCulture)
                    + "&stamp="
                    + stamp.ToString(CultureInfo.InvariantCulture)
                    + "&node="
                    + Uri.EscapeDataString(node)
                    + "&epoch="
                    + epoch.ToString(CultureInfo.InvariantCulture)
                    + "&location="
                    + Uri.EscapeDataString(path),
                null
            )
            .GetAwaiter()
            .GetResult()
            .EnsureSuccessStatusCode();
        return true;
    }

    /// <summary>The unit index (ClusterRegistry/UnitIndex.cs): the Registry's unit rows, ledgers, riders, ended units
    /// and character rows beside the save bodies, as <c>I-&lt;revision&gt;.json</c>, the newest <see cref="Keep"/>.</summary>
    private static bool CopyIndex(HttpClient client, string node, long epoch, Func<bool> stopping)
    {
        string json = client
            .GetStringAsync(Gateway + "/registry/unit-copies/index")
            .GetAwaiter()
            .GetResult();
        long revision;
        using (JsonDocument index = JsonDocument.Parse(json))
            revision = index.RootElement.GetProperty("Revision").GetInt64();
        Directory.CreateDirectory(Folder);
        string path = Path.Combine(
            Folder,
            "I-" + revision.ToString(CultureInfo.InvariantCulture) + ".json"
        );
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        WriteWhole(path, node, bytes);
        try
        {
            TrimFiles("I-");
        }
        catch (IOException)
        {
            // another node of the host trims too
        }
        if (stopping())
            return false;
        client
            .PostAsync(
                Gateway
                    + "/registry/unit-copies/holders?index="
                    + revision.ToString(CultureInfo.InvariantCulture)
                    + "&bytes="
                    + bytes.Length.ToString(CultureInfo.InvariantCulture)
                    + "&node="
                    + Uri.EscapeDataString(node)
                    + "&epoch="
                    + epoch.ToString(CultureInfo.InvariantCulture),
                null
            )
            .GetAwaiter()
            .GetResult()
            .EnsureSuccessStatusCode();
        return true;
    }

    private static void WriteWhole(string path, string node, byte[] bytes)
    {
        string partial = path + "." + node + ".partial"; // nodes of one host share the folder
        using (
            var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None)
        )
        {
            file.Write(bytes, 0, bytes.Length);
            file.Flush(true);
        }
        File.Move(partial, path, overwrite: true);
    }

    private static bool Intact(JsonElement save, string checksum) =>
        string.Equals(
            Convert.ToHexString(
                SHA256.HashData(Convert.FromBase64String(save.GetProperty("Body").GetString()))
            ),
            checksum ?? save.GetProperty("Sha256").GetString(),
            StringComparison.OrdinalIgnoreCase
        );

    /// <summary>Deletes all but the newest <see cref="Keep"/> files named <paramref name="prefix"/> and a number.</summary>
    private static void TrimFiles(string prefix)
    {
        foreach (
            string older in Directory
                .GetFiles(Folder, prefix + "*.json")
                .Select(path =>
                    (
                        Path: path,
                        Stamp: long.TryParse(
                            Path.GetFileNameWithoutExtension(path).Substring(prefix.Length),
                            NumberStyles.None,
                            CultureInfo.InvariantCulture,
                            out long stamp
                        )
                            ? stamp
                            : long.MaxValue
                    )
                )
                .OrderByDescending(x => x.Stamp)
                .Skip(Keep)
                .Select(x => x.Path)
        )
            File.Delete(older);
    }

    /// <summary>
    /// The unit's current save from this host's copy: the gzip'd builders, the grid count, the stamp and the offline
    /// profiles. Null when the Registry has no save, this node holds no copy at that stamp, or the copy is damaged; the
    /// caller then reads the save from the Registry.
    /// </summary>
    internal static (
        byte[] Body,
        int Grids,
        long Stamp,
        byte[] Profiles,
        long WallTicks
    )? LocalSave(long unit)
    {
        try
        {
            using JsonDocument answer = JsonDocument.Parse(
                ClusterRuntime
                    .RegistryClient.GetStringAsync(
                        Gateway
                            + "/registry/unit-copies/stamp?unit="
                            + unit.ToString(CultureInfo.InvariantCulture)
                    )
                    .GetAwaiter()
                    .GetResult()
            );
            long stamp = answer.RootElement.GetProperty("stamp").GetInt64();
            string path = FileOf(unit, stamp);
            if (stamp == 0 || !File.Exists(path))
                return null;
            using JsonDocument save = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement root = save.RootElement;
            if (root.GetProperty("Stamp").GetInt64() != stamp || !Intact(root, null))
                return null;
            string profiles =
                root.TryGetProperty("Profiles", out JsonElement p)
                && p.ValueKind == JsonValueKind.String
                    ? p.GetString()
                    : null;
            MyLog.Default?.WriteLineAndConsole(
                "[ClusterPlugin] unit " + unit + " loads from this host's copy at stamp " + stamp
            );
            return (
                Convert.FromBase64String(root.GetProperty("Body").GetString()),
                root.GetProperty("Grids").GetInt32(),
                stamp,
                profiles == null ? null : Convert.FromBase64String(profiles),
                root.GetProperty("WallTicks").GetInt64()
            );
        }
        catch (Exception exception)
            when (exception
                    is HttpRequestException
                        or IOException
                        or JsonException
                        or InvalidOperationException
                        or KeyNotFoundException
                        or FormatException
            )
        {
            return null;
        }
    }
}
