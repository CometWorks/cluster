using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Sandbox;
using VRage;
using VRage.Game.ModAPI;

namespace ClusterPlugin;

internal static partial class AdminSafeZones
{
    private const long ReadPadLinkMessage = 0x4D47545000000005;
    private const long EditPadLinkMessage = 0x4D47545000000006;
    private static Dictionary<long, long> s_padLinks = [];

    private static void InstallPadLinks()
    {
        var utilities = Sandbox.ModAPI.MyAPIUtilities.Static;
        utilities.RegisterMessageHandler(ReadPadLinkMessage, ReadPadLink);
        utilities.RegisterMessageHandler(EditPadLinkMessage, EditPadLink);
    }

    private static void ReadPadLink(object message)
    {
        if (message is not MyTuple<long, Action<long, bool>> request || request.Item2 == null)
            return;
        long target;
        bool ready;
        lock (Gate)
        {
            ready = s_newest != null && ClusterRuntime.AcceptAuthorityMessage(s_newest.Generation);
            target = s_newest?.PadLinks?.GetValueOrDefault(request.Item1) ?? 0;
        }
        request.Item2(target, ready);
    }

    private static void EditPadLink(object message)
    {
        if (!Active)
            return;
        if (message is MyTuple<ulong, Action> probe)
        {
            if (probe.Item1 != 0 && PromotionService.HasLevel(probe.Item1, MyPromoteLevel.Admin))
                probe.Item2?.Invoke();
            return;
        }
        if (
            message is not MyTuple<ulong, long, long, bool, Action<string>> edit
            || edit.Item5 == null
        )
            return;
        if (
            edit.Item1 == 0
            || !PromotionService.HasLevel(edit.Item1, MyPromoteLevel.Admin)
            || !TryPad(edit.Item2, out var source)
            || (
                !edit.Item4
                && (!TryPad(edit.Item3, out var target) || source.CubeGrid == target.CubeGrid)
            )
        )
        {
            edit.Item5("The pads or your administrator access changed. Try again.");
            return;
        }

        var request = new Request(
            edit.Item4 ? "UnlinkPads" : "LinkPads",
            edit.Item2,
            OtherPad: edit.Item3
        );
        _ = Task.Run(() =>
        {
            string error = null;
            try
            {
                Offer(
                    GlobalStateChannel.SendCommand(
                        Subsystem,
                        JsonSerializer.Serialize(request),
                        Guid.NewGuid(),
                        CommandTimeoutMilliseconds
                    )
                );
            }
            catch (Exception exception)
            {
                Console.WriteLine(
                    "[ClusterPlugin] teleporter link edit failed: "
                        + SecretRedactor.Redact(exception.Message)
                );
                error =
                    "The change could not be confirmed. Run !teleporter list to check the current link.";
            }
            MySandboxGame.Static?.Invoke(() => edit.Item5(error), "Cluster teleporter link edit");
        });
    }

    internal static bool ChangePadLinks(Dictionary<long, long> links, Request request)
    {
        long source = request.Id;
        long target = request.OtherPad;
        if (source == 0 || target == 0 || source == target)
            throw new InvalidOperationException("The link requires two different pads.");
        long fromSource = links.GetValueOrDefault(source);
        long fromTarget = links.GetValueOrDefault(target);
        bool paired = fromSource == target && fromTarget == source;
        bool vacant = fromSource == 0 && fromTarget == 0;
        if (request.Op == "LinkPads")
        {
            if (paired)
                return false;
            if (!vacant)
                throw new InvalidOperationException("A pad is already linked.");
            links.Add(source, target);
            links.Add(target, source);
            return true;
        }
        if (vacant)
            return false;
        if (!paired)
            throw new InvalidOperationException("The link has changed.");
        links.Remove(source);
        links.Remove(target);
        return true;
    }
}
