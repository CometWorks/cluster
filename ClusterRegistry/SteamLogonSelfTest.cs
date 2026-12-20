using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

/// <summary>SE-2104 (steamLogon=v1): the logon state the admin status reports, the gateway-rs wire it is read from,
/// and the login token, which leaves the environment at start and appears in no status, log line or redacted
/// output.</summary>
internal static partial class SelfTest
{
    private static void TestSteamLogon()
    {
        static void Check(bool value, string what)
        {
            if (!value)
                throw new InvalidOperationException("steam-logon: " + what);
        }

        // The tracker: the rules steam.rs Logon keeps.
        DateTimeOffset now = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000);
        var tracker = new SteamLogonTracker(token: true, () => now);
        Admin.SteamLogonStatus start = tracker.Snapshot();
        Check(
            start
                is {
                    Mode: Admin.SteamLogonMode.Token,
                    State: Admin.SteamLogonState.Connecting,
                    Retrying: true,
                    LastResult: null,
                    ServerSteamId: null
                },
            "a logon starts connecting"
        );
        now = now.AddSeconds(5);
        tracker.Failed(102, retrying: false);
        Admin.SteamLogonStatus failed = tracker.Snapshot();
        Check(
            failed
                is {
                    State: Admin.SteamLogonState.Failed,
                    LastResult: 102,
                    LastResultName: "GSLTDenied",
                    Retrying: false,
                    ServerSteamId: null
                }
                && failed.ChangedAt == now,
            "a rejected token is failed, not retrying"
        );
        now = now.AddSeconds(5);
        tracker.Connected(90_000_000_000_000_001);
        Check(
            tracker.Snapshot()
                is {
                    State: Admin.SteamLogonState.Connected,
                    ServerSteamId: 90_000_000_000_000_001,
                    LastResult: 102,
                    Retrying: false
                },
            "a connect names the SteamID and keeps the last failure"
        );
        tracker.Lost(34);
        Check(
            tracker.Snapshot()
                is {
                    State: Admin.SteamLogonState.Connecting,
                    LastResultName: "LogonSessionReplaced",
                    Retrying: true,
                    ServerSteamId: null
                },
            "a lost logon connects again"
        );
        tracker.Failed(3, retrying: true);
        DateTimeOffset changed = tracker.Snapshot().ChangedAt;
        now = now.AddSeconds(5);
        tracker.Failed(16, retrying: true);
        Check(
            tracker.Snapshot().ChangedAt == changed
                && tracker.Snapshot().LastResultName == "Timeout",
            "a failure after a failure keeps the time the state changed"
        );
        Check(SteamLogonTracker.ResultName(9999) == "EResult9999", "an unnamed EResult");
        Check(
            new SteamLogonTracker(token: false).Snapshot().Mode == Admin.SteamLogonMode.Anonymous,
            "anonymous mode"
        );

        // gateway-rs's logon object (steam.rs Logon::json), and the in-process frontend's, which has the same shape.
        Admin.SteamLogonStatus? parsed = SteamLogonTracker.Parse(
            JsonDocument
                .Parse(
                    """{"mode":"token","state":"failed","lastResult":102,"lastResultName":"GSLTDenied","retrying":false,"serverSteamId":null,"changedAtUnixMs":1800000005000}"""
                )
                .RootElement
        );
        Check(parsed == failed, "gateway-rs's logon reads as the in-process one: " + parsed);
        Admin.SteamLogonStatus connected = new(
            Admin.SteamLogonMode.Anonymous,
            Admin.SteamLogonState.Connected,
            null,
            null,
            false,
            90_000_000_000_000_001,
            now
        );
        Check(
            SteamLogonTracker.Parse(
                JsonSerializer.SerializeToElement(SteamLogonTracker.Wire(connected))
            ) == connected,
            "the in-process Wire round-trips"
        );
        Check(
            SteamLogonTracker.Parse(JsonDocument.Parse("""{"mode":"x"}""").RootElement) == null
                && SteamLogonTracker.Parse(JsonDocument.Parse("null").RootElement) == null,
            "an unreadable logon is unknown"
        );

        // The admin status: a failed logon is a Warning with steamLogonFailed; the others change no severity.
        string directory = Path.Combine(
            Path.GetTempPath(),
            "cluster-gateway-steam-logon-self-test-" + Guid.NewGuid()
        );
        try
        {
            using GatewayRegistry registry = new(directory, Admission);
            Admin.ClusterStatus status = registry.AdminStatus(0);
            Admin.ClusterStatus withFailure = DirectGateway.WithSteamLogon(status, failed);
            Check(
                withFailure.SteamLogon == failed
                    && withFailure.ReasonCodes.Count(x => x == "steamLogonFailed") == 1
                    && withFailure.Health != Admin.AdminHealth.Healthy,
                "a failed logon is reported"
            );
            Check(
                DirectGateway
                    .WithSteamLogon(withFailure, failed)
                    .ReasonCodes.Count(x => x == "steamLogonFailed") == 1,
                "the reason code is listed once"
            );
            Admin.ClusterStatus withConnect = DirectGateway.WithSteamLogon(status, connected);
            Check(
                withConnect.SteamLogon == connected
                    && withConnect.Health == status.Health
                    && withConnect.ReasonCodes.SequenceEqual(status.ReasonCodes),
                "a connected logon changes no severity"
            );
            Check(
                DirectGateway.WithSteamLogon(status, null).SteamLogon == null,
                "no frontend, no logon"
            );
            string json = JsonSerializer.Serialize(
                withFailure,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)
                {
                    Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
                }
            );
            Check(
                json.Contains(
                    "\"steamLogon\":{\"mode\":\"Token\",\"state\":\"Failed\",\"lastResult\":102,"
                ) && json.Contains("\"steamLogonFailed\""),
                "the wire shape: " + json
            );
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }

        // The token: out of the managed and native environment (no child process inherits it), and redacted from
        // what the Gateway writes. A variable of its own, as Program took CLUSTER_STEAM_LOGIN_TOKEN already.
        const string variable = "CLUSTER_STEAM_LOGIN_TOKEN_SELF_TEST";
        const string token = "SELFTEST0123456789ABCDEF01234567";
        Environment.SetEnvironmentVariable(variable, token);
        if (OperatingSystem.IsLinux())
            Check(setenv(variable, token, 1) == 0, "setenv");
        Check(SteamLoginToken.Take(variable) == token, "the token is read");
        Check(
            Environment.GetEnvironmentVariable(variable) == null,
            "out of the managed environment"
        );
        if (OperatingSystem.IsLinux())
        {
            using Process child = Process.Start(
                new ProcessStartInfo("/usr/bin/env") { RedirectStandardOutput = true }
            )!;
            string inherited = child.StandardOutput.ReadToEnd();
            child.WaitForExit();
            Check(
                inherited.Contains("PATH=", StringComparison.Ordinal)
                    && !inherited.Contains(token, StringComparison.Ordinal)
                    && !inherited.Contains(variable, StringComparison.Ordinal),
                "a child process does not inherit the token"
            );
            Check(
                !File.ReadAllText("/proc/self/environ").Contains(token, StringComparison.Ordinal),
                "not in /proc/self/environ"
            );
        }
        Check(
            SteamLoginToken.Take("CLUSTER_STEAM_LOGIN_TOKEN_UNSET_SELF_TEST") == null,
            "unset is anonymous"
        );
        var withToken = new SteamLogonTracker(token: true);
        withToken.Failed(102, retrying: false);
        string reported =
            JsonSerializer.Serialize(withToken.Snapshot())
            + JsonSerializer.Serialize(SteamLogonTracker.Wire(withToken.Snapshot()))
            + withToken.Describe();
        Check(
            !reported.Contains(token, StringComparison.Ordinal) && reported.Contains("token logon"),
            "the logon reports the mode, never the token: " + reported
        );
        try
        {
            SecretRedactor.Add([token]);
            Check(
                !SecretRedactor
                    .Redact($"Steam GameServer logon with {token} failed")
                    .Contains(token, StringComparison.Ordinal),
                "the redactor sweeps the token from log lines and admin bodies"
            );
        }
        finally
        {
            SecretRedactor.ConfigureFromEnvironment();
        }
    }

    [DllImport("libc", EntryPoint = "setenv")]
    private static extern int setenv(string name, string value, int overwrite);
}
