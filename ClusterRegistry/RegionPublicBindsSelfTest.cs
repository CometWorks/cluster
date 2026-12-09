using System.Net;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    /// <summary>
    /// SE-2199: the production multi-region shape. Cluster addresses and CLUSTER_INTERNAL_NETWORKS are on the VPN
    /// subnet only, and the Steam binds of the main and the region relay are public addresses or 0.0.0.0 outside it.
    /// The Gateway accepts that; only a Direct Transport frontend (accept-all, test only) must bind an internal
    /// network, and a public one is refused with a message that says so.
    /// </summary>
    private static void TestRegionPublicBinds()
    {
        string directory = Directory.CreateTempSubdirectory("region-public-binds-").FullName;
        try
        {
            string relays = Path.Combine(directory, "region-relays.json");
            void WriteRelay(string steam, string? direct) =>
                File.WriteAllText(
                    relays,
                    $$"""
                    {"relays": [{"id": "eu-host", "region": "eu", "ipcListen": "10.99.0.1:27216",
                      "steam": "{{steam}}"{{(
                        direct == null ? "" : $", \"direct\": \"{direct}\""
                    )}}}]}
                    """
                );
            Dictionary<string, string> environment = new()
            {
                ["CLUSTER_INTERNAL_NETWORKS"] = "10.99.0.0/24",
                ["CLUSTER_ADMIN_TOKEN"] = CurrentToken,
                ["CLUSTER_JOIN_TOKEN_CURRENT"] = CurrentToken,
            };
            GatewayOptions Parse(string steam, params string[] extra) =>
                GatewayOptions.Parse(
                    [
                        "--steam",
                        steam,
                        "--backend",
                        "10.99.0.1:28417",
                        "--control",
                        "10.99.0.1:28016",
                        "--relay",
                        "external",
                        "--relay-socket",
                        Path.Combine(directory, "relay.sock"),
                        "--region-relays",
                        relays,
                        .. extra,
                    ],
                    name => environment.GetValueOrDefault(name)
                );
            string Refusal(Func<GatewayOptions> parse)
            {
                try
                {
                    parse();
                }
                catch (ArgumentException e)
                {
                    return e.Message;
                }
                return "";
            }

            foreach (
                (string mainSteam, string regionSteam) in new[]
                {
                    ("0.0.0.0:27016", "0.0.0.0:27016"),
                    ("203.0.113.10:27016", "198.51.100.20:27016"),
                }
            )
            {
                WriteRelay(regionSteam, null);
                GatewayOptions options = Parse(mainSteam);
                bool ok =
                    options.SteamListen?.ToString() == mainSteam
                    && options.RegionRelays is [{ Direct: null } relay]
                    && relay.Steam?.ToString() == regionSteam
                    && relay.IpcListen.Address.Equals(IPAddress.Parse("10.99.0.1"));
                Console.WriteLine(
                    $"region-public-binds: {(ok ? "PASS" : "FAIL")} VPN-only internal networks, main Steam {mainSteam}, region Steam {regionSteam}: accepted"
                );
                Assert(ok);
            }

            // A Direct frontend on a region relay's public (or LAN, outside the VPN) address is refused.
            environment["CLUSTER_ALLOW_TEST_ACCEPT_ALL"] = "true";
            WriteRelay("198.51.100.20:27016", "198.51.100.20:27116");
            string message = Refusal(() => Parse("0.0.0.0:27016"));
            bool refused =
                message.Contains("region relay eu-host", StringComparison.Ordinal)
                && message.Contains("Direct frontend", StringComparison.Ordinal)
                && message.Contains("198.51.100.20", StringComparison.Ordinal)
                && message.Contains("CLUSTER_INTERNAL_NETWORKS", StringComparison.Ordinal);
            Console.WriteLine(
                $"region-public-binds: {(refused ? "PASS" : "FAIL")} a region relay's Direct frontend on a public address is refused: {message}"
            );
            Assert(refused);

            // The main relay's Direct frontend likewise.
            WriteRelay("198.51.100.20:27016", null);
            message = Refusal(() =>
                Parse("0.0.0.0:27016", "--direct", "--listen", "203.0.113.10:27116")
            );
            refused =
                message.Contains(
                    "--direct refuses the publicly reachable interface",
                    StringComparison.Ordinal
                ) && message.Contains("203.0.113.10", StringComparison.Ordinal);
            Console.WriteLine(
                $"region-public-binds: {(refused ? "PASS" : "FAIL")} the main Direct frontend on a public address is refused: {message}"
            );
            Assert(refused);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
