using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.GameSystems;
using Sandbox.Game.World;
using VRage.Game.Entity;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3189, SE-3071: a ghost has no solid floor, so in gravity a player who stepped onto a ship of another node fell
/// through it, and the hop to that node came with the next report, 20 m and more below. A body that falls onto a ghost's
/// floor is held there instead, in the ship's axes, and reported at once as on that node's ship. The Registry has it hop
/// right away, and its place on the ship goes along (<see cref="GridPlace"/>). The hold ends when the body goes, the
/// player turns the jetpack on, or after <c>character.ghostFloorSeconds</c> (0: no hold). Game thread only.
/// </summary>
internal static class GhostFloors
{
    private sealed class Hold
    {
        public GridPlace Place;
        public string Node;
        public long SinceMs;

        /// <summary>The hop didn't come in time. Kept until the body has a floor again, so that it isn't held anew.</summary>
        public bool Over;
    }

    /// <summary>By the body's entity id.</summary>
    private static readonly Dictionary<long, Hold> Holds = new();

    /// <summary>A floor this far above the feet still counts: the height of a step.</summary>
    private const double StepMeters = 0.5;
    private const double BelowMeters = 0.1;
    private const float MinGravity = 0.5f;
    private const double FrameSeconds = 1.0 / 60;

    /// <summary>The node whose ship the body is held on, and its place there; null for a body that isn't held.</summary>
    internal static (string Node, GridPlace Place)? Of(long body) =>
        Holds.TryGetValue(body, out Hold hold) && !hold.Over ? (hold.Node, hold.Place) : null;

    /// <summary>Every frame, after the ghosts have moved.</summary>
    internal static void Tick()
    {
        if (!GhostGrids.Any && Holds.Count == 0 || MySession.Static?.Players == null)
            return;
        long limitMs = ClusterConfig.GetInt("character.ghostFloorSeconds") * 1000L;
        HashSet<long> falling = new();
        bool found = false;
        foreach (MyPlayer player in MySession.Static.Players.GetOnlinePlayers())
        {
            if (
                !player.IsRealPlayer
                || player.Character is not MyCharacter body
                || !Falls(body)
                || !ReplicationServerPatch.HasClient(player.Id.SteamId)
            )
                continue;
            falling.Add(body.EntityId);
            // On its way to the ship's node: CharacterUnits.HoldSent holds it.
            if (CharacterUnits.IsSent(player.Id.SteamId))
                continue;
            if (!Holds.TryGetValue(body.EntityId, out Hold hold))
            {
                if (limitMs <= 0 || (hold = Find(body)) == null)
                    continue;
                Holds[body.EntityId] = hold;
                found = true;
                Log($"{body.EntityId} held on the ghost {hold.Place.Grid} of {hold.Node}");
            }
            if (hold.Over)
                continue;
            if (Environment.TickCount64 - hold.SinceMs > limitMs)
            {
                hold.Over = true;
                Log($"{body.EntityId} let go, its hop to {hold.Node} did not come");
            }
            // Simulated here by now, or gone.
            else if (
                !GhostGrids.IsGhostGrid(hold.Place.Grid)
                || !hold.Place.TryNow(out MatrixD pose, out _)
            )
                Holds.Remove(body.EntityId);
            else
                Put(body, pose);
        }
        foreach (long gone in Holds.Keys.Where(body => !falling.Contains(body)).ToList())
            Holds.Remove(gone);
        if (!found)
            return;
        CharacterUnits.Update();
        ClusterRuntime.WakeHeartbeat();
    }

    /// <summary>A ghost's own physics is at rest, and the client gets the difference.</summary>
    private static void Put(MyCharacter body, MatrixD pose)
    {
        body.PositionComp.SetWorldMatrix(ref pose);
        body.Physics.LinearVelocity = Vector3.Zero;
    }

    /// <summary>On foot, with nothing solid under the feet.</summary>
    private static bool Falls(MyCharacter body) =>
        body is { IsDead: false, MarkedForClose: false, Parent: null, Physics: not null }
        && !body.JetpackRunning
        && !body.IsOnLadder
        && body.Physics.CharacterProxy is { Supported: false };

    private static Hold Find(MyCharacter body)
    {
        Vector3D at = body.PositionComp.GetPosition();
        if (!GhostGrids.NearGhost(at))
            return null;
        Vector3 gravity = MyGravityProviderSystem.CalculateTotalGravityInPoint(at);
        if (gravity.Length() < MinGravity)
            return null;
        Vector3D down = Vector3D.Normalize(gravity);
        // As far as it can fall until the next frame.
        double ahead =
            BelowMeters
            + Math.Max(0, Vector3D.Dot(body.Physics.LinearVelocity, down)) * FrameSeconds;
        LineD line = new(at - down * StepMeters, at + down * ahead);
        if (
            GhostGrids.FloorAt(line) is not var (grid, node, floor)
            // A jump, or a ship that sinks away faster than the body falls.
            || Vector3D.Dot(body.Physics.LinearVelocity - GridPlace.VelocityAt(grid, at), down) <= 0
            || SolidAbove(body, line, floor)
        )
            return null;
        MatrixD pose = body.WorldMatrix;
        pose.Translation = floor;
        return new Hold
        {
            // At rest on the ship, as it is held. With the speed at which the ship passed, it slid along the deck, or off
            // it, on the ship's node.
            Place = GridPlace.On(grid, pose, GridPlace.VelocityAt(grid, floor)),
            Node = node,
            SinceMs = Environment.TickCount64,
        };
    }

    /// <summary>A floor of this node, at the same height or above: the body lands on that one.</summary>
    private static bool SolidAbove(MyCharacter body, LineD line, Vector3D floor)
    {
        List<MyPhysics.HitInfo> hits = new();
        MyPhysics.CastRay(
            line.From,
            floor + line.Direction * BelowMeters,
            hits,
            MyPhysics.CollisionLayers.CharacterCollisionLayer
        );
        return hits.Any(hit =>
            hit.HkHitInfo.GetHitEntity() is MyEntity entity
            && entity.GetTopMostParent() != body
            && !GhostGrids.IsGhost(entity)
        );
    }

    private static void Log(string message) =>
        VRage.Utils.MyLog.Default?.WriteLineAndConsole("[ClusterPlugin] character: " + message);
}
