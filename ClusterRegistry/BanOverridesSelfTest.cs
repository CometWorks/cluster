using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace ClusterRegistry;

internal static partial class SelfTest
{
    // #1859: admin bans and unbans are explicit overrides of admission.json's bans and survive a Gateway restart in
    // both directions. Real admin HTTP and DirectGateway startup; each "restart" is a new DirectGateway on the same
    // registry directory and admission config.
    private static void TestBanOverridesRestart()
    {
        const ulong Configured = 76561198000000010,
            Legacy = 76561198000000011,
            Fresh = 76561198000000012;
        string directory = Directory.CreateTempSubdirectory("ban-overrides-").FullName;
        string admission = Path.Combine(directory, "admission.json");
        string registryDirectory = Path.Combine(directory, "registry");
        string storePath = Path.Combine(registryDirectory, "admission-bans.json");
        File.WriteAllText(admission, $"{{\"banned\":[{Configured}]}}");
        // A store written before #1859: only "banned", holding every banned id (the configured one included).
        Directory.CreateDirectory(registryDirectory);
        File.WriteAllText(storePath, $"{{\"banned\":[{Configured},{Legacy}]}}");

        int keys = 0;
        try
        {
            // Legacy file loads: both ids banned.
            Run(book =>
            {
                Assert(book.IsBanned(Configured) && book.IsBanned(Legacy) && !book.IsBanned(Fresh));
            });

            // Configured ban -> API unban; a non-configured id is banned; the legacy ban is lifted.
            Run(
                _ => { },
                (admin, book) =>
                {
                    admin($"/admission/bans/{Configured}", "DELETE", null);
                    admin("/admission/bans", "POST", $"{{\"userId\":{Fresh}}}");
                    admin($"/admission/bans/{Legacy}", "DELETE", null);
                    Assert(
                        !book.IsBanned(Configured) && book.IsBanned(Fresh) && !book.IsBanned(Legacy)
                    );
                }
            );
            // -> Gateway restart: the configured id stays unbanned, the API ban stays.
            Run(book =>
            {
                Assert(
                    !book.IsBanned(Configured) && book.IsBanned(Fresh) && !book.IsBanned(Legacy)
                );
            });
            using (var stored = JsonDocument.Parse(File.ReadAllText(storePath)))
                Assert(
                    stored.RootElement.GetProperty("unbanned").EnumerateArray().Single().GetUInt64()
                        == Configured
                );

            // The reverse: API ban of the unbanned configured id, API unban of the API-banned id, restart.
            Run(
                _ => { },
                (admin, book) =>
                {
                    admin("/admission/bans", "POST", $"{{\"userId\":{Configured}}}");
                    admin($"/admission/bans/{Fresh}", "DELETE", null);
                    Assert(book.IsBanned(Configured) && !book.IsBanned(Fresh));
                }
            );
            Run(book =>
            {
                Assert(
                    book.IsBanned(Configured) && !book.IsBanned(Fresh) && !book.IsBanned(Legacy)
                );
            });
            Console.WriteLine(
                "Ban overrides (#1859): legacy store, configured ban -> API unban -> restart and the reverse passed."
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }

        // One Gateway lifetime: check the book as started, then issue admin requests.
        void Run(
            Action<AdmissionBook> check,
            Action<Action<string, string, string?>, AdmissionBook>? actions = null
        )
        {
            int control = FreeTcpPort();
            var options = new GatewayOptions(
                new(IPAddress.Loopback, FreeUdpPort()),
                new(IPAddress.Loopback, FreeUdpPort()),
                new(IPAddress.Loopback, control),
                false,
                null,
                null,
                null,
                registryDirectory,
                TimeSpan.FromMinutes(10),
                Admission,
                "manage",
                [],
                AdmissionConfig: admission
            );
            using var gateway = new DirectGateway(options);
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var book = (AdmissionBook)
                typeof(DirectGateway).GetField("_admission", flags)!.GetValue(gateway)!;
            check(book);
            if (actions == null)
                return;
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{control}/");
            listener.Start();
            var dispatch = typeof(DirectGateway).GetMethod("HandleControl", flags)!;
            var thread = new Thread(() =>
            {
                while (listener.IsListening)
                {
                    HttpListenerContext c;
                    try
                    {
                        c = listener.GetContext();
                    }
                    catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
                    {
                        break;
                    }
                    dispatch.Invoke(gateway, [c]);
                }
            })
            {
                IsBackground = true,
            };
            thread.Start();
            try
            {
                using var http = new HttpClient();
                actions(
                    (path, method, body) =>
                    {
                        using var request = new HttpRequestMessage(
                            new HttpMethod(method),
                            $"http://127.0.0.1:{control}/admin/v1" + path
                        );
                        request.Headers.Add("Authorization", "Bearer manage");
                        request.Headers.Add("Idempotency-Key", "ban-overrides-" + keys++);
                        if (body != null)
                            request.Content = new StringContent(
                                body,
                                Encoding.UTF8,
                                "application/json"
                            );
                        using var response = http.Send(request);
                        using var json = JsonDocument.Parse(response.Content.ReadAsStream());
                        Assert(
                            (int)response.StatusCode == 200
                                && json.RootElement.GetProperty("data")
                                    .GetProperty("state")
                                    .GetString() == "Succeeded"
                        );
                    },
                    book
                );
            }
            finally
            {
                listener.Stop();
                thread.Join(2000);
            }
        }
    }
}
