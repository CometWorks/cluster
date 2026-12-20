using System.Runtime.InteropServices;
using System.Text.Json;
using Admin = CometWorks.ClusterGateway.AdminContract.V1;

namespace ClusterRegistry;

/// <summary>
/// SE-2104: the Steam game server login token (<c>CLUSTER_STEAM_LOGIN_TOKEN</c>). The Gateway takes it out of its
/// environment once at start, so no child process (the world tool, ...) inherits it and
/// <c>/proc/&lt;pid&gt;/environ</c> no longer shows it, and keeps it only for the in-process Steam logon. Nothing
/// logs or returns the value: logs, status and the admin API carry the mode alone (<see cref="SteamLogonTracker"/>).
/// </summary>
internal static class SteamLoginToken
{
    internal const string Variable = "CLUSTER_STEAM_LOGIN_TOKEN";

    private static readonly object Gate = new();
    private static bool _taken;
    private static string? _value;

    /// <summary>The token, or null for an anonymous logon. The first call takes it out of the environment.</summary>
    public static string? Value
    {
        get
        {
            lock (Gate)
            {
                if (!_taken)
                {
                    _taken = true;
                    _value = Take(Variable);
                }
                return _value;
            }
        }
    }

    /// <summary>Reads the variable and removes it from the managed environment (what Process.Start passes on) and
    /// the native one, overwriting the native bytes, which is what /proc/&lt;pid&gt;/environ shows.</summary>
    internal static string? Take(string variable)
    {
        string? value = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, null);
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            try
            {
                IntPtr native = getenv(variable);
                if (native != IntPtr.Zero)
                {
                    int length = 0;
                    while (Marshal.ReadByte(native, length) != 0)
                        length++;
                    for (int i = 0; i < length; i++)
                        Marshal.WriteByte(native, i, 0);
                }
                unsetenv(variable);
            }
            catch (Exception error)
                when (error is DllNotFoundException or EntryPointNotFoundException)
            {
                // No libc to scrub (not expected on Linux): the managed copy is gone already.
            }
        }
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    [DllImport("libc")]
    private static extern IntPtr getenv(string name);

    [DllImport("libc")]
    private static extern int unsetenv(string name);
}

/// <summary>
/// steamLogon=v1: the Steam GameServer's logon state as the Steam callbacks move it (in-process frontend), or as
/// gateway-rs reports it (<see cref="Parse"/>). gateway-rs keeps the same rules in steam.rs (<c>Logon</c>).
/// </summary>
internal sealed class SteamLogonTracker
{
    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _clock;
    private Admin.SteamLogonState _state = Admin.SteamLogonState.Connecting;
    private int? _lastResult;
    private bool _retrying = true;
    private ulong _serverId;
    private DateTimeOffset _changedAt;

    public SteamLogonTracker(bool token, Func<DateTimeOffset>? clock = null)
    {
        Mode = token ? Admin.SteamLogonMode.Token : Admin.SteamLogonMode.Anonymous;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _changedAt = _clock();
    }

    public Admin.SteamLogonMode Mode { get; }

    /// <summary>"token" or "anonymous", for log lines.</summary>
    public string ModeName => Mode == Admin.SteamLogonMode.Token ? "token" : "anonymous";

    public void Connected(ulong serverId) =>
        Set(Admin.SteamLogonState.Connected, null, false, serverId);

    public void Failed(int result, bool retrying) =>
        Set(Admin.SteamLogonState.Failed, result, retrying, 0);

    /// <summary>A lost logon: Steam logs on again by itself.</summary>
    public void Lost(int result) => Set(Admin.SteamLogonState.Connecting, result, true, 0);

    private void Set(Admin.SteamLogonState state, int? result, bool retrying, ulong serverId)
    {
        lock (_gate)
        {
            if (_state != state)
                _changedAt = _clock();
            _state = state;
            _lastResult = result ?? _lastResult;
            _retrying = retrying;
            _serverId = serverId;
        }
    }

    public Admin.SteamLogonStatus Snapshot()
    {
        lock (_gate)
            return new Admin.SteamLogonStatus(
                Mode,
                _state,
                _lastResult,
                _lastResult is int result ? ResultName(result) : null,
                _retrying,
                _state == Admin.SteamLogonState.Connected && _serverId != 0 ? _serverId : null,
                _changedAt
            );
    }

    /// <summary>A one-line account for a log line or an exception: never the token.</summary>
    public string Describe()
    {
        Admin.SteamLogonStatus status = Snapshot();
        return $"{ModeName} logon, {status.State.ToString().ToLowerInvariant()}"
            + (
                status.LastResultName is { } name
                    ? $", last result {name} ({status.LastResult})"
                    : ""
            )
            + $", retrying={status.Retrying}";
    }

    /// <summary>The <c>logon</c> object of the Steam status (the shape gateway-rs reports, see <see cref="Parse"/>).</summary>
    public static object Wire(Admin.SteamLogonStatus status) =>
        new
        {
            mode = status.Mode == Admin.SteamLogonMode.Token ? "token" : "anonymous",
            state = status.State.ToString().ToLowerInvariant(),
            lastResult = status.LastResult,
            lastResultName = status.LastResultName,
            retrying = status.Retrying,
            serverSteamId = status.ServerSteamId,
            changedAtUnixMs = status.ChangedAt.ToUnixTimeMilliseconds(),
        };

    /// <summary>gateway-rs's <c>logon</c> object (steam.rs <c>Logon::json</c>), or null when it is missing or not
    /// one (an older gateway-rs).</summary>
    public static Admin.SteamLogonStatus? Parse(JsonElement logon)
    {
        try
        {
            if (logon.ValueKind != JsonValueKind.Object)
                return null;
            Admin.SteamLogonMode mode = logon.GetProperty("mode").GetString() switch
            {
                "token" => Admin.SteamLogonMode.Token,
                "anonymous" => Admin.SteamLogonMode.Anonymous,
                _ => throw new FormatException("mode"),
            };
            Admin.SteamLogonState state = logon.GetProperty("state").GetString() switch
            {
                "connecting" => Admin.SteamLogonState.Connecting,
                "connected" => Admin.SteamLogonState.Connected,
                "failed" => Admin.SteamLogonState.Failed,
                _ => throw new FormatException("state"),
            };
            int? result =
                logon.TryGetProperty("lastResult", out JsonElement r)
                && r.ValueKind == JsonValueKind.Number
                    ? r.GetInt32()
                    : null;
            ulong? serverId =
                logon.TryGetProperty("serverSteamId", out JsonElement id)
                && id.ValueKind == JsonValueKind.Number
                    ? id.GetUInt64()
                    : null;
            return new Admin.SteamLogonStatus(
                mode,
                state,
                result,
                result is int known ? ResultName(known) : null,
                logon.GetProperty("retrying").GetBoolean(),
                serverId,
                DateTimeOffset.FromUnixTimeMilliseconds(
                    logon.GetProperty("changedAtUnixMs").GetInt64()
                )
            );
        }
        catch (Exception error)
            when (error
                    is KeyNotFoundException
                        or InvalidOperationException
                        or FormatException
                        or ArgumentOutOfRangeException
            )
        {
            return null;
        }
    }

    /// <summary>The EResult names a logon reports, the same table as steam.rs <c>eresult_name</c>.</summary>
    public static string ResultName(int result) =>
        result switch
        {
            1 => "OK",
            2 => "Fail",
            3 => "NoConnection",
            5 => "InvalidPassword",
            6 => "LoggedInElsewhere",
            7 => "InvalidProtocolVer",
            8 => "InvalidParam",
            10 => "Busy",
            11 => "InvalidState",
            15 => "AccessDenied",
            16 => "Timeout",
            17 => "Banned",
            18 => "AccountNotFound",
            19 => "InvalidSteamID",
            20 => "ServiceUnavailable",
            21 => "NotLoggedOn",
            25 => "LimitExceeded",
            26 => "Revoked",
            27 => "Expired",
            34 => "LogonSessionReplaced",
            35 => "ConnectFailed",
            36 => "HandshakeFailed",
            37 => "IOFailure",
            38 => "RemoteDisconnect",
            43 => "AccountDisabled",
            48 => "TryAnotherCM",
            63 => "AccountLogonDenied",
            84 => "RateLimitExceeded",
            102 => "GSLTDenied",
            105 => "IPBanned",
            106 => "GSLTExpired",
            _ => "EResult" + result,
        };
}
