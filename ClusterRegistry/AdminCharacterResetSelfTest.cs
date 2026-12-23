using System.Net;
using System.Reflection;
using System.Text.Json;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

/// <summary>
/// SE-2945: characterReset=v1 over HTTP. <c>POST /admin/v1/characters/{client}/reset</c> drops a client's character unit
/// row as a durable operation, a replay with the same key answers the same operation, and a client without a row
/// answers <c>dropped: false</c>.
/// </summary>
internal static partial class SelfTest
{
    private static void TestAdminCharacterReset()
    {
        using var bed = new UnitBed();
        bed.Pass(TimeSpan.FromSeconds(1));
        Report(bed, "two", Body(bed.NowMs));
        Check(bed.Registry.CharacterUnits().ContainsKey(CharacterClient), "the client has a row");

        int control = FreeTcpPort();
        var options = new GatewayOptions(
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, FreeUdpPort()),
            new(IPAddress.Loopback, control),
            false,
            null,
            null,
            null,
            null,
            TimeSpan.FromMinutes(10),
            Admission,
            null,
            []
        );
        using var gateway = new DirectGateway(options);
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        typeof(DirectGateway).GetField("_registry", flags)!.SetValue(gateway, bed.Registry);
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{control}/");
        listener.Start();
        var dispatch = typeof(DirectGateway).GetMethod("HandleControl", flags)!;
        var thread = new Thread(() =>
        {
            while (listener.IsListening)
            {
                try
                {
                    dispatch.Invoke(gateway, [listener.GetContext()]);
                }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
                {
                    break;
                }
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();
        using var http = new HttpClient();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        };
        (int Status, Admin.AdminOperation? Operation) Reset(string client, string key)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"http://127.0.0.1:{control}/admin/v1/characters/{client}/reset"
            )
            {
                Content = new StringContent("{}"),
            };
            request.Headers.Add("Idempotency-Key", key);
            using var response = http.Send(request);
            string body = response.Content.ReadAsStringAsync().Result;
            return (
                (int)response.StatusCode,
                response.IsSuccessStatusCode
                    ? JsonSerializer
                        .Deserialize<Admin.AdminEnvelope<Admin.AdminOperation>>(body, json)!
                        .Data
                    : null
            );
        }
        try
        {
            var (status, first) = Reset(CharacterClient.ToString(), "reset-1");
            Check(
                status == 200
                    && first
                        is {
                            Kind: "character-reset",
                            State: Admin.AdminOperationState.Succeeded,
                            Result: { } result
                        }
                    && result["dropped"] == "true"
                    && result["node"] == "two"
                    && result["client"] == CharacterClient.ToString(),
                $"the reset drops the row: {status} {JsonSerializer.Serialize(first)}"
            );
            Check(!bed.Registry.CharacterUnits().ContainsKey(CharacterClient), "the row is gone");
            var (_, replay) = Reset(CharacterClient.ToString(), "reset-1");
            Check(replay?.OperationId == first!.OperationId, "a replay answers the same operation");
            var (_, again) = Reset(CharacterClient.ToString(), "reset-2");
            Check(
                again is { State: Admin.AdminOperationState.Succeeded, Result: { } r }
                    && r["dropped"] == "false",
                "a client without a row answers dropped: false"
            );
            Check(Reset("0", "reset-3").Status == 400, "client 0 is refused");
            using var capabilities = http.GetAsync(
                $"http://127.0.0.1:{control}/admin/v1/capabilities"
            ).Result;
            Check(
                capabilities.Content.ReadAsStringAsync().Result.Contains("\"characterReset\""),
                "capabilities name characterReset"
            );
        }
        finally
        {
            listener.Stop();
        }

        static void Check(bool ok, string what)
        {
            if (!ok)
                throw new InvalidOperationException("admin-character-reset: " + what);
        }
    }
}
