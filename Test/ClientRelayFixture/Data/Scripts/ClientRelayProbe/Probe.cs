using System;
using System.Collections.Generic;
using System.Text;
using Sandbox.ModAPI;
using VRage.Game.Components;
using VRage.Utils;

namespace ClientRelayProbe
{
    /// <summary>
    /// SE-2162 fixture: what reaches a client from each cluster process. The client says hello to the server it is
    /// attached to and logs every message it receives, with a per-process counter so a duplicate shows as a second
    /// line. A server acts on command files in the mod folder:
    /// <c>all-N</c> broadcasts B and pushes D to every client that said hello here (logic every process runs);
    /// <c>one-N</c> broadcasts W and sends T to the Steam id in the file (logic one process runs).
    /// Every command sends five numbered messages of each kind.
    /// </summary>
    [MySessionComponentDescriptor(MyUpdateOrder.AfterSimulation)]
    public class Probe : MySessionComponentBase
    {
        private const long ChannelSend = 0x434C55534D4F4453;
        private const long ChannelReceive = 0x434C55534D4F4452;
        private const int Count = 5;
        private const int Bursts = 4;

        private ulong mod;
        private ushort id;
        private string node = "stock";
        private int frames,
            received;
        private bool hello;
        private readonly HashSet<ulong> helloed = new HashSet<ulong>();
        private readonly HashSet<string> done = new HashSet<string>();

        public override void LoadData()
        {
            mod = ModContext.ModItem.PublishedFileId;
            id = (ushort)(21620 + mod % 10);
            MyAPIGateway.Multiplayer.RegisterSecureMessageHandler(id, OnMessage);
            if (!MyAPIGateway.Multiplayer.IsServer)
                return;
            // the cluster answers inside the send; without a cluster plugin nobody answers
            MyAPIGateway.Utilities.RegisterMessageHandler(ChannelReceive, OnRole);
            MyAPIGateway.Utilities.SendModMessage(
                ChannelSend,
                new object[] { "role", "crp-" + mod }
            );
            MyAPIGateway.Utilities.UnregisterMessageHandler(ChannelReceive, OnRole);
        }

        protected override void UnloadData()
        {
            MyAPIGateway.Multiplayer.UnregisterSecureMessageHandler(id, OnMessage);
        }

        private void OnRole(object message)
        {
            var parts = message as object[];
            if (
                parts != null
                && parts.Length >= 5
                && (string)parts[0] == "role"
                && (string)parts[1] == "crp-" + mod
                && (bool)parts[2]
            )
                node = (string)parts[4];
        }

        public override void UpdateAfterSimulation()
        {
            if (++frames % 15 != 0)
                return;
            if (!MyAPIGateway.Multiplayer.IsServer)
            {
                if (!hello && MyAPIGateway.Session.Player != null && frames > 120)
                {
                    hello = true;
                    MyAPIGateway.Multiplayer.SendMessageToServer(
                        id,
                        Encoding.UTF8.GetBytes("hello"),
                        true
                    );
                    Log("hello-sent");
                }
                return;
            }
            for (int burst = 1; burst <= Bursts; burst++)
            {
                Act("all-" + burst, burst);
                Act("one-" + burst, burst);
            }
        }

        private void Act(string command, int burst)
        {
            if (done.Contains(command))
                return;
            if (
                !MyAPIGateway.Utilities.FileExistsInModLocation(
                    command + ".txt",
                    ModContext.ModItem
                )
            )
                return;
            done.Add(command);
            ulong target = 0;
            if (command.StartsWith("one"))
            {
                using (
                    var reader = MyAPIGateway.Utilities.ReadFileInModLocation(
                        command + ".txt",
                        ModContext.ModItem
                    )
                )
                    ulong.TryParse(reader.ReadToEnd().Trim(), out target);
            }
            for (int k = 1; k <= Count; k++)
            {
                if (target == 0)
                {
                    Send("B", burst, k, 0);
                    foreach (ulong client in helloed)
                        Send("D", burst, k, client);
                }
                else
                {
                    Send("W", burst, k, 0);
                    Send("T", burst, k, target);
                }
            }
            Log("acted command=" + command + " helloed=" + helloed.Count);
        }

        private void Send(string kind, int burst, int k, ulong to)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(kind + "|" + node + "|" + burst + "|" + k);
            if (to == 0)
                MyAPIGateway.Multiplayer.SendMessageToOthers(id, bytes, true);
            else
                MyAPIGateway.Multiplayer.SendMessageTo(id, bytes, to, true);
        }

        private void OnMessage(ushort channel, byte[] bytes, ulong sender, bool fromServer)
        {
            string text = Encoding.UTF8.GetString(bytes);
            if (MyAPIGateway.Multiplayer.IsServer)
            {
                if (text == "hello" && helloed.Add(sender))
                    Log("hello-recv sender=" + sender);
                return;
            }
            string[] parts = text.Split('|');
            if (parts.Length != 4)
                return;
            received++;
            Log(
                "recv n="
                    + received
                    + " kind="
                    + parts[0]
                    + " from="
                    + parts[1]
                    + " burst="
                    + parts[2]
                    + " k="
                    + parts[3]
            );
        }

        private void Log(string text)
        {
            MyLog.Default.WriteLineAndConsole("crp mod=" + mod + " node=" + node + " " + text);
        }
    }
}
