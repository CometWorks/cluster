using System.Collections.Generic;
using Sandbox.Game;
using Sandbox.ModAPI;
using VRage.Game.Components;
using VRage.Game.ModAPI;
using VRage.Utils;

namespace SwitchEventsProbe
{
    /// <summary>
    /// SE-1881 fixture: logs every PlayerConnected / PlayerDisconnected a server raises to mods, and the players a mod
    /// sees come and go when it polls IMyPlayerCollection.GetPlayers, the only other way a mod can notice a login.
    /// </summary>
    [MySessionComponentDescriptor(MyUpdateOrder.AfterSimulation)]
    public class Probe : MySessionComponentBase
    {
        private ulong mod;
        private int frames;
        private readonly HashSet<long> seen = new HashSet<long>();
        private readonly List<IMyPlayer> players = new List<IMyPlayer>();

        public override void LoadData()
        {
            if (!MyAPIGateway.Multiplayer.IsServer)
                return;
            mod = ModContext.ModItem.PublishedFileId;
            MyVisualScriptLogicProvider.PlayerConnected += OnConnected;
            MyVisualScriptLogicProvider.PlayerDisconnected += OnDisconnected;
        }

        protected override void UnloadData()
        {
            MyVisualScriptLogicProvider.PlayerConnected -= OnConnected;
            MyVisualScriptLogicProvider.PlayerDisconnected -= OnDisconnected;
        }

        private void OnConnected(long identity)
        {
            Log("vsl=connected identity=" + identity);
        }

        private void OnDisconnected(long identity)
        {
            Log("vsl=disconnected identity=" + identity);
        }

        public override void UpdateAfterSimulation()
        {
            if (!MyAPIGateway.Multiplayer.IsServer || ++frames % 30 != 0)
                return;
            players.Clear();
            MyAPIGateway.Players.GetPlayers(players);
            var now = new HashSet<long>();
            foreach (IMyPlayer player in players)
                if (!player.IsBot)
                    now.Add(player.IdentityId);
            foreach (long identity in now)
                if (!seen.Contains(identity))
                    Log("poll=added identity=" + identity);
            foreach (long identity in seen)
                if (!now.Contains(identity))
                    Log("poll=removed identity=" + identity);
            seen.Clear();
            seen.UnionWith(now);
        }

        private void Log(string text)
        {
            MyLog.Default.WriteLineAndConsole("spe mod=" + mod + " " + text);
        }
    }
}
