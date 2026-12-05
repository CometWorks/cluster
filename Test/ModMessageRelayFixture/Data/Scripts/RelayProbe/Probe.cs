using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Sandbox.ModAPI;
using VRage.Game.Components;
using VRage.Utils;
using VRageMath;

namespace RelayProbe
{
    /// <summary>
    /// SE-1911 fixture: listens on a message id derived from its own Workshop id and, on the "send" command,
    /// sends a fixed sequence there with SendModMessage. Every receipt is logged with a per-process counter, so a
    /// duplicate delivery shows as a second line. The first message is answered with an echo from inside the
    /// handler, which shows whether a relayed delivery is forwarded again.
    /// </summary>
    [MySessionComponentDescriptor(MyUpdateOrder.AfterSimulation)]
    public class Probe : MySessionComponentBase
    {
        private long id;
        private ulong mod;
        private int frames,
            received;
        private bool sent;

        public override void LoadData()
        {
            mod = ModContext.ModItem.PublishedFileId;
            id = 0x5E19110000000000L + (long)(mod % 1000000UL);
            MyAPIGateway.Utilities.RegisterMessageHandler(id, OnMessage);
        }

        protected override void UnloadData()
        {
            MyAPIGateway.Utilities.UnregisterMessageHandler(id, OnMessage);
        }

        public override void UpdateAfterSimulation()
        {
            if (sent || ++frames % 15 != 0 || !Command("send"))
                return;
            sent = true;
            Action unsupported = () => { };
            var messages = new object[]
            {
                new object[]
                {
                    1,
                    "text é",
                    42L,
                    2.5,
                    true,
                    new byte[] { 1, 2, 3 },
                    new Vector3D(1.5, -2, 3),
                    new object[] { "nested", 7u, null },
                },
                new object[] { 2, unsupported },
                new object[] { 3, "after the unsupported one" },
                new object[] { 4, 1.25f },
                new object[] { 5, (ushort)9 },
                new object[] { 6, "last" },
            };
            foreach (object message in messages)
                MyAPIGateway.Utilities.SendModMessage(id, message);
            MyLog.Default.WriteLineAndConsole(
                "relay_probe mod=" + mod + " sent=" + messages.Length
            );
        }

        private void OnMessage(object payload)
        {
            received++;
            var parts = payload as object[];
            int seq = parts != null && parts.Length > 0 && parts[0] is int ? (int)parts[0] : -1;
            MyLog.Default.WriteLineAndConsole(
                "relay_probe mod="
                    + mod
                    + " recv n="
                    + received
                    + " seq="
                    + seq
                    + " payload="
                    + Render(payload)
            );
            if (seq == 1)
                MyAPIGateway.Utilities.SendModMessage(id, new object[] { 100, "echo" });
        }

        private bool Command(string name)
        {
            return MyAPIGateway.Utilities.FileExistsInModLocation(
                name + ".txt",
                ModContext.ModItem
            );
        }

        private static string Render(object value)
        {
            if (value == null)
                return "null";
            if (value is object[])
            {
                var items = new List<string>();
                foreach (object item in (object[])value)
                    items.Add(Render(item));
                return "[" + string.Join(",", items) + "]";
            }
            if (value is string)
                return "s:" + Convert.ToBase64String(Encoding.UTF8.GetBytes((string)value));
            if (value is byte[])
                return "y:" + Convert.ToBase64String((byte[])value);
            if (value is Vector3D)
            {
                var v = (Vector3D)value;
                return "v:" + Num(v.X) + "," + Num(v.Y) + "," + Num(v.Z);
            }
            if (value is Action)
                return "delegate";
            if (value is int)
                return "i:" + ((int)value).ToString(CultureInfo.InvariantCulture);
            if (value is long)
                return "l:" + ((long)value).ToString(CultureInfo.InvariantCulture);
            if (value is uint)
                return "u:" + ((uint)value).ToString(CultureInfo.InvariantCulture);
            if (value is ushort)
                return "us:" + ((ushort)value).ToString(CultureInfo.InvariantCulture);
            if (value is bool)
                return "b:" + value;
            if (value is float)
                return "f:" + ((float)value).ToString("R", CultureInfo.InvariantCulture);
            if (value is double)
                return "d:" + Num((double)value);
            return "other";
        }

        private static string Num(double value)
        {
            return value.ToString("R", CultureInfo.InvariantCulture);
        }
    }
}
