using System.Text.Json;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>SE-3423: the store audit after a commit compares a bounded amount of a table with large rows, and still
    /// comes to every row.</summary>
    private static void TestStoreAuditBytes()
    {
        const int Units = 60,
            BodyBytes = 300_000;
        string directory = Path.Combine(Path.GetTempPath(), "cluster-registry-" + Guid.NewGuid());
        bool verify = GatewayRegistry.VerifyStoreAfterWrite;
        // It reloads the whole store after each write and would refuse the untracked change below.
        GatewayRegistry.VerifyStoreAfterWrite = false;
        try
        {
            using var registry = new GatewayRegistry(directory, Admission);
            NodeRegistration node = Register(registry, "audited", "one", Guid.NewGuid());
            var body = new byte[BodyBytes];
            for (int unit = 1; unit <= Units; unit++)
            {
                registry.CreateUnit(unit, node.Node);
                Random.Shared.NextBytes(body);
                registry.SaveUnit(unit, node.Node, node.Epoch, 1, 1, 1, body, durable: true);
            }
            long Commit()
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                registry.TestPersist();
                registry.Flush();
                return GC.GetAllocatedBytesForCurrentThread() - before;
            }
            long most = Enumerable.Range(0, Units).Max(_ => Commit());
            Console.WriteLine($"store-audit-bytes: a commit allocated at most {most >> 10} KB");
            Assert(most < 4 << 20);

            Assert(registry.StoreAuditRepairs == 0);
            registry.UnitSaveOf(Units)!.Grids++;
            for (int commit = 0; commit < 2 * Units && registry.StoreAuditRepairs == 0; commit++)
                Commit();
            Assert(registry.StoreAuditRepairs == 1);
        }
        finally
        {
            GatewayRegistry.VerifyStoreAfterWrite = verify;
            Directory.Delete(directory, true);
        }
    }

    /// <summary>SE-3423: a save's long texts are written as the default would write them, without its scratch buffer.
    /// Other bytes would make the audit report and rewrite every stored save.</summary>
    private static void TestLongSaveText()
    {
        foreach (int length in new[] { 0, 1, 6_144, 6_145, 3_000_000 })
        {
            var body = new byte[length];
            new Random(length).NextBytes(body);
            var save = new UnitSave { Body = Convert.ToBase64String(body) };
            long before = GC.GetAllocatedBytesForCurrentThread();
            string json = JsonSerializer.Serialize(save);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine(
                $"long-save-text: {save.Body.Length} characters, {allocated >> 10} KB allocated"
            );
            Assert(json.Contains("\"Body\":" + JsonSerializer.Serialize(save.Body) + ","));
            Assert(json.Contains("\"Profiles\":null,"));
            Assert(JsonSerializer.Deserialize<UnitSave>(json)!.Body == save.Body);
            Assert(allocated < (1 << 20) + 7L * save.Body.Length);
        }
        try
        {
            SecretRedactor.Configure(["bench-secret"]);
            string answer = JsonSerializer.Serialize(
                new UnitSave { Body = "a bench-secret b" },
                DirectGateway.RedactingJson
            );
            Assert(answer.Contains("[REDACTED]") && !answer.Contains("bench-secret"));
        }
        finally
        {
            SecretRedactor.ConfigureFromEnvironment();
        }
    }
}
