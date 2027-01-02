using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Common.ObjectBuilders.Definitions;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.GameSystems.BankingAndCurrency;
using Sandbox.Game.Gui;
using Sandbox.Game.Replication;
using Sandbox.Game.World;
using VRage;
using VRage.FileSystem;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRage.Plugins;
using VRageMath;

namespace InventoryProbe;

/// <summary>
/// SE-3481 bench, on a client, a node or a single server: takes one command per file DATA/inventory-probe.ask
/// ("NUMBER COMMAND ARGS") on the game's thread and writes "NUMBER JSON" to DATA/inventory-probe.answer. An OWNER
/// is a block's id, "me" (the client's own body) or "@STEAMID" (that player's body, on a server).
/// </summary>
public class Plugin : IPlugin
{
    private const BindingFlags Any =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly string[] Goods =
    {
        "Component/SteelPlate",
        "Ingot/Iron",
        "Component/Construction",
        "Ore/Ice",
    };
    private static readonly Dictionary<MyInventory, int> s_churn = new();
    private static readonly Random s_random = new(1);
    private static string s_bought = "";
    private static int s_frame,
        s_churned;

    public void Init(object gameInstance) { }

    public void Dispose() { }

    public void Update()
    {
        if (s_watch != null && MySession.Static?.Ready == true)
            Watch();
        if (s_churn.Count != 0 && ++s_frame % 6 == 0)
            Churn();
        string path = Path.Combine(MyFileSystem.UserDataPath ?? "", "inventory-probe");
        if (MySession.Static?.Ready != true || !File.Exists(path + ".ask"))
            return;
        string[] ask = File.ReadAllText(path + ".ask").Trim().Split(' ');
        File.Delete(path + ".ask");
        string answer;
        try
        {
            answer = Run(ask[1], ask.Skip(2).ToArray());
        }
        catch (Exception error)
        {
            answer =
                "{\"error\":\""
                + (error.GetType().Name + ": " + error.Message)
                    .Replace('"', '\'')
                    .Replace('\n', ' ')
                    .Replace('\\', '/')
                + "\"}";
        }
        File.WriteAllText(path + ".new", ask[0] + " " + answer);
        File.Move(path + ".new", path + ".answer", true);
    }

    private static string Run(string command, string[] args)
    {
        switch (command)
        {
            // items OWNER [STEAMID]: with a player, also what this server believes the player's client has.
            case "items":
                return Items(Inventory(args[0]), args.Length > 1 ? ulong.Parse(args[1]) : 0);
            // all GRID: the items of every container of the grid, by block.
            case "all":
                return $"{{\"owner\":\"{args[0]}\",\"items\":{{"
                    + string.Join(
                        ",",
                        All(Entity(args[0]))
                            .OrderBy(i => i.Owner.EntityId)
                            .Select(i =>
                                $"\"{i.Owner.EntityId}\":[{string.Join(",", i.GetItems().Select(x => Item(x, x.Amount)))}]"
                            )
                    )
                    + "}}";
            // add OWNER TYPE/SUBTYPE AMOUNT
            case "add":
                var content = (MyObjectBuilder_PhysicalObject)
                    MyObjectBuilderSerializerKeen.CreateNewObject(
                        MyDefinitionId.Parse("MyObjectBuilder_" + args[1])
                    );
                return Done(Inventory(args[0]).AddItems(Amount(args[2]), content));
            // datapad OWNER CHARACTERS [cyrillic]: one with a random text that long (the game cuts it at 1,000).
            case "datapad":
                var pad = new MyObjectBuilder_Datapad
                {
                    SubtypeName = "Datapad",
                    Name = "Test",
                    Data = string.Concat(
                        Enumerable
                            .Range(0, int.Parse(args[1]))
                            .Select(_ => (char)((args.Length > 2 ? 'а' : 'a') + s_random.Next(26)))
                    ),
                };
                return Done(Inventory(args[0]).AddItems(1, pad));
            // take OWNER TYPE/SUBTYPE AMOUNT
            case "remove":
                Inventory(args[0])
                    .RemoveItemsOfType(
                        Amount(args[2]),
                        MyDefinitionId.Parse("MyObjectBuilder_" + args[1])
                    );
                return Done(true);
            // late OWNER STEAMID: the player's client loses this inventory's replicable, as if its grid had come without it.
            case "late":
            {
                object server = MyMultiplayer.Static.ReplicationLayer;
                var clients = (IDictionary)
                    server.GetType().GetField("m_clientStates", Any).GetValue(server);
                object client = clients[
                    new VRage.Network.Endpoint(
                        new VRage.Network.EndpointId(ulong.Parse(args[1])),
                        0
                    )
                ];
                foreach (MyInventory one in All(Entity(args[0])))
                    server
                        .GetType()
                        .GetMethod("RemoveForClient", Any)
                        .Invoke(
                            server,
                            new[] { MyExternalReplicable.FindByObject(one), client, (object)true }
                        );
                return Done(true);
            }
            // churn OWNER|GRID TIMES: that many changes of its items, ten a second; 0: no more. How many were made in all.
            case "churn":
                if (int.Parse(args[1]) > 0)
                    foreach (MyInventory one in All(Entity(args[0])))
                        s_churn[one] = int.Parse(args[1]);
                else
                    s_churn.Clear();
                return $"{{\"made\":{s_churned}}}";
            // move FROM TO INDEX AMOUNT [TO-INDEX]: as a drag in the inventory screen does.
            case "move":
            {
                MyInventory from = Inventory(args[0]);
                int slot = int.Parse(args[2]);
                MyPhysicalInventoryItem? item =
                    slot < from.GetItems().Count ? from.GetItems()[slot] : null;
                if (item == null)
                    return Done(false);
                MyFixedPoint amount = MyFixedPoint.Min(Amount(args[3]), item.Value.Amount);
                MyInventory.TransferByUser(
                    from,
                    Inventory(args[1]),
                    item.Value.ItemId,
                    args.Length > 4 ? int.Parse(args[4]) : -1,
                    amount
                );
                return Done(true);
            }
            // screen [BLOCK]: opens the inventory screen on the block, or closes it.
            case "screen":
                if (args.Length == 0)
                    MyGuiScreenTerminal.Hide();
                else
                    MyGuiScreenTerminal.Show(
                        VRage.Game.ModAPI.MyTerminalPageEnum.Inventory,
                        MySession.Static.LocalCharacter,
                        Entity(args[0])
                    );
                return Done(true);
            // base X Y Z STEAMID SLABS
            case "base":
                return Base(
                    new Vector3D(Number(args[0]), Number(args[1]), Number(args[2])),
                    Player(args[3]).Identity.IdentityId,
                    int.Parse(args[4])
                );
            // offer STORE TYPE/SUBTYPE AMOUNT: for sale; the goods come with "add".
            case "offer":
            {
                var store = (MyStoreBlock)Entity(args[0]);
                MyDefinitionId goods = MyDefinitionId.Parse("MyObjectBuilder_" + args[1]);
                var result = store.InsertOffer(
                    new VRage.Game.ModAPI.Ingame.MyStoreItemDataSimple(
                        goods,
                        int.Parse(args[2]),
                        400
                    ),
                    out long id
                );
                return $"{{\"result\":\"{result}\",\"id\":\"{id}\"}}";
            }
            case "money":
                MyBankingSystem.ChangeBalance(
                    Player(args[0]).Identity.IdentityId,
                    long.Parse(args[1])
                );
                return Done(true);
            // buy STORE OFFER AMOUNT; bought: the answer to the last one.
            case "buy":
            {
                s_bought = "";
                typeof(MyStoreBlock)
                    .GetMethod("CreateBuyRequest", Any)
                    .Invoke(
                        Entity(args[0]),
                        new object[]
                        {
                            long.Parse(args[1]),
                            int.Parse(args[2]),
                            MySession.Static.LocalCharacter.EntityId,
                            0d,
                            (Action<MyStoreBuyItemResult>)(r => s_bought = r.Result.ToString()),
                        }
                    );
                return Done(true);
            }
            case "bought":
                return $"{{\"result\":\"{s_bought}\"}}";
            case "kill":
            {
                MyCharacter body = Player(args[0]).Character;
                body.DoDamage(10000f, MyDamageType.Suicide, true, 0L);
                return Done(true);
            }
            // place STEAMID X Y Z
            case "place":
            {
                MyCharacter body = Player(args[0]).Character;
                if (body.Parent is MyCockpit)
                    return Done(false);
                body.Physics?.ClearSpeed();
                body.PositionComp.SetPosition(
                    new Vector3D(Number(args[1]), Number(args[2]), Number(args[3]))
                );
                return Done(true);
            }
            // sit STEAMID COCKPIT; stand STEAMID
            case "sit":
                ((MyCockpit)Entity(args[1])).AttachPilot(Player(args[0]).Character, 0);
                return Done(true);
            // ship GRID SPEED: the grid flies off along X at that speed.
            case "ship":
            {
                var ship = (MyCubeGrid)Entity(args[0]);
                if (ship.IsStatic)
                    ship.OnConvertToDynamic();
                ship.Physics.LinearVelocity = new Vector3((float)Number(args[1]), 0, 0);
                return Done(!ship.IsStatic);
            }
            // aboard STEAMID GRID X Y Z: the body there, from the grid's middle, with the grid's speed.
            case "aboard":
            {
                MyCharacter body = Player(args[0]).Character;
                MyEntity deck = Entity(args[1]);
                body.PositionComp.SetPosition(
                    deck.PositionComp.GetPosition()
                        + new Vector3D(Number(args[2]), Number(args[3]), Number(args[4]))
                );
                if (body.Physics != null)
                    body.Physics.LinearVelocity = deck.Physics?.LinearVelocity ?? Vector3.Zero;
                return Done(body.Parent == null);
            }
            // walk WHO: on foot, without the jetpack.
            case "walk":
                (
                    args[0] == "me" ? MySession.Static.LocalCharacter : Player(args[0]).Character
                )?.JetpackComp?.TurnOnJetpack(false);
                return Done(true);
            // watch WHO GRID Y: from now on how high the body is above Y, each frame. watched: that, and what was missing.
            case "watch":
                s_watch = new Watched
                {
                    Who = args[0],
                    Grid = long.Parse(args[1]),
                    Top = Number(args[2]),
                };
                return Done(true);
            case "watched":
                return s_watch == null ? "{}" : s_watch.ToString();
            case "stand":
                (Player(args[0]).Character.Parent as MyCockpit)?.RemovePilot();
                return Done(true);
            default:
                throw new ArgumentException("unknown command " + command);
        }
    }

    private sealed class Watched
    {
        public string Who;
        public long Grid;
        public double Top,
            Last,
            Lowest = double.MaxValue;
        public int Frames,
            NoBody,
            NoGrid,
            NoPhysics,
            Below,
            BelowNoGrid,
            Jetpack,
            Seated,
            Off;
        public double Farthest;
        public readonly List<string> Path = new();

        public override string ToString() =>
            FormattableString.Invariant(
                $"{{\"lowest\":{(Lowest == double.MaxValue ? 0 : Lowest):0.00},\"last\":{Last:0.00},\"frames\":{Frames},\"noBody\":{NoBody},\"noGrid\":{NoGrid},\"noPhysics\":{NoPhysics},\"below\":{Below},\"belowNoGrid\":{BelowNoGrid},\"jetpack\":{Jetpack},\"seated\":{Seated},\"off\":{Off},\"farthest\":{Farthest:0.0},\"path\":[{string.Join(",", Path)}]}}"
            );
    }

    private static Watched s_watch;

    private static void Watch()
    {
        Watched w = s_watch;
        w.Frames++;
        MyCharacter body =
            w.Who == "me"
                ? MySession.Static.LocalCharacter
                : MySession
                    .Static.Players.GetOnlinePlayers()
                    .FirstOrDefault(p => p.Id.SteamId == ulong.Parse(w.Who.TrimStart('@')))
                    ?.Character;
        bool grid =
            MyEntities.TryGetEntityById(w.Grid, out MyEntity floor) && !floor.MarkedForClose;
        bool solid = grid && floor.Physics?.IsInWorld == true;
        if (!grid)
            w.NoGrid++;
        else if (!solid)
            w.NoPhysics++;
        if (body == null || body.MarkedForClose || body.IsDead)
        {
            w.NoBody++;
            return;
        }
        if (body.Parent != null)
        {
            w.Seated++;
            return;
        }
        w.Last = body.PositionComp.GetPosition().Y - w.Top;
        w.Lowest = Math.Min(w.Lowest, w.Last);
        if (body.JetpackRunning)
            w.Jetpack++;
        if (w.Last < -0.3)
        {
            w.Below++;
            if (!solid)
                w.BelowNoGrid++;
        }
        Vector3D off = grid
            ? body.PositionComp.GetPosition() - floor.PositionComp.GetPosition()
            : Vector3D.Zero;
        if (solid)
        {
            // Where this side has the body, seen from the deck it stands on.
            double aside = Math.Sqrt(off.X * off.X + off.Z * off.Z);
            w.Farthest = Math.Max(w.Farthest, aside);
            if (aside > 14)
                w.Off++;
        }
        if (w.Frames % 15 != 0 || w.Path.Count >= 400)
            return;
        w.Path.Add(
            FormattableString.Invariant(
                $"[{w.Frames},{w.Last:0.0},{off.X:0.0},{off.Z:0.0},{(solid ? 1 : 0)},{(body.JetpackRunning ? 1 : 0)}]"
            )
        );
    }

    private static void Churn()
    {
        foreach ((MyInventory inventory, int left) in s_churn.ToArray())
        {
            if (left == 0 || inventory.Owner?.MarkedForClose != false)
            {
                s_churn.Remove(inventory);
                continue;
            }
            s_churn[inventory] = left - 1;
            MyDefinitionId item = MyDefinitionId.Parse(
                "MyObjectBuilder_" + Goods[s_random.Next(Goods.Length)]
            );
            // Whole stacks go now and then, so that they come back under another id.
            if (s_random.Next(3) == 0)
                inventory.RemoveItemsOfType(s_random.Next(4) == 0 ? 100000 : 2, item);
            else
                inventory.AddItems(
                    s_random.Next(1, 4),
                    MyObjectBuilderSerializerKeen.CreateNewObject(item)
                );
            s_churned++;
        }
    }

    private static string Done(bool done) => $"{{\"done\":{(done ? "true" : "false")}}}";

    private static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);

    private static MyFixedPoint Amount(string text) => (MyFixedPoint)Number(text);

    private static MyPlayer Player(string steamId) =>
        MySession
            .Static.Players.GetOnlinePlayers()
            .FirstOrDefault(p => p.Id.SerialId == 0 && p.Id.SteamId == ulong.Parse(steamId))
        ?? throw new KeyNotFoundException("no player " + steamId);

    private static MyEntity Entity(string owner)
    {
        if (owner == "me")
            return MySession.Static.LocalCharacter ?? throw new KeyNotFoundException("no body");
        if (owner[0] == '@')
            return Player(owner.Substring(1)).Character
                ?? throw new KeyNotFoundException("no body");
        return MyEntities.TryGetEntityById(long.Parse(owner), out MyEntity entity)
            ? entity
            : throw new KeyNotFoundException("no entity " + owner);
    }

    private static MyInventory Inventory(string owner) =>
        MyEntityExtensions.GetInventory(Entity(owner), 0)
        ?? throw new KeyNotFoundException("no inventory in " + owner);

    /// <summary>The one inventory of a block or body, or those of all containers of a grid.</summary>
    private static IEnumerable<MyInventory> All(MyEntity of) =>
        of is MyCubeGrid grid
            ? grid.GetFatBlocks()
                .OfType<MyCargoContainer>()
                .Select(block => MyEntityExtensions.GetInventory(block, 0))
            : new[] { MyEntityExtensions.GetInventory(of, 0) };

    private static object Field(object of, string name) =>
        of.GetType().GetField(name, Any)?.GetValue(of);

    /// <summary>With the length of its text, a datapad's.</summary>
    private static string Item(MyPhysicalInventoryItem item, MyFixedPoint amount) =>
        $"[{item.ItemId},\"{item.Content.TypeId.ToString().Replace("MyObjectBuilder_", "")}/{item.Content.SubtypeName}\",{amount.RawValue}"
        + (item.Content is MyObjectBuilder_Datapad pad ? $",{pad.Data?.Length ?? 0}]" : "]");

    private static string Items(MyInventory inventory, ulong client)
    {
        string text =
            $"{{\"owner\":\"{inventory.Owner.EntityId}\",\"mass\":{((double)inventory.CurrentMass).ToString("F3", CultureInfo.InvariantCulture)},\"items\":["
            + string.Join(",", inventory.GetItems().Select(i => Item(i, i.Amount)))
            + "]";
        if (
            MyExternalReplicable.FindByObject(inventory) is { } replicable
            && Field(replicable, "m_stateGroup") is { } group
        )
        {
            if (client == 0)
                text +=
                    $",\"next\":{Field(group, "m_nextExpectedPacketId")},\"waiting\":{(Field(group, "m_buffer") as ICollection)?.Count ?? 0}";
            else if (Field(group, "m_clientInventoryUpdate") is IDictionary records)
                foreach (DictionaryEntry record in records)
                    if (((VRage.Network.Endpoint)record.Key).Id.Value == client)
                        text +=
                            $",\"message\":{Field(record.Value, "CurrentMessageId")},\"dirty\":{Field(record.Value, "Dirty").ToString().ToLowerInvariant()}"
                            + $",\"sent\":{((ICollection)Field(record.Value, "SendPackets")).Count},\"failed\":{((ICollection)Field(record.Value, "FailedIncompletePackets")).Count}"
                            + ",\"held\":["
                            + string.Join(
                                ",",
                                ((IEnumerable)Field(record.Value, "ClientItems"))
                                    .Cast<object>()
                                    .Select(row =>
                                        Item(
                                            (MyPhysicalInventoryItem)Field(row, "Item"),
                                            (MyFixedPoint)Field(row, "Amount")
                                        )
                                    )
                            )
                            + "]";
        }
        return text + "}";
    }

    private static string Base(Vector3D at, long owner, int slabs)
    {
        var grid = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        grid.GridSizeEnum = MyCubeSize.Large;
        grid.IsStatic = true;
        grid.CreatePhysics = true;
        grid.PersistentFlags =
            MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows;
        grid.PositionAndOrientation = new MyPositionAndOrientation(at, Vector3.Forward, Vector3.Up);
        grid.DisplayName = "inventory-base";
        T Add<T>(string subtype, int x, int y, int z)
            where T : MyObjectBuilder_CubeBlock, new()
        {
            T block = MyObjectBuilderSerializerKeen.CreateNewObject<T>(subtype);
            block.Min = new SerializableVector3I(x, y, z);
            block.Owner = block.BuiltBy = owner;
            grid.CubeBlocks.Add(block);
            return block;
        }
        for (int x = -5; x <= 5; x++)
        for (int z = -5; z <= 5; z++)
            Add<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock", x, 0, z);
        Add<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock", -4, 1, -4).CurrentStoredPower =
            3f;
        Add<MyObjectBuilder_Cockpit>("LargeBlockCockpit", 0, 1, -3);
        Add<MyObjectBuilder_CargoContainer>("LargeBlockSmallContainer", 3, 1, -3);
        Add<MyObjectBuilder_StoreBlock>("StoreBlock", -3, 1, -1);
        Add<MyObjectBuilder_MedicalRoom>("LargeMedicalRoom", 3, 1, 2);
        var field = Add<MyObjectBuilder_GravityGenerator>("", 0, -1, 0);
        field.FieldSize = new SerializableVector3(150, 150, 150);
        field.GravityAcceleration = 9.81f;
        // Slabs of containers and lights under it: a base that takes a node a while.
        for (int i = 0; i < slabs; i++)
        {
            (int x, int y, int z) = (i % 11 - 5, -2 - i / 121, i / 11 % 11 - 5);
            if (i % 10 == 3)
                Add<MyObjectBuilder_CargoContainer>("LargeBlockSmallContainer", x, y, z);
            else
                Add<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock", x, y, z);
        }
        var made = (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(grid, false);
        string Id<T>()
            where T : MyCubeBlock => made.GetFatBlocks().OfType<T>().First().EntityId.ToString();
        return $"{{\"grid\":\"{made.EntityId}\",\"cargo\":\"{Id<MyCargoContainer>()}\",\"store\":\"{Id<MyStoreBlock>()}\",\"seat\":\"{Id<MyCockpit>()}\",\"blocks\":{made.BlocksCount}}}";
    }
}
