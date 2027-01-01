using System;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game.World;
using VRage.Plugins;

namespace LoginAgainProbe;

/// <summary>
/// SE-3167 bench: a player whose leave never reached the server. Over Steam the server's side of the P2P session stays open
/// then, and the player's next login arrives on it. Direct Transport closes its connection on leaving, so from the first of
/// these leaves this keeps it open and sends no goodbye, and joins use it, until the server closes it. Files in the
/// client's TMPDIR start the steps and are deleted: leave-unseen and leave (to the main menu, the second one as usual) and
/// login-again (join).
/// </summary>
public class Plugin : IPlugin
{
    private static bool keepOpen;
    private static MethodInfo closeSession;
    private Type client;

    public void Init(object gameInstance) { }

    public void Update()
    {
        bool unseen = Asked("leave-unseen");
        if (unseen || Asked("leave"))
        {
            if (client == null)
                Patch();
            keepOpen = unseen;
            MySessionLoader.UnloadAndExitToMenu();
            Console.WriteLine(
                "[LoginAgainProbe] left, "
                    + (unseen ? "the connection stays open" : "and the server knows")
            );
        }
        if (client != null && MySession.Static == null && Asked("login-again"))
        {
            Console.WriteLine("[LoginAgainProbe] logging in again");
            AccessTools.Method(client, "JoinServer").Invoke(null, null);
        }
    }

    public void Dispose() { }

    private static bool Asked(string name)
    {
        string path = Path.Combine(Path.GetTempPath(), name);
        if (!File.Exists(path))
            return false;
        File.Delete(path);
        return true;
    }

    private void Patch()
    {
        Assembly transport = AppDomain
            .CurrentDomain.GetAssemblies()
            .First(assembly => assembly.GetType("ClientPlugin.DirectClient") != null);
        client = transport.GetType("ClientPlugin.DirectClient");
        Type peer = transport.GetType("Shared.Transport.UdpPeer2Peer");
        Type multiplayer = typeof(MyMultiplayerBase).Assembly.GetType(
            "Sandbox.Engine.Multiplayer.MyMultiplayerClient"
        );
        closeSession = AccessTools.Method(multiplayer, "CloseSession");
        var harmony = new Harmony("LoginAgainProbe");
        void Prefix(MethodInfo target, string prefix) =>
            harmony.Patch(target, new HarmonyMethod(typeof(Plugin), prefix));
        Prefix(AccessTools.Method(multiplayer, "CloseClient"), nameof(CloseClient));
        Prefix(AccessTools.Method(peer, "CloseSession"), nameof(KeepOpen));
        Prefix(AccessTools.Method(peer, "ConnectToServer"), nameof(ConnectToServer));
    }

    // Without the disconnect message.
    private static bool CloseClient(object __instance)
    {
        if (keepOpen)
            closeSession.Invoke(__instance, null);
        return !keepOpen;
    }

    private static bool KeepOpen(object __instance, ref bool __result)
    {
        __result = true;
        return !(keepOpen && LinkUp(__instance));
    }

    private static bool ConnectToServer(object __instance, ref bool __result)
    {
        keepOpen = keepOpen && LinkUp(__instance);
        if (keepOpen)
            Console.WriteLine("[LoginAgainProbe] the next login goes through the open connection");
        __result = keepOpen;
        return !keepOpen;
    }

    private static bool LinkUp(object peer) =>
        (bool)AccessTools.Property(peer.GetType(), "ServerLinkUp").GetValue(peer);
}
