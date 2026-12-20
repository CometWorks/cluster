using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using VRage.Game.Entity;

namespace ClusterPlugin;

/// <summary>An explicit ConnectTo (including GPS proxy resolution) wakes the far side; holding an
/// established proxy link never does. Vanilla pairs both real blocks after the directed load.</summary>
internal static class LaserCallUpService
{
    private sealed record Pending(long Target, long Started)
    {
        public long NextLoad;
    }

    private static readonly Dictionary<long, Pending> Requests = new();
    private static readonly Dictionary<long, long> Last = new();
    private static long m_next;
    private static readonly string Node =
        Environment.GetEnvironmentVariable("CLUSTER_NODE_ID") ?? string.Empty;

    internal static void Request(MyLaserAntenna source, long target)
    {
        if (!ClusterConfig.GetBool("offline.callUp"))
            return;
        AntennaGraphEntry peer = AntennaGraphService
            .Entries()
            .FirstOrDefault(x => x.AntennaEntityId == target);
        if (peer == null || !peer.IsLaser)
            return;
        long now = Environment.TickCount64;
        if (Last.TryGetValue(source.EntityId, out long last) && now - last < 60000)
            return;
        // A successful explicit ConnectTo can see the previous online report while
        // the target's offline row is already durable. Keep that intent until the
        // graph catches up; an established link is removed below and never wakes.
        Requests[source.EntityId] = new(target, now);
    }

    internal static void Update()
    {
        long now = Environment.TickCount64;
        if (now < m_next)
            return;
        m_next = now + 1000;
        foreach (var pair in Requests.ToArray())
        {
            MyLaserAntenna source = MyLaserAntenna.GetLaserById(pair.Key);
            Pending request = pair.Value;
            if (
                source == null
                || source.MarkedForClose
                || source.m_targetId != request.Target
                || !source.Enabled
                || now - request.Started
                    >= Math.Clamp(ClusterConfig.GetInt("offline.callUpSeconds"), 1, 1200) * 1000L
            )
            {
                Requests.Remove(pair.Key);
                continue;
            }
            if (MyLaserAntenna.GetLaserById(request.Target) != null)
            {
                TargetAvailable(MyLaserAntenna.GetLaserById(request.Target));
                continue;
            }
            var peer = AntennaGraphService
                .Entries()
                .FirstOrDefault(x => x.AntennaEntityId == request.Target);
            if (
                source.State == MyLaserAntenna.StateEnum.connected
                && peer != null
                && !OfflineUnitService.IsOffline(peer.Origin)
            )
            {
                Requests.Remove(pair.Key);
                continue;
            }
            if (
                peer != null
                && OfflineUnitService.IsOffline(peer.Origin)
                && now >= request.NextLoad
            )
            {
                var proxy = MyLaserAntenna.GetLaserBroadcasterById(request.Target);
                if (
                    proxy == null
                    || !proxy.CanBeUsedByPlayer(source.OwnerId)
                    || !source.Broadcaster.CanBeUsedByPlayer(proxy.Owner)
                    || !source.IsInRange(proxy.Entity as MyEntity)
                )
                {
                    Requests.Remove(pair.Key);
                    continue;
                }
                if (request.NextLoad == 0)
                {
                    if (Last.TryGetValue(source.EntityId, out long last) && now - last < 60000)
                    {
                        Requests.Remove(pair.Key);
                        continue;
                    }
                    Last[source.EntityId] = now;
                }
                if (OfflineUnitService.IsUnitOrigin(peer.Origin))
                    OfflineUnitService.RequestLoad(peer.Origin, Node, "laser"); // SE-2941
                else
                    OfflinePartitionService.RequestLoad(
                        OfflinePartitionService.PartitionOfOrigin(peer.Origin),
                        Node,
                        "laser"
                    );
                request.NextLoad = now + 15000;
            }
        }
        foreach (
            long old in Last.Where(x => now - x.Value >= 60000 && !Requests.ContainsKey(x.Key))
                .Select(x => x.Key)
                .ToArray()
        )
            Last.Remove(old);
    }

    /// <summary>Pair immediately after a real laser enters the antenna dictionary. Waiting
    /// for Update lets vanilla TryUpdateTargetCoords see an idle peer and cancel the source.</summary>
    internal static void TargetAvailable(MyLaserAntenna target)
    {
        foreach (var pair in Requests.Where(x => x.Value.Target == target.EntityId).ToArray())
        {
            var source = MyLaserAntenna.GetLaserById(pair.Key);
            if (
                source == null
                || source.MarkedForClose
                || !source.Enabled
                || source.m_targetId != target.EntityId
            )
                continue;
            // Reuse the existing first-caller/idle-peer rule. The source is already pointed
            // here by its explicit proxy request; vanilla pairs the arriving real half.
            if (target.m_targetId != source.EntityId)
                MyLaserAntennaSeams.PointBack(target, source.EntityId);
            Requests.Remove(pair.Key);
        }
    }
}
