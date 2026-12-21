using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2946: a new world starts on units. <c>--convert-units apply --fresh</c> makes a registry in unit format 2 from
    /// a seed's unit output, the same bytes for the same seed, with no WAL left; it refuses a registry that holds
    /// anything. A registry that starts empty is format 2, and one before format 2 that still holds a partition row is
    /// refused with the conversion to run.
    /// </summary>
    private static void TestConvertFresh()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("convert-fresh: " + what);
        }
        string root = Directory.CreateTempSubdirectory("gw-selftest-fresh-").FullName;
        try
        {
            string seed = Path.Combine(root, "seed");
            Directory.CreateDirectory(seed);
            File.WriteAllText(
                Path.Combine(seed, "result.json"),
                """{"DryRun":false,"Format":2,"Saves":[],"Problems":[]}"""
            );
            string Unit(long id, double x) =>
                System.Text.Json.JsonSerializer.Serialize(
                    new
                    {
                        Unit = id,
                        Partition = 0,
                        Grids = new[] { id + 1000 },
                        Members = new[] { id + 1000 },
                        Entities = 1,
                        Sphere = new[] { x, 0, 0, 50 },
                        Body = Convert.ToBase64String(new byte[] { 1, 2, (byte)id }),
                    }
                );
            File.WriteAllLines(Path.Combine(seed, "units.jsonl"), [Unit(11, 0), Unit(12, 5000)]);
            File.WriteAllText(Path.Combine(seed, "characters.jsonl"), "");

            string one = Path.Combine(root, "one", "registry");
            string two = Path.Combine(root, "two");
            Directory.CreateDirectory(two);
            // Quasar's seed marker sits in the registry folder.
            File.WriteAllText(Path.Combine(two, ".quasar-seed.json"), "{}");
            Check(
                GatewayRegistry.ConvertUnits(["apply", "--fresh", one, seed]) == 0,
                "the first fresh apply succeeds"
            );
            Check(
                GatewayRegistry.ConvertUnits(["apply", "--fresh", two, seed]) == 0,
                "a fresh apply beside a seed marker succeeds"
            );
            string db = RegistryStore.FileName;
            Check(
                !File.Exists(Path.Combine(one, db + "-wal"))
                    || new FileInfo(Path.Combine(one, db + "-wal")).Length == 0,
                "no WAL is left"
            );
            Check(
                SHA256
                    .HashData(File.ReadAllBytes(Path.Combine(one, db)))
                    .SequenceEqual(SHA256.HashData(File.ReadAllBytes(Path.Combine(two, db)))),
                "the same seed gives the same registry.db"
            );
            bool refused;
            try
            {
                GatewayRegistry.ConvertUnits(["apply", "--fresh", one, seed]);
                refused = false;
            }
            catch (InvalidOperationException)
            {
                refused = true;
            }
            Check(refused, "a registry that holds units is refused");
            Check(
                System.Text.Json.JsonSerializer.Deserialize<int>(
                    RegistryStore.PeekState(one, "UnitFormat")!
                ) == 2,
                "the fresh registry is in unit format 2"
            );
            Check(
                Rows(one, "Units") == 2 && Rows(one, "UnitSaves") == 2,
                "both units have a row and a save"
            );
            using (var registry = new GatewayRegistry(one, Admission)) { }

            // An empty registry starts in unit format 2.
            string empty = Path.Combine(root, "empty");
            using (var registry = new GatewayRegistry(empty, Admission))
                registry.Flush();
            Check(
                System.Text.Json.JsonSerializer.Deserialize<int>(
                    RegistryStore.PeekState(empty, "UnitFormat")!
                ) == 2,
                "an empty registry starts in unit format 2"
            );
            // One before format 2 that still holds a partition row is refused, naming the conversion.
            using (
                var connection = new SqliteConnection(
                    new SqliteConnectionStringBuilder
                    {
                        DataSource = Path.Combine(empty, db),
                        Pooling = false,
                    }.ToString()
                )
            )
            {
                connection.Open();
                using SqliteCommand command = connection.CreateCommand();
                command.CommandText =
                    "UPDATE state SET v = CAST('0' AS BLOB) WHERE k = 'UnitFormat';"
                    + "INSERT INTO \"Partitions\"(k, v) VALUES('7', CAST('{\"Generation\":1}' AS BLOB));";
                command.ExecuteNonQuery();
            }
            string? message = null;
            try
            {
                using var registry = new GatewayRegistry(empty, Admission);
            }
            catch (InvalidOperationException e)
            {
                message = e.Message;
            }
            Check(
                message?.Contains("--convert-units") == true,
                "a registry that still holds partitions is refused: " + message
            );
            Console.WriteLine("convert-fresh: seed to format 2, deterministic, refusals");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Environment.GetEnvironmentVariable("CONVERT_FRESH_KEEP") == null)
                Directory.Delete(root, true);
            else
                Console.WriteLine("convert-fresh: kept " + root);
        }

        static long Rows(string directory, string table)
        {
            using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = Path.Combine(directory, RegistryStore.FileName),
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                }.ToString()
            );
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
            return (long)command.ExecuteScalar()!;
        }
    }
}
