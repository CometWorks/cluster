using System;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using PluginSdk.Commands;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage.Game.ModAPI;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// !lobby: an administrator goes to the lobby station's guest landing, on whichever node serves it. The node serving
/// the station places them at its working respawn block; any other node asks the Gateway for the landing that node
/// reports and moves the character there with a teleport intent, so co-location hands the character to the station's
/// owner (Partitioning.md §7.4). Administrators are exempt from the lobby safe zone's push, so arriving needs no
/// recorded trip.
/// </summary>
[CommandRoot("lobby", "Lobby", "Go to the cluster lobby")]
public sealed class LobbyCommand : CommandModule
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static bool m_registered;

    internal static void Update()
    {
        if (
            m_registered
            || !ClusterRuntime.IsClustered
            || ClusterRuntime.IsWorldAuthority
            || MySession.Static?.Ready != true
            || ServerCommands.Registrar == null
        )
            return;
        m_registered = true;
        ServerCommands.Register(typeof(LobbyCommand).Assembly, typeof(LobbyCommand));
    }

    [Command(
        "",
        "Teleport to the cluster lobby's landing, on whichever server holds the lobby station."
    )]
    [Permission(MyPromoteLevel.Admin)]
    public void Go()
    {
        CommandContext context = Context;
        if (context.Caller.IsConsole || context.Caller.SteamId == 0)
        {
            context.Respond("Only a player in the game can go to the lobby.");
            return;
        }
        ulong client = context.Caller.SteamId;
        if (AdminSafeZones.LocalLobbyLanding() is { } here)
        {
            context.Respond(Move(client, here, remote: false));
            return;
        }
        RemoteLanding()
            .ContinueWith(landing =>
                MyAPIGateway.Utilities.InvokeOnGameThread(() =>
                    context.Respond(
                        landing.Status == TaskStatus.RanToCompletion && landing.Result is { } there
                            ? Move(client, there, remote: true)
                            : "The lobby is not ready: it needs a bound station on a serving server with a working respawn block. Check Cluster → Partitions → Lobby."
                    )
                )
            );
    }

    // Game thread.
    private static string Move(ulong client, Vector3D landing, bool remote)
    {
        MyPlayer player = MySession
            .Static.Players.GetOnlinePlayers()
            .FirstOrDefault(p => p.Id.SteamId == client && p.Id.SerialId == 0);
        if (player?.Character is not { IsDead: false } character)
            return "You need a living character to go to the lobby.";
        if (ClusterRuntime.IsFrozen(character.GetTopMostParent().EntityId))
            return "You are being moved between servers. Try again in a moment.";
        long unseated = ClusterControlServer.MoveCharacter(character, landing);
        Console.WriteLine(
            "[ClusterPlugin] lobby command client="
                + client
                + " character="
                + character.EntityId
                + " remote="
                + remote.ToString().ToLowerInvariant()
                + (unseated != 0 ? " unseated_from=" + unseated : "")
        );
        if (remote)
            Task.Run(() => ClusterControlServer.RegisterTeleportIntent(client));
        return remote
            ? "Going to the lobby. The lobby is on another server, so you will move there in a moment."
            : "Moved to the lobby.";
    }

    private static async Task<Vector3D?> RemoteLanding()
    {
        string root = Environment.GetEnvironmentVariable("CLUSTER_GATEWAY_REGISTRY")?.TrimEnd('/');
        if (string.IsNullOrEmpty(root))
            return null;
        using HttpClient client = ClusterHttp.Client(Timeout);
        ClusterRuntime.AuthorizeRegistryClient(client);
        using HttpResponseMessage response = await client
            .GetAsync(root + "/registry/lobby-landing")
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return null;
        using JsonDocument document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync().ConfigureAwait(false)
        );
        JsonElement body = document.RootElement;
        var landing = new Vector3D(
            body.GetProperty("x").GetDouble(),
            body.GetProperty("y").GetDouble(),
            body.GetProperty("z").GetDouble()
        );
        return landing.IsValid() ? landing : null;
    }
}
