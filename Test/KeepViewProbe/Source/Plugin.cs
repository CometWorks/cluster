using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using Sandbox;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Gui;
using Sandbox.Game.Replication;
using Sandbox.Game.Replication.StateGroups;
using Sandbox.Game.Weapons;
using Sandbox.Game.World;
using SpaceEngineers.Game.Entities.Blocks;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.Library.Collections;
using VRage.Network;
using VRage.ObjectBuilders;
using VRage.Plugins;
using VRage.Replication;
using VRageMath;

namespace KeepViewProbe;

/// <summary>
/// SE-3007 bench: writes what happens to the client's grids, blocks and sounds as JSON lines to the file named by
/// CLUSTER_KEEP_VIEW_PROBE, once per event, with the time in Unix milliseconds: grid+ / grid- (a grid entered or left
/// the scene; obj is the entity object), block+ / block- (counts per frame), long (more than 50 ms between two of its
/// frames), sound (an emitter started or stopped), sync (more than 60 ms between two state updates from the server),
/// create / destroy (replicables, counted per frame), state (a grid's blocks, when they changed, at most once per 250
/// ms), texts (what <see cref="Texts"/> lists, on request), body (the player's own character object), bytes (received
/// per second), move (the server's update of a moving grid arrived) and still (a moving grid stood still on the
/// screen for more than 60 ms; step: how far it then jumped), raze (the server took blocks off a grid) and load (a
/// grid's data is there, and the client starts to build it), both with the frame; hit and integrity (what the server says
/// of a block, with the block's integrity here before it). Safe zones, floating objects and
/// bags: <see cref="LooseObjects"/>. All grids and characters at once, on request: <see cref="WatchView"/>.
/// </summary>
public class Plugin : IPlugin
{
    private static readonly StringBuilder Lines = new();
    private static readonly object Lock = new();
    private static readonly FieldInfo Emitter = AccessTools.Field(
        typeof(MySoundBlock),
        "m_soundEmitter"
    );

    private readonly Dictionary<long, MyCubeGrid> grids = new();
    private readonly Dictionary<long, (Vector3D At, long Since)> places = new();
    private readonly Dictionary<long, string> states = new();
    private readonly Dictionary<long, bool> sounds = new();
    private readonly Dictionary<long, MyCharacter> others = new();
    private readonly Dictionary<long, (int Added, int Removed, string What)> blocks = new();
    private object body;
    private string path;
    private bool worked;
    private long holdAt,
        nextTools;
    private int stateRound;
    private long nextState,
        nextFlush,
        nextBytes;

    internal static long LastSync,
        Received;
    internal static int Created;

    /// <summary>The network ids the client was told to remove since the last frame.</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentQueue<NetworkId> Destroyed =
        new();

    internal static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public void Init(object gameInstance)
    {
        path = Environment.GetEnvironmentVariable("CLUSTER_KEEP_VIEW_PROBE");
        if (path != null)
            new Harmony("KeepViewProbe").PatchAll(Assembly.GetExecutingAssembly());
    }

    internal static void Write(string kind, string rest)
    {
        lock (Lock)
            Lines
                .Append("{\"t\":")
                .Append(Now)
                .Append(",\"e\":\"")
                .Append(kind)
                .Append('"')
                .Append(rest)
                .Append("}\n");
    }

    public void Update()
    {
        if (path == null)
            return;
        long now = Now;
        if (lastUpdate != 0 && now - lastUpdate > 50)
            Write("long", $",\"ms\":{now - lastUpdate}");
        lastUpdate = now;
        // PATH.freeze, "MS": the client stands still that long, once. PATH.slow, "MS": from now on every frame takes that
        // much longer.
        if (Numbers(".freeze") is { } freeze)
        {
            Write("freeze", $",\"ms\":{freeze[0]}");
            System.Threading.Thread.Sleep((int)freeze[0]);
        }
        // PATH.late, "1": a grid's blocks become ready a frame after it. "0": as the game does it.
        if (Numbers(".late") is { } lateBlocks)
            LateBlocksPatch.On = lateBlocks[0] == 1;
        // PATH.mute, "1": the client no longer says what it has loaded. "0": it says all of it now. "2": it never says it, as
        // when loading fails, but does so again for what comes from now on. "0 MS": all of it now, but the cockpits that much
        // later.
        if (LateSeats.Count != 0 && now >= seatsAt)
        {
            Write("seats", $",\"said\":{LateSeats.Count}");
            while (LateSeats.TryDequeue(out var late))
                late.Callback.SendReplicableReady(late.Data);
        }
        if (Numbers(".mute") is { } mutes)
        {
            Muted = mutes[0] == 1;
            seatsAt = now + (mutes.Length > 1 ? (long)mutes[1] : 0);
            while (!Muted && Unsaid.TryDequeue(out var unsaid))
                if (unsaid.Seat && mutes.Length > 1)
                    LateSeats.Enqueue((unsaid.Callback, unsaid.Data));
                else if (mutes[0] == 0)
                    unsaid.Callback.SendReplicableReady(unsaid.Data);
                else
                    unsaid.Data.Return();
        }
        // PATH.lose, "1": the client doesn't get the removals it is sent. "0": it does again.
        if (Numbers(".lose") is { } loses)
            Loses = loses[0] != 0;
        if (Numbers(".slow") is { } slower)
            slow = (int)slower[0];
        if (slow > 0)
            System.Threading.Thread.Sleep(slow);
        Control.Sample();
        if (MySession.Static != null && MySession.Static.Ready)
        {
            Sample(now);
            EditTexts();
        }
        // PATH.view, entity ids: PATH.view.json has what the player sees of these grids, PATH.ID.xml each one's builder.
        if (File.Exists(path + ".view"))
        {
            long[] ids = File.ReadAllText(path + ".view")
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(long.Parse)
                .ToArray();
            File.Delete(path + ".view");
            GridView.Write(ids, path);
        }
        // PATH.open, a block's id: the player opens its inventory; empty: closes the terminal.
        if (File.Exists(path + ".open"))
        {
            string block = File.ReadAllText(path + ".open").Trim();
            File.Delete(path + ".open");
            if (block.Length == 0)
                MyGuiScreenTerminal.Hide();
            else if (MyEntities.TryGetEntityById(long.Parse(block), out MyEntity box))
                MyGuiScreenTerminal.Show(
                    MyTerminalPageEnum.Inventory,
                    MySession.Static.LocalCharacter,
                    box
                );
        }
        // PATH.box, "BLOCK [INDEX]": writes the items of the block's inventory; with an index the player first takes that stack.
        if (File.Exists(path + ".box"))
        {
            string[] ask = File.ReadAllText(path + ".box").Split(' ');
            File.Delete(path + ".box");
            MyInventory items = MyEntities.TryGetEntityById(long.Parse(ask[0]), out MyEntity box)
                ? MyEntityExtensions.GetInventory(box)
                : null;
            if (ask.Length > 1 && items?.GetItemAt(int.Parse(ask[1])) is { } item)
                MyInventory.TransferByUser(
                    items,
                    MyEntityExtensions.GetInventory(MySession.Static.LocalCharacter),
                    item.ItemId,
                    -1,
                    item.Amount
                );
            Write(
                "box",
                $",\"block\":{ask[0]},\"items\":\"{(items == null ? "" : GridView.Items(items, ids: true))}\""
                    + $",\"suit\":\"{GridView.Items(MyEntityExtensions.GetInventory(MySession.Static.LocalCharacter))}\""
            );
        }
        // It fades out for a moment.
        if (terminal != (terminal = MyGuiScreenTerminal.IsOpen))
            Write("terminal", $",\"open\":{(terminal ? "true" : "false")}");
        // PATH.hold, "type subtype": the player at the controls selects these tools and holds the button; empty: lets go.
        if (
            File.Exists(path + ".hold") && MySession.Static?.ControlledEntity is MyShipController at
        )
        {
            string[] what = File.ReadAllText(path + ".hold")
                .Split(' ', StringSplitOptions.RemoveEmptyEntries);
            File.Delete(path + ".hold");
            if (what.Length == 0)
                at.EndShoot(MyShootActionEnum.PrimaryAction);
            else
            {
                at.SwitchToWeapon(
                    MyDefinitionId.Parse("MyObjectBuilder_" + what[0] + "/" + what[1])
                );
                holdAt = now + 1500;
            }
        }
        if (holdAt != 0 && now > holdAt)
        {
            holdAt = 0;
            (MySession.Static?.ControlledEntity as MyShipController)?.BeginShoot(
                MyShootActionEnum.PrimaryAction
            );
        }
        if (now > nextTools && MySession.Static?.ControlledEntity is MyShipController seat)
        {
            nextTools = now + 500;
            string[] works = seat
                .CubeGrid.GetFatBlocks<MyFunctionalBlock>()
                .Where(block => block is IMyGunObject<MyDeviceBase> { IsShooting: true })
                .Select(block => "\"" + block.GetType().Name + "\"")
                .ToArray();
            if (works.Length > 0 || worked)
                Write(
                    "tools",
                    $",\"id\":{seat.CubeGrid.EntityId},\"works\":[{string.Join(',', works)}]"
                );
            worked = works.Length > 0;
        }
        if (MySession.Static?.LocalCharacter is { } self)
        {
            // PATH.pose, "x y z" + forward + up: the body stays in that pose for a second, whatever the server says, then
            // a "posed" line tells what the use key would act on. PATH.ask, "x y z": what is solid on the way there.
            if (Numbers(".pose") is { } pose)
                (held, heldUntil) = (pose, now + 1000);
            if (held != null)
                self.PositionComp.SetWorldMatrix(
                    MatrixD.CreateWorld(V(held, 0), (Vector3)V(held, 3), (Vector3)V(held, 6))
                );
            if (held != null && now > heldUntil)
            {
                Near("posed", self, V(held, 9));
                held = null;
            }
            if (Numbers(".ask") is { } to)
                Near("near", self, V(to, 0));
            // PATH.ids: what the client has of its server's objects, as {network id: type}.
            if (Numbers(".ids") != null)
            {
                Write("figures", $",\"rows\":[{string.Join(',', Figures(self))}]");
                Write("ids", $",\"objects\":{{{string.Join(',', Objects())}}}");
                Write("parts", $",\"rows\":[{string.Join(',', LooseParts())}]");
                Write("stale", $",\"blocks\":[{string.Join(',', StaleBlocks())}]");
            }
        }
        if (now < nextFlush)
            return;
        nextFlush = now + 100;
        lock (Lock)
        {
            if (Lines.Length > 0)
                File.AppendAllText(path, Lines.ToString());
            Lines.Clear();
        }
    }

    /// <summary>The bodies on the screen besides the player's own: [entity, identity, whether it sits].</summary>
    private static IEnumerable<string> Figures(MyCharacter self) =>
        MyEntities
            .GetEntities()
            .OfType<MyCharacter>()
            .Concat(
                MyEntities
                    .GetEntities()
                    .OfType<MyCubeGrid>()
                    .SelectMany(grid => grid.GetFatBlocks<MyCockpit>())
                    .Select(seat => seat.Pilot)
            )
            .Where(each => each is { MarkedForClose: false, InScene: true } && each != self)
            .Distinct()
            .Select(each =>
                $"[{each.EntityId},{each.GetPlayerIdentityId()},{(each.Parent != null ? "true" : "false")}]"
            );

    private static IEnumerable<string> Objects() =>
        (
            (Dictionary<NetworkId, IMyNetObject>)
                AccessTools
                    .Field(typeof(MyReplicationLayer), "m_networkIDToObject")
                    .GetValue(MyMultiplayer.Static.ReplicationLayer)
        )
            .Where(each => each.Value is IMyReplicable)
            .Select(each => $"\"{each.Key}\":\"{each.Value.GetType().Name}\"");

    /// <summary>The components of blocks whose object hangs under none that the client has: [network id, block, grid,
    /// whether the block is closed, whether the block under this id is a new one, and of each object of a block with this
    /// id "network id / whether its block is closed / whether it is the component's parent"].</summary>
    private static Dictionary<NetworkId, IMyNetObject> NetworkObjects() =>
        (Dictionary<NetworkId, IMyNetObject>)
            AccessTools
                .Field(typeof(MyReplicationLayer), "m_networkIDToObject")
                .GetValue(MyMultiplayer.Static.ReplicationLayer);

    /// <summary>The ids of blocks whose network object belongs to a closed copy: updates don't reach the new one.</summary>
    private static IEnumerable<long> StaleBlocks() =>
        NetworkObjects()
            .Values.OfType<MyExternalReplicable<MySyncedBlock>>()
            .Where(one => one.Instance is { Closed: true })
            .Select(one => one.Instance.EntityId);

    private static IEnumerable<string> LooseParts()
    {
        var all = NetworkObjects();
        var known = new HashSet<IMyNetObject>(all.Values);
        foreach ((NetworkId id, IMyNetObject one) in all)
        {
            if (one is not MyEventProxyEntityComponentReplicable part)
                continue;
            var block = part.Instance?.Entity as MyEntity;
            // The game's GetParent() throws for a component that has left its block.
            if (
                block is { Closed: false }
                && part.GetParent() is { } parent
                && known.Contains(parent)
            )
                continue;
            long asked = (long)AskedBlock.GetValue(part);
            long grid = (block as MyCubeBlock)?.CubeGrid?.EntityId ?? 0;
            bool again = MyEntities.TryGetEntityById(asked, out MyEntity now) && now != block;
            IMyReplicable hangsUnder = null;
            if (block is { Closed: false })
                hangsUnder = part.GetParent();
            string objects = string.Join(
                ' ',
                all.Where(each =>
                        each.Value is MyExternalReplicable<MySyncedBlock> { Instance: { } owner }
                        && owner.EntityId == asked
                    )
                    .Select(each =>
                        $"{each.Key}/{((MyExternalReplicable<MySyncedBlock>)each.Value).Instance.Closed}/{each.Value == hangsUnder}"
                    )
            );
            yield return $"[{id},{asked},{grid},{(block?.Closed != false ? "true" : "false")},{(again ? "true" : "false")},\"{objects} parent {(hangsUnder == null ? "none" : hangsUnder.IsValid)}\"]";
        }
    }

    /// <summary>The block that the server named with the component.</summary>
    private static readonly FieldInfo AskedBlock = AccessTools.Field(
        typeof(MyComponentReplicableBase<Sandbox.Game.EntityComponents.MyEventProxyEntityComponent>),
        "m_entityId"
    );

    private bool terminal;
    private double[] held;
    private long heldUntil;
    private int slow;
    private long lastUpdate;

    private static Vector3D V(double[] numbers, int at) =>
        new(numbers[at], numbers[at + 1], numbers[at + 2]);

    private static void Near(string kind, MyCharacter self, Vector3D to) =>
        Write(kind, $",\"rows\":{NearBodies.List(self.PositionComp.GetPosition(), 15, to)}");

    /// <summary>PATH.texts, "GRID[ TAG]": writes the grid's texts as the client has them, then adds the tag to each.</summary>
    private void EditTexts()
    {
        if (!File.Exists(path + ".texts"))
            return;
        string[] words = File.ReadAllText(path + ".texts").Split(' ');
        File.Delete(path + ".texts");
        if (!grids.TryGetValue(long.Parse(words[0]), out MyCubeGrid grid))
            return;
        string texts = string.Join(
            ',',
            Texts
                .Read(grid)
                .Select(one =>
                    $"\"{one.Key}\":\"{one.Value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n")}\""
                )
        );
        Write("texts", $",\"id\":{grid.EntityId},\"texts\":{{{texts}}}");
        if (words.Length > 1)
            Texts.Append(grid, words[1]);
    }

    internal static volatile bool Muted;
    internal static readonly System.Collections.Concurrent.ConcurrentQueue<(
        IReplicationClientCallback Callback,
        IPacketData Data,
        bool Seat
    )> Unsaid = new();
    private readonly Queue<(IReplicationClientCallback Callback, IPacketData Data)> LateSeats =
        new();
    private long seatsAt;
    internal static volatile bool Loses;

    private double[] Numbers(string suffix)
    {
        if (!File.Exists(path + suffix))
            return null;
        double[] numbers = File.ReadAllText(path + suffix)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(each => double.Parse(each, System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();
        // Created, but not written yet.
        if (numbers.Length == 0)
            return null;
        File.Delete(path + suffix);
        return numbers;
    }

    private void Sample(long now)
    {
        LooseObjects.Sample(now);
        var seen = new HashSet<long>();
        foreach (MyCubeGrid grid in MyEntities.GetEntities().OfType<MyCubeGrid>())
        {
            if (!grid.InScene || grid.MarkedForClose || grid.IsPreview)
                continue;
            seen.Add(grid.EntityId);
            Vector3D place = grid.PositionComp.GetPosition();
            places.TryGetValue(grid.EntityId, out (Vector3D At, long Since) last);
            if (last.At != place)
            {
                // Longer than two seconds: it was parked.
                if (now - last.Since is > 60 and < 2000)
                    Write(
                        "still",
                        FormattableString.Invariant(
                            $",\"id\":{grid.EntityId},\"gap\":{now - last.Since},\"step\":{Vector3D.Distance(last.At, place):0.00}"
                        )
                    );
                places[grid.EntityId] = (place, now);
            }
            if (grids.TryGetValue(grid.EntityId, out MyCubeGrid known) && known == grid)
                continue;
            if (known != null)
                Left(grid.EntityId, known);
            grids[grid.EntityId] = grid;
            grid.OnBlockAdded += Added;
            grid.OnBlockRemoved += Removed;
            Write(
                "grid+",
                $",\"id\":{grid.EntityId},\"obj\":{RuntimeHelpers.GetHashCode(grid)},\"blocks\":{grid.CubeBlocks.Count},\"cellsSum\":{RazePatch.SumOf(grid.CubeBlocks.Select(block => block.Position))},\"name\":\"{grid.DisplayName}\""
            );
        }
        foreach (long gone in grids.Keys.Where(id => !seen.Contains(id)).ToArray())
        {
            Left(gone, grids[gone]);
            grids.Remove(gone);
            states.Remove(gone);
        }
        foreach (KeyValuePair<long, (int Added, int Removed, string What)> each in blocks)
            Write(
                "block",
                $",\"id\":{each.Key},\"added\":{each.Value.Added},\"removed\":{each.Value.Removed},\"what\":\"{each.Value.What}\""
            );
        blocks.Clear();
        List<NetworkId> removed = new();
        while (Destroyed.TryDequeue(out NetworkId id))
            removed.Add(id);
        if (Created + removed.Count > 0)
            Write(
                "replicables",
                $",\"created\":{Created},\"destroyed\":{removed.Count},\"gone\":[{string.Join(",", removed)}]"
            );
        Created = 0;

        object character = MySession.Static.LocalCharacter;
        if (!ReferenceEquals(character, body))
        {
            body = character;
            Write(
                "body",
                $",\"obj\":{(character == null ? 0 : RuntimeHelpers.GetHashCode(character))}"
            );
        }
        // The other players' bodies, by identity: a puppet and the body it stands for are two entities.
        Dictionary<long, MyCharacter> there = MyEntities
            .GetEntities()
            .OfType<MyCharacter>()
            .Concat(
                grids
                    .Values.SelectMany(grid => grid.GetFatBlocks<MyCockpit>())
                    .Select(seat => seat.Pilot)
            )
            .Where(each => each is { MarkedForClose: false, InScene: true } && each != character)
            .GroupBy(each => each.GetPlayerIdentityId())
            .ToDictionary(each => each.Key, each => each.First());
        foreach (long who in others.Keys.Where(id => !there.ContainsKey(id)).ToArray())
        {
            Write("other-", $",\"id\":{who}");
            others.Remove(who);
        }
        foreach (KeyValuePair<long, MyCharacter> each in there)
        {
            if (others.TryGetValue(each.Key, out MyCharacter was) && was == each.Value)
                continue;
            others[each.Key] = each.Value;
            Write(
                "other+",
                $",\"id\":{each.Key},\"obj\":{RuntimeHelpers.GetHashCode(each.Value)},\"entity\":{each.Value.EntityId},\"seated\":{(each.Value.Parent != null ? "true" : "false")}"
            );
        }
        foreach (MyCubeGrid grid in grids.Values)
        foreach (MySoundBlock block in grid.GetFatBlocks<MySoundBlock>())
        {
            bool playing = (Emitter.GetValue(block) as MyEntity3DSoundEmitter)?.IsPlaying == true;
            if (sounds.TryGetValue(block.EntityId, out bool was) && was == playing)
                continue;
            sounds[block.EntityId] = playing;
            Write(
                "sound",
                $",\"id\":{block.EntityId},\"grid\":{grid.EntityId},\"jukebox\":{(block is MyJukebox ? "true" : "false")},\"playing\":{(playing ? "true" : "false")}"
            );
        }
        if (now >= nextState)
        {
            nextState = now + 250;
            WatchView.Answer(path, NetworkObjects().Values);
            stateRound++;
            foreach (MyCubeGrid grid in grids.Values)
                if (grid.CubeBlocks.Count < 400 || stateRound % 16 == 0)
                    State(grid);
        }
        if (now >= nextBytes)
        {
            nextBytes = now + 1000;
            Write("bytes", $",\"n\":{System.Threading.Interlocked.Exchange(ref Received, 0)}");
        }
    }

    private void Left(long id, MyCubeGrid grid)
    {
        grid.OnBlockAdded -= Added;
        grid.OnBlockRemoved -= Removed;
        Write("grid-", $",\"id\":{id},\"obj\":{RuntimeHelpers.GetHashCode(grid)}");
    }

    private void Added(MySlimBlock block) => Count(block, 1, 0);

    private void Removed(MySlimBlock block) => Count(block, 0, 1);

    private void Count(MySlimBlock block, int added, int removed)
    {
        long id = block.CubeGrid.EntityId;
        blocks.TryGetValue(id, out (int Added, int Removed, string What) was);
        blocks[id] = (
            was.Added + added,
            was.Removed + removed,
            was.What
                ?? $"{block.BlockDefinition.Id.SubtypeName}@{block.Position} {new System.Diagnostics.StackTrace(3, false).ToString().Replace('\n', '|').Replace("\r", "")}"
        );
    }

    // The same form as the test plugin's /keep-view-state.
    private void State(MyCubeGrid grid)
    {
        string state = string.Join(
            ",",
            grid.CubeBlocks.Select(block =>
                $"\"{block.Position.X},{block.Position.Y},{block.Position.Z}\":\"{block.BlockDefinition.Id.SubtypeName}|{Math.Round(block.Integrity / block.MaxIntegrity, 2):0.00}|{block.ColorMaskHSV.PackHSVToUint():x}|{(block.FatBlock as MyFunctionalBlock)?.Enabled}|{(block.FatBlock?.HasInventory == true ? Math.Round((double)block.FatBlock.GetInventory(0).CurrentMass, 1) : 0)}|{(block.FatBlock as MyTerminalBlock)?.CustomName}|{(block.FatBlock as MyTerminalBlock)?.CustomData}\""
            )
        );
        if (states.TryGetValue(grid.EntityId, out string was) && was == state)
            return;
        states[grid.EntityId] = state;
        Write("state", $",\"id\":{grid.EntityId},\"blocks\":{{{state}}}");
    }

    public void Dispose() { }
}

/// <summary>SE-3497: the game takes what its loading thread has finished until there is nothing more at that moment. So the
/// blocks of a new grid become ready in the grid's frame or, now and then, in the next one, when the grid has put its
/// pilots into their seats. Here it is always the next one.</summary>
[HarmonyPatch(typeof(MyEntityCreationThread), nameof(MyEntityCreationThread.ConsumeResult))]
internal static class LateBlocksPatch
{
    internal static bool On;
    private static int grids;

    private static void Prefix() =>
        grids = On ? MyEntities.GetEntities().OfType<MyCubeGrid>().Count() : 0;

    private static void Postfix(ref bool __result) =>
        __result &= !On || MyEntities.GetEntities().OfType<MyCubeGrid>().Count() <= grids;
}

[HarmonyPatch(typeof(MyReplicationClient), nameof(MyReplicationClient.OnServerStateSync))]
internal static class SyncPatch
{
    private static void Prefix(MyPacket packet)
    {
        long now = Plugin.Now,
            last = System.Threading.Interlocked.Exchange(ref Plugin.LastSync, now);
        System.Threading.Interlocked.Add(ref Plugin.Received, packet.BitStream.ByteLength);
        if (last != 0 && now - last > 60)
            Plugin.Write("sync", $",\"gap\":{now - last}");
    }
}

[HarmonyPatch(typeof(MyCubeGrid), nameof(MyCubeGrid.RazeBlocksClient))]
internal static class RazePatch
{
    /// <summary>The same for the same cells in any order: tells which part the blocks of a station went to.</summary>
    internal static long SumOf(IEnumerable<Vector3I> cells) =>
        cells.Sum(at => (long)((at.X * 73856093) ^ (at.Y * 19349663) ^ (at.Z * 83492791)));

    private static void Prefix(MyCubeGrid __instance, List<Vector3I> locations) =>
        Plugin.Write(
            "raze",
            $",\"id\":{__instance.EntityId},\"cells\":{locations.Count},\"cellsSum\":{SumOf(locations)},\"frame\":{MySandboxGame.Static.SimulationFrameCounter}"
        );
}

[HarmonyPatch(typeof(MySlimBlock), "DoDamageSlimBlock")]
internal static class HitPatch
{
    private static void Prefix(MySlimBlock.DoDamageSlimBlockMsg msg)
    {
        MySlimBlock block =
            MyEntities.TryGetEntityById(msg.GridEntityId, out MyEntity entity)
            && entity is MyCubeGrid grid
                ? grid.GetCubeBlock(msg.Position)
                : null;
        Write("hit", msg.GridEntityId, msg.Position, msg.Damage, block);
    }

    internal static void Write(string kind, long id, Vector3I at, float value, MySlimBlock block) =>
        Plugin.Write(
            kind,
            FormattableString.Invariant(
                $",\"id\":{id},\"at\":\"{at.X},{at.Y},{at.Z}\",\"value\":{value:0.#},\"was\":{block?.Integrity ?? -1:0.#},\"waits\":{block?.AccumulatedDamage ?? 0:0.#},\"frame\":{MySandboxGame.Static.SimulationFrameCounter}"
            )
        );
}

[HarmonyPatch(typeof(MyCubeGrid), "BlockIntegrityChanged")]
internal static class IntegrityPatch
{
    private static void Prefix(MyCubeGrid __instance, Vector3I pos, float integrity) =>
        HitPatch.Write(
            "integrity",
            __instance.EntityId,
            pos,
            integrity,
            __instance.GetCubeBlock(pos)
        );
}

[HarmonyPatch(
    typeof(MyEntities),
    nameof(MyEntities.InitAsync),
    typeof(MyEntity),
    typeof(MyObjectBuilder_EntityBase),
    typeof(bool),
    typeof(Action<MyEntity>),
    typeof(double),
    typeof(bool)
)]
internal static class LoadPatch
{
    private static void Prefix(MyObjectBuilder_EntityBase objectBuilder)
    {
        if (objectBuilder is MyObjectBuilder_CubeGrid)
            Plugin.Write(
                "load",
                $",\"id\":{objectBuilder.EntityId},\"frame\":{MySandboxGame.Static.SimulationFrameCounter}"
            );
    }
}

[HarmonyPatch(typeof(MyEntityPhysicsStateGroup), nameof(MyEntityPhysicsStateGroup.Serialize))]
internal static class MovePatch
{
    private static void Prefix(MyEntityPhysicsStateGroup __instance, BitStream stream)
    {
        if (stream.Reading && __instance.Entity is MyCubeGrid grid)
            Plugin.Write("move", $",\"id\":{grid.EntityId}");
    }
}

[HarmonyPatch(
    typeof(MyReplicationClient),
    nameof(MyReplicationClient.ProcessReplicationCreateBegin)
)]
internal static class CreatePatch
{
    private static void Prefix(MyPacket packet)
    {
        System.Threading.Interlocked.Increment(ref Plugin.Created);
        System.Threading.Interlocked.Add(ref Plugin.Received, packet.BitStream.ByteLength);
    }
}

[HarmonyPatch(
    typeof(Sandbox.Engine.Multiplayer.MyMultiplayerClientBase),
    "VRage.Replication.IReplicationClientCallback.SendReplicableReady"
)]
internal static class MutePatch
{
    private static bool Prefix(IReplicationClientCallback __instance, IPacketData data)
    {
        if (Plugin.Muted)
            Plugin.Unsaid.Enqueue((__instance, data, SayingPatch.Seat));
        return !Plugin.Muted;
    }
}

/// <summary>Whether what the client confirms just now is a cockpit.</summary>
[HarmonyPatch(typeof(MyReplicationClient), "SetReplicableReady")]
internal static class SayingPatch
{
    internal static bool Seat;

    private static void Prefix(IMyReplicable replicable, out bool __state) =>
        (__state, Seat) = (
            Seat,
            replicable is MyExternalReplicable<MySyncedBlock> { Instance: MyCockpit }
        );

    private static void Postfix(bool __state) => Seat = __state;
}

[HarmonyPatch(typeof(MyReplicationClient), nameof(MyReplicationClient.ProcessReplicationDestroy))]
internal static class DestroyPatch
{
    private static bool Prefix(MyPacket packet)
    {
        if (Plugin.Loses)
        {
            packet.Return();
            return false;
        }
        long position = packet.BitStream.BitPosition;
        Plugin.Destroyed.Enqueue(packet.BitStream.ReadNetworkId());
        packet.BitStream.SetBitPositionRead(position);
        return true;
    }
}

/// <summary>SE-3261: when a player's body arrives and goes again, in the order the client gets it. A body that is removed
/// while it is still loading ends up in the world without belonging to its player.</summary>
[HarmonyPatch(typeof(MyReplicationClient))]
internal static class BodyPatch
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        NetworkId,
        byte
    > Bodies = new();

    private static readonly System.Reflection.MethodInfo TypeOf = AccessTools.Method(
        typeof(MyReplicationLayer),
        "GetTypeByTypeId"
    );

    /// <summary>The client still loads this object: the table's type is private to the game.</summary>
    private static bool Loads(object pending, NetworkId id) =>
        (bool)
            AccessTools
                .Method(pending.GetType(), "ContainsKey")
                .Invoke(pending, new object[] { id });

    [HarmonyPrefix]
    [HarmonyPatch(nameof(MyReplicationClient.ProcessReplicationCreate))]
    private static void Create(MyReplicationClient __instance, MyPacket packet)
    {
        long position = packet.BitStream.BitPosition;
        TypeId type = packet.BitStream.ReadTypeId();
        NetworkId id = packet.BitStream.ReadNetworkId();
        packet.BitStream.SetBitPositionRead(position);
        if (
            (TypeOf.Invoke(__instance, new object[] { type }) as Type)?.Name
            != "MyCharacterReplicable"
        )
            return;
        Bodies[id] = 0;
        Plugin.Write("bodycreate", $",\"id\":{id}");
    }

    [HarmonyPrefix]
    [HarmonyPatch(nameof(MyReplicationClient.ProcessReplicationDestroy))]
    private static void Destroy(object ___m_pendingReplicables, MyPacket packet)
    {
        long position = packet.BitStream.BitPosition;
        NetworkId id = packet.BitStream.ReadNetworkId();
        packet.BitStream.SetBitPositionRead(position);
        if (Bodies.ContainsKey(id))
            Plugin.Write(
                "bodydestroy",
                $",\"id\":{id},\"loading\":{(Loads(___m_pendingReplicables, id) ? "true" : "false")}"
            );
    }
}
