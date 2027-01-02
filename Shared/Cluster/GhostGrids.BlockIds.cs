using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Shared.Tools;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ObjectBuilders.Private;

namespace ClusterPlugin;

/// <summary>
/// SE-3116: a grid is built with all its blocks. The game refuses a block whose entity id is taken, without a word to
/// whoever builds the grid. A ghost that is older than a split still has the blocks of the parts: the ghosts and
/// shadows of the parts came without them, and so did the unit that started here, which then lost them for good with
/// its next save.
///
/// Ghosts make way: whatever is built here with the ids of its source takes the ids from the ghosts that hold them,
/// which go in the same step and come back as their owner has them. A grid simulated here keeps its blocks: the unit
/// that names them too stays with its owner, or waits where there is none.
/// </summary>
internal static partial class GhostGrids
{
    /// <summary>How often a unit that this node owns waits for a grid simulated here to give up the ids, one try per
    /// retry of the resume. After that it starts without those blocks, as they are in the world, and saved, with the other
    /// grid (<see cref="KeepComplete"/>). It would never start otherwise.</summary>
    private const int HeldStartTries = 10;
    private static readonly Dictionary<long, int> HeldStarts = new();

    private static long m_idGhostsDropped;
    private static long m_idRefusals;
    private static long m_idHolds;
    private static LogGate m_idHoldGate = new(2000);

    /// <summary>Game thread: the entities here, but those of <paramref name="own"/>, that hold one of
    /// <paramref name="ids"/> as their own or a block's, and how many each. Keys of blocks without an id
    /// (<see cref="BlockKey"/>) may be among them.</summary>
    private static Dictionary<MyEntity, int> Holders(IEnumerable<long> ids, ICollection<long> own)
    {
        Dictionary<MyEntity, int> holders = new();
        foreach (long id in ids)
        {
            if (id <= 0 || MyEntities.GetEntityById(id) is not MyEntity entity)
                continue;
            MyEntity root = (entity as MyCubeBlock)?.CubeGrid ?? entity;
            if (!own.Contains(root.EntityId))
                holders[root] = holders.TryGetValue(root, out int count) ? count + 1 : 1;
        }
        return holders;
    }

    /// <summary>Not a ghost that a player is still leaving from: the unit waits, as it does for a simulated grid.</summary>
    private static bool MakesWay(MyEntity holder) =>
        holder.MarkedForClose || IsGhost(holder) && !HoldsUnits(holder);

    /// <summary>The living bodies in the seats of a grid that aren't pictures of another node's.</summary>
    private static IEnumerable<MyCharacter> Pilots(MyCubeGrid grid) =>
        grid.GetFatBlocks<MyCockpit>()
            .Select(seat => seat.Pilot)
            .Where(pilot => pilot is { MarkedForClose: false } && !GhostCharacters.IsGhost(pilot));

    private static bool IsPlayed(MyCharacter pilot) =>
        pilot.ControlSteamId != 0 && ReplicationServerPatch.HasClient(pilot.ControlSteamId);

    /// <summary>
    /// Game thread: the ghost that a stop made of a grid still has a player: the body stays in its seat, or on its
    /// floor, and the player steers and sees the ship from this node until the Gateway has moved the client and has the
    /// body dropped, about 1.3 s after T. Until then nothing replaces the entity: the player would lose the seat, and
    /// the client goes to the target without it. After <see cref="LeaveLimitMs"/> only a connected player who sits in it
    /// counts: a Gateway that restarted may never say that a client has moved, and the picture of a ship that has long
    /// flown off would stay in the world.
    /// </summary>
    private static bool Occupied(MyEntity entity) =>
        entity is MyCubeGrid { MarkedForClose: false } grid
        && ByEntity.TryGetValue(grid.EntityId, out Ghost ghost)
        && ghost.Left != 0
        && (
            Environment.TickCount64 - ghost.LeftMs < LeaveLimitMs
                && CharacterUnits.Leaves(ghost.Left)
            || Pilots(grid).Any(IsPlayed)
        );

    private const int LeaveLimitMs = 60_000;

    /// <summary>Game thread, within <see cref="ClusterCloseScope"/> and before the ghost that a stop left closes: the
    /// bodies in it that nobody plays (an NPC, a player whose entry the Gateway never settled) close first. They are in
    /// the unit's final state, and a seat that closes puts its pilot into the world.</summary>
    private static void Vacate(MyCubeGrid grid, Ghost ghost)
    {
        if (ghost.Left == 0)
            return;
        foreach (MyCharacter pilot in Pilots(grid).Where(pilot => !IsPlayed(pilot)).ToArray())
            pilot.Close();
    }

    /// <summary>How long after T a unit or its shadow waits for the players of such a ghost. When the Gateway hasn't moved
    /// them by then, it may never do so, and this node may be the only one left for the unit.</summary>
    private const int LeavePatienceMs = 15_000;

    private static bool HoldsUnits(MyEntity entity) =>
        Occupied(entity)
        && ByEntity.TryGetValue(entity.EntityId, out Ghost ghost)
        && Environment.TickCount64 - ghost.LeftMs < LeavePatienceMs;

    private static long m_leaveHolds;

    /// <summary>Game thread, a shadow's state before anything of it is applied (the end marker has <see cref="HeldHere(ShadowUnit)"/>):
    /// one of its grids, or of the ghosts that hold ids of its blocks, still has a player who leaves. The owner sends the
    /// next state in a moment.</summary>
    private static bool WaitsForPlayers(ShadowMessage message)
    {
        bool waits =
            message.Grids.Exists(grid =>
                Ghosts.TryGetValue(grid.Grid, out Ghost ghost) && HoldsUnits(ghost.Entity)
            )
            || Holders(
                message.Grids.SelectMany(grid => grid.Changed).Select(block => block.Key),
                message.Grids.Select(grid => grid.Grid).ToHashSet()
            )
                .Keys.Any(HoldsUnits);
        if (waits)
            Interlocked.Increment(ref m_leaveHolds);
        return waits;
    }

    /// <summary>What makes way for a plain ghost: not the shadow of a unit on its way here, nor the entity that a stopped
    /// unit may go on in, pilot and all. The ghost is the older one then: it lacks the blocks until its count is
    /// compared (<see cref="CompareCounts"/>).</summary>
    private static bool Yields(MyEntity holder) =>
        holder.MarkedForClose
        || ByEntity.TryGetValue(holder.EntityId, out Ghost ghost)
            && ghost.Unit == 0
            && !Occupied(holder)
            && !StoppedUnits.Values.Any(stopped =>
                stopped.Kept?.Exists(kept => kept.Grid == holder) == true
            );

    private static IEnumerable<long> Ids(MyObjectBuilder_CubeGrid builder) =>
        builder.CubeBlocks?.Select(block => block.EntityId) ?? [];

    /// <summary>Game thread, right before the grids of <paramref name="own"/> are built: the ghosts that hold ids of
    /// their blocks go now, as far as <paramref name="goes"/> lets them. Discovery brings a ghost back that is still in
    /// view.</summary>
    private static void FreeIds(
        string what,
        IEnumerable<long> ids,
        ICollection<long> own,
        Func<MyEntity, bool> goes
    )
    {
        KeyValuePair<MyEntity, int>[] holders = Holders(ids, own)
            .Where(holder => goes(holder.Key))
            .ToArray();
        if (holders.Length == 0)
            return;
        foreach ((MyEntity holder, int count) in holders)
        {
            SetHeld(holder.EntityId, false);
            if (ByEntity.TryRemove(holder.EntityId, out Ghost ghost))
            {
                Interlocked.Decrement(ref m_count);
                Ghosts.Remove(ghost.SourceGrid);
                Watched.TryRemove(ghost.SourceGrid, out _);
                Interlocked.Increment(ref m_idGhostsDropped);
            }
            Log(
                what
                    + ": "
                    + count
                    + " of its blocks were still in the ghost of grid "
                    + holder.EntityId
                    + ", which is dropped"
            );
            // Discovery brings it back with fewer blocks: the clients keep their copy until then (SE-3201).
            if (
                ghost is { Unit: 0 }
                && holder is MyCubeGrid { MarkedForClose: false } grid
                && !Occupied(grid)
            )
                KeptView.Hold(grid, ghost.Built == Detail.Full, shrinks: true);
        }
        // The ghost that a stop made of a grid still has its pilots. They are in the unit's final state too.
        CloseWithPilots(holders.Select(holder => holder.Key).OfType<MyCubeGrid>().ToList());
        CloseNow(holders.Select(holder => holder.Key));
        Interlocked.Exchange(ref m_nextSubscribeMs, 0);
    }

    /// <summary>Game thread: the grids simulated here that hold ids of these blocks, as text for the log; null when
    /// there are none.</summary>
    private static string HeldHere(IEnumerable<long> ids, ICollection<long> own)
    {
        string[] held = Holders(ids, own)
            .Where(holder => !MakesWay(holder.Key))
            .Select(holder => holder.Value + " of its blocks are in " + holder.Key.EntityId)
            .ToArray();
        return held.Length == 0
            ? null
            : string.Join(", ", held) + ", simulated here or with a player who leaves";
    }

    private static string HeldHere(ShadowUnit shadow) =>
        HeldHere(shadow.Grids.Values.SelectMany(grid => grid.Blocks.Keys), shadow.Grids.Keys);

    /// <summary>Game thread: the unit this node owns is not built now, as a grid simulated here has blocks of it. The
    /// resume is tried again.</summary>
    private static bool WaitsForIds(long unit, MyObjectBuilder_CubeGrid[] builders)
    {
        string held =
            builders == null
                ? null
                : HeldHere(
                    builders.SelectMany(Ids),
                    builders.Select(builder => builder.EntityId).ToHashSet()
                );
        if (held == null)
        {
            HeldStarts.Remove(unit);
            return false;
        }
        int tries = HeldStarts[unit] = HeldStarts.TryGetValue(unit, out int before)
            ? before + 1
            : 1;
        string path = tries > HeldStartTries ? KeepComplete(unit, builders) : null;
        Log(
            path == null
                ? "unit " + unit + " is not built yet (try " + tries + "): " + held
                : "WARNING: unit "
                    + unit
                    + " starts without them: "
                    + held
                    + ". The unit with all its "
                    + builders.Sum(builder => builder.CubeBlocks.Count)
                    + " blocks is kept as a blueprint in "
                    + path
        );
        if (path != null)
            HeldStarts.Remove(unit);
        return path == null;
    }

    /// <summary>Game thread, once: the unit's next save lacks the blocks, so the state it starts from stays as a file
    /// that nothing overwrites or deletes. Null when it can't be written: then the unit isn't started.</summary>
    private static string KeepComplete(long unit, MyObjectBuilder_CubeGrid[] builders)
    {
        try
        {
            string folder = Path.Combine(UnitCopies.Folder, "incomplete");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "U-" + unit + "-" + DateTime.UtcNow.Ticks + ".sbc");
            var file = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_Definitions>();
            var blueprint =
                MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_ShipBlueprintDefinition>();
            blueprint.Id = new MyDefinitionId(
                typeof(MyObjectBuilder_ShipBlueprintDefinition),
                "U-" + unit
            );
            blueprint.CubeGrids = builders;
            file.ShipBlueprints = [blueprint];
            if (MyObjectBuilderSerializerKeen.SerializeXML(path, false, file))
                return path;
            Log("the state of unit " + unit + " can't be written to " + path);
        }
        catch (Exception exception)
        {
            Log("the state of unit " + unit + " can't be kept: " + exception);
        }
        return null;
    }

    /// <summary>Game thread, after the build: says which grid lacks blocks, and why. With the ids freed before it, these
    /// are blocks that this server doesn't know, and no other node would.</summary>
    private static void LogMissing(long unit, MyObjectBuilder_CubeGrid builder, MyEntity made)
    {
        int wanted = builder.CubeBlocks?.Count ?? 0;
        if (made is not MyCubeGrid grid || grid.BlocksCount >= wanted)
            return;
        Log(
            "unit "
                + unit
                + ": grid "
                + builder.EntityId
                + " has "
                + grid.BlocksCount
                + " of "
                + wanted
                + " blocks: "
                + (
                    HeldHere(Ids(builder), [builder.EntityId])
                    ?? "no other grid has them, the game can't build them (unknown types, or two in one place)"
                )
        );
    }

    // ------------------------------------------------------------------ a ghost older than its feed

    /// <summary>Handler thread, the owner's answer to a subscription: the block count of each grid whose removed blocks
    /// go to its ghosts by now.</summary>
    private static Dictionary<long, int> FedCounts(long[] grids) =>
        MySandboxGameInvoke(() =>
            grids
                .Where(id => Fed.ContainsKey(id) && DamageWatched.Contains(id))
                .Select(id => MyEntities.GetEntityById(id) as MyCubeGrid)
                .Where(grid => grid is { MarkedForClose: false } && !IsGhost(grid))
                .ToDictionary(grid => grid.EntityId, grid => grid.BlocksCount)
        );

    /// <summary>Null from an owner that doesn't tell them.</summary>
    private static Dictionary<long, int> ReadCounts(HttpResponseMessage response)
    {
        using JsonDocument answer = JsonDocument.Parse(
            response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        );
        return
            answer.RootElement.TryGetProperty("blocks", out JsonElement blocks)
            && blocks.ValueKind == JsonValueKind.Object
            ? blocks
                .EnumerateObject()
                .ToDictionary(grid => long.Parse(grid.Name), grid => grid.Value.GetInt32())
            : null;
    }

    /// <summary>Game thread: blocks that a grid lost between the snapshot of its ghost and the first feed can stay in
    /// the ghost, although the owner sends these changes again (<see cref="SendRecentAgain"/>). A full ghost with more
    /// blocks than the owner's grid once it is fed is built again. What the grid loses while that is fetched is missing
    /// once more, so the counts are compared until the ghost has no more than the grid, after 1 s, 2 s, 4 s and up to a
    /// minute: a grid under fire isn't built again without end. The same difference twice, without a match in between,
    /// ends it as well. A ghost with fewer blocks gets the new ones with the feed, and it holds no ids that another grid needs. Only one that couldn't
    /// be built whole is fetched again then. A shell has fewer blocks than its grid anyway.</summary>
    private static void CompareCounts(string source, Dictionary<long, int> counts)
    {
        bool open = false;
        long now = Environment.TickCount64;
        foreach (Ghost ghost in Ghosts.Values)
        {
            if (
                ghost.CompareMs == 0
                || ghost.Source != source
                || ghost.Unit != 0
                || ghost.Rebuilding
                || Occupied(ghost.Entity)
                || ghost.Built != Detail.Full
                || ghost.Entity is not { MarkedForClose: false } grid
            )
                continue;
            if (!counts.TryGetValue(ghost.SourceGrid, out int blocks) || now < ghost.RefreshAfterMs)
            {
                open |= now < ghost.CompareMs;
                continue;
            }
            if (grid.BlocksCount == blocks || grid.BlocksCount < blocks && !ghost.Lacking)
            {
                ghost.CompareMs = 0;
                ghost.Refreshes = 0;
                // SE-3203: building it again helped, so the same difference is a new one next time.
                ghost.Differed = default;
                continue;
            }
            var differs = (Here: grid.BlocksCount, There: blocks, ghost.Revision);
            // Built again with the same result, not just asked for in vain: blocks that this node doesn't know, or that a
            // grid simulated here has.
            if (
                (differs.Here, differs.There) == (ghost.Differed.Here, ghost.Differed.There)
                && differs.Revision != ghost.Differed.Revision
            )
            {
                ghost.CompareMs = 0;
                Log(
                    "ghost of grid "
                        + ghost.SourceGrid
                        + " still has "
                        + grid.BlocksCount
                        + " blocks and the grid "
                        + blocks
                        + ": it stays as it is"
                );
                continue;
            }
            ghost.Differed = differs;
            ghost.RefreshAfterMs = now + Math.Min(60000, 1000L << Math.Min(ghost.Refreshes++, 6));
            Log(
                "ghost of grid "
                    + ghost.SourceGrid
                    + " has "
                    + grid.BlocksCount
                    + " blocks and the grid "
                    + blocks
                    + ": it is built again"
            );
            Interlocked.Increment(ref m_idGhostsRefreshed);
            ghost.TooMany = grid.BlocksCount > blocks;
            Rebuild(ghost, Detail.Full);
        }
        // Not fed yet, or just built again: asked again soon and not only with the next renewal.
        if (open)
            Interlocked.Exchange(ref m_nextSubscribeMs, now + 500);
    }

    private static long m_idGhostsRefreshed;
}
