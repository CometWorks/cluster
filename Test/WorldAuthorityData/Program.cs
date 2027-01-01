using System;
using System.IO;
using ClusterPlugin;

string root = Path.Combine(Path.GetTempPath(), "wa-data-" + Guid.NewGuid());
string a = Path.Combine(root, "a"),
    b = Path.Combine(root, "b");
void Write(string data, string file, string text)
{
    string path = Path.Combine(data, file);
    Directory.CreateDirectory(Path.GetDirectoryName(path));
    File.WriteAllText(path, text);
}
void Check(bool value, string what)
{
    if (!value)
        throw new InvalidOperationException(what);
}
string Text(string data, string file) =>
    File.Exists(Path.Combine(data, file)) ? File.ReadAllText(Path.Combine(data, file)) : null;
try
{
    Write(a, "cluster/voxel/planet/1.vjr", "new");
    Write(a, "cluster/voxel/planet/2.vjr", "newer");
    Write(a, "cluster/voxel/planet/3.vjr.tmp", "torn");
    Write(a, "cluster/voxel/base/planet/base-1.vx2", "base");
    Write(a, "cluster/voxel/operations.oplog", "ids");
    Write(a, "cluster/voxel/reset/ledger.json", "ledger");
    Write(a, "premade-world/Storage/mod/a.xml", "premade");
    Write(a, "premade-world/Storage/mod/b.xml", "premade");
    Write(a, "Saves/world/Storage/mod/a.xml", "saved");
    Write(a, "Storage/mod/local.xml", "local");
    Write(b, "cluster/voxel/planet/1.vjr", "old");
    Write(b, "cluster/voxel/moon/7.vjr", "old");
    Write(b, "Saves/world/Storage/mod/gone.xml", "old");
    Write(b, "Saves/world/Sandbox.sbc", "world");
    Write(b, "cluster/voxel.taking-over/planet/9.vjr", "cut short");

    int files = WorldAuthorityData.Copy(a, b, "world");
    Check(files == 5, "journal files: " + files);
    Check(
        Text(b, "cluster/voxel/planet/1.vjr") == "new",
        "the source's journal replaces the old one"
    );
    Check(Text(b, "cluster/voxel/planet/2.vjr") == "newer", "with every entry");
    Check(Text(b, "cluster/voxel/planet/9.vjr") == null, "a copy cut short leaves nothing");
    Check(Text(b, "cluster/voxel/planet/3.vjr.tmp") == null, "a torn write is not copied");
    Check(Text(b, "cluster/voxel/moon/7.vjr") == null, "and no old entry stays");
    Check(Text(b, "cluster/voxel/base/planet/base-1.vx2") == "base", "bases come along");
    Check(Text(b, "cluster/voxel/reset/ledger.json") == "ledger", "and the reset ledger");
    foreach (string folder in new[] { "premade-world/Storage", "Saves/world/Storage" })
        Check(
            Text(b, folder + "/mod/a.xml") == "saved"
                && Text(b, folder + "/mod/b.xml") == "premade",
            "saved mod Storage over premade in " + folder
        );
    Check(Text(b, "Saves/world/Storage/mod/gone.xml") == null, "old mod Storage goes");
    Check(Text(b, "Saves/world/Sandbox.sbc") == "world", "the world itself stays");
    Check(Text(b, "Storage/mod/local.xml") == "local", "local mod Storage");

    // The two slots share no writable file: the new World Authority's changes stay out of the old slot, the rollback.
    File.AppendAllText(Path.Combine(b, "cluster/voxel/operations.oplog"), "+1");
    File.WriteAllText(Path.Combine(b, "cluster/voxel/planet/2.vjr.tmp"), "stub");
    File.Move(
        Path.Combine(b, "cluster/voxel/planet/2.vjr.tmp"),
        Path.Combine(b, "cluster/voxel/planet/2.vjr"),
        true
    );
    File.AppendAllText(Path.Combine(b, "Storage/mod/local.xml"), "+1");
    Check(
        Text(a, "cluster/voxel/operations.oplog") == "ids",
        "the source's operation log is untouched"
    );
    Check(Text(a, "cluster/voxel/planet/2.vjr") == "newer", "and its journal");
    Check(Text(a, "Storage/mod/local.xml") == "local", "and its mod Storage");

    WorldAuthorityData.Copy(b, a, "world");
    Check(Text(a, "cluster/voxel/operations.oplog") == "ids+1", "the way back brings the new data");
    bool refused = false;
    try
    {
        WorldAuthorityData.Copy(Path.Combine(root, "missing"), a, "world");
    }
    catch (DirectoryNotFoundException)
    {
        refused = true;
    }
    Check(
        refused && Text(a, "cluster/voxel/planet/1.vjr") == "new",
        "a missing source changes nothing"
    );
    Console.WriteLine("world authority data: OK");
}
finally
{
    if (Directory.Exists(root))
        Directory.Delete(root, true);
}
