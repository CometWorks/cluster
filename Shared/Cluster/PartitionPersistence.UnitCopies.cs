using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VRage.Utils;

namespace ClusterPlugin;

/// <summary>
/// SE-2942: this node's part of the unit save copies (ClusterRegistry/UnitSaveDurability.cs). A unit directive from
/// <c>/registry/replicas?units=1</c> names a unit and the stamp of its save; the node reads the save from the Gateway,
/// checks its body against the hash, writes it to <c>unit-copies/U-&lt;unit&gt;-&lt;stamp&gt;.json</c> in its store
/// (fsynced, then renamed into place), deletes its older copies of the unit and reports the copy. The Registry hands
/// these only to nodes on another host than its own, so the copies are what is left of the units if that host is lost
/// (<c>ClusterRegistry --import-unit-copies</c>).
/// </summary>
internal sealed partial class PartitionPersistence
{
    private string UnitCopyFolder => Path.Combine(m_root, "unit-copies");

    /// <summary>Copies one unit save; true when a copy was written and registered.</summary>
    private bool ReplicateUnit(HttpClient client, JsonElement directive)
    {
        long unit = directive.GetProperty("Unit").GetInt64();
        long stamp = directive.GetProperty("SaveId").GetProperty("Sequence").GetInt64();
        string checksum = directive.GetProperty("Checksum").GetString();
        string json;
        try
        {
            using JsonDocument save = Get(
                client,
                "/registry/unit-copies/save?unit="
                    + unit.ToString(CultureInfo.InvariantCulture)
                    + "&stamp="
                    + stamp.ToString(CultureInfo.InvariantCulture)
            );
            json = save.RootElement.GetRawText();
            string body = save.RootElement.GetProperty("Body").GetString();
            string hash = Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(body)));
            if (!string.Equals(hash, checksum, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("the body does not match its hash");
        }
        catch (Exception exception)
            when (exception
                    is HttpRequestException
                        or InvalidDataException
                        or InvalidOperationException
                        or FormatException
                        or KeyNotFoundException
            )
        {
            // A newer save replaced it (409): the next directive names that one.
            MyLog.Default?.WriteLineAndConsole(
                "[ClusterPlugin] unit copy of "
                    + unit
                    + "/"
                    + stamp
                    + " skipped: "
                    + SecretRedactor.Redact(exception.Message)
            );
            return false;
        }
        Directory.CreateDirectory(UnitCopyFolder);
        string name = "U-" + unit.ToString(CultureInfo.InvariantCulture) + "-";
        string path = Path.Combine(
            UnitCopyFolder,
            name + stamp.ToString(CultureInfo.InvariantCulture) + ".json"
        );
        string partial = path + ".partial";
        using (
            var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None)
        )
        {
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            file.Write(bytes, 0, bytes.Length);
            file.Flush(true);
        }
        if (File.Exists(path))
            File.Delete(path);
        File.Move(partial, path);
        if (m_closed || m_exitRequested)
            return false;
        Post(
                client,
                "/registry/unit-copies/holders?unit="
                    + unit.ToString(CultureInfo.InvariantCulture)
                    + "&stamp="
                    + stamp.ToString(CultureInfo.InvariantCulture)
                    + "&node="
                    + Uri.EscapeDataString(m_node)
                    + "&epoch="
                    + m_nodeEpoch.ToString(CultureInfo.InvariantCulture)
                    + "&location="
                    + Uri.EscapeDataString(path)
            )
            .Dispose();
        // Only the newest copy of a unit is kept here; an older one is never asked for again.
        foreach (string older in Directory.GetFiles(UnitCopyFolder, name + "*.json"))
            if (
                older != path
                && long.TryParse(
                    Path.GetFileNameWithoutExtension(older).Substring(name.Length),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out long olderStamp
                )
                && olderStamp < stamp
            )
                File.Delete(older);
        return true;
    }
}
