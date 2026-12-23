using System;
using System.Collections.Generic;
using System.Linq;
using ClusterPlugin;
using ObjectBuilders.SafeZone;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Definitions;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using SpaceEngineers.Game.Entities.Blocks.SafeZone;
using SpaceEngineers.Game.EntityComponents.Blocks;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI.Ingame;
using VRage.Game.ObjectBuilders.Definitions;
using VRage.Network;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRage.Utils;
using VRageMath;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2849 rig (Test/ghost_money_scenario.py): what a player's request takes or gives at a ghost.
/// <c>POST /ghost-money-test-station?x=&amp;y=&amp;z=&amp;owner=&amp;poster=</c> spawns a powered station with a contract block, a store
/// and a cargo container of the player, a contract block and a store of the poster (one acquisition contract, an offer
/// and an order), a safe zone block, a finished armor block to grind and an unfinished one to weld.
/// <c>POST /ghost-money-test-request?client=&amp;grid=&amp;op=[&amp;contract=]</c> runs the block's own server handler with the
/// player as the sender, as the player's client would call it.
/// <c>GET /ghost-money-test-state?grid=&amp;client=</c> is everything such a request can change on this node.
/// </summary>
internal static class GhostMoneyTestRoutes
{
    private static readonly MyDefinitionId Plate = MyDefinitionId.Parse(
        "MyObjectBuilder_Component/SteelPlate"
    );
    private static readonly MyDefinitionId Part = MyDefinitionId.Parse(
        "MyObjectBuilder_Component/Construction"
    );
    private static readonly MyDefinitionId Armor = new(
        typeof(MyObjectBuilder_CubeBlock),
        "LargeBlockArmorBlock"
    );
    private const int Reward = 1000,
        Price = 1000,
        OfferPrice = 5000; // the game refuses an offer below the item's minimum price

    public static void Register()
    {
        TestRoutes.Add(
            "POST",
            "/ghost-money-test-station",
            context =>
            {
                Vector3D at = new(
                    TestRoutes.Double(context, "x"),
                    TestRoutes.Double(context, "y"),
                    TestRoutes.Double(context, "z")
                );
                long owner = TestRoutes.Long(context, "owner"),
                    poster = TestRoutes.Long(context, "poster");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Spawn(at, owner, poster))
                );
            }
        );
        TestRoutes.Add(
            "POST",
            "/ghost-money-test-request",
            context =>
            {
                ulong client = (ulong)TestRoutes.Long(context, "client");
                long grid = TestRoutes.Long(context, "grid");
                string op = TestRoutes.Query(context, "op");
                long contract = long.Parse(TestRoutes.Query(context, "contract", "0"));
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() => Request(client, grid, op, contract))
                );
            }
        );
        TestRoutes.Add(
            "GET",
            "/ghost-money-test-state",
            context =>
            {
                long grid = TestRoutes.Long(context, "grid");
                ulong client = (ulong)TestRoutes.Long(context, "client");
                TestRoutes.Json(context, 200, TestRoutes.OnGameThread(() => State(grid, client)));
            }
        );
    }

    private static T Block<T>(string subtype)
        where T : MyObjectBuilder_CubeBlock, new() =>
        MyObjectBuilderSerializerKeen.CreateNewObject<T>(subtype);

    // Block names tell the player's blocks from the poster's.
    private static T Named<T>(MyCubeGrid grid, string name)
        where T : MyTerminalBlock =>
        grid.GetFatBlocks<T>().First(b => b.CustomName.ToString() == name);

    private static object Spawn(Vector3D at, long owner, long poster)
    {
        var builder = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_CubeGrid>();
        builder.GridSizeEnum = MyCubeSize.Large;
        builder.IsStatic = true;
        builder.CreatePhysics = true;
        builder.PersistentFlags =
            MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.CastShadows;
        builder.PositionAndOrientation = new MyPositionAndOrientation(
            at,
            Vector3D.Backward,
            Vector3D.Up
        );
        builder.DisplayName = "se2849-ghost-money-station";
        void Add(MyObjectBuilder_CubeBlock block, int x, int y, long blockOwner, int z = 0)
        {
            block.Min = new SerializableVector3I(x, y, z);
            block.Owner = block.BuiltBy = blockOwner;
            block.ShareMode = MyOwnershipShareModeEnum.All;
            builder.CubeBlocks.Add(block);
        }
        MyObjectBuilder_CargoContainer Cargo(string name)
        {
            var cargo = Block<MyObjectBuilder_CargoContainer>("LargeBlockSmallContainer");
            cargo.CustomName = name;
            return cargo;
        }
        // A contract block has no inventory: goods go through its conveyor ports, below it and behind it.
        Add(Cargo("poster's cargo"), 5, 0, poster);
        Add(Cargo("poster's cargo"), 5, 1, poster, 1);
        for (int x = 0; x < 9; x++)
            if (x != 5)
                Add(Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock"), x, 0, owner);
        var contracts = Block<MyObjectBuilder_ContractBlock>("ContractBlock");
        contracts.CustomName = "own contracts";
        Add(contracts, 0, 1, owner);
        var store = Block<MyObjectBuilder_StoreBlock>("StoreBlock");
        store.CustomName = "own store";
        Add(store, 1, 1, owner);
        Add(Cargo("own cargo"), 2, 1, owner);
        // 3: to grind, 4: to weld.
        Add(Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock"), 3, 1, owner);
        var unfinished = Block<MyObjectBuilder_CubeBlock>("LargeBlockArmorBlock");
        unfinished.IntegrityPercent = unfinished.BuildPercent = 0.3f;
        Add(unfinished, 4, 1, owner);
        contracts = Block<MyObjectBuilder_ContractBlock>("ContractBlock");
        contracts.CustomName = "poster's contracts";
        contracts.AnyoneCanUse = true;
        Add(contracts, 5, 1, poster);
        store = Block<MyObjectBuilder_StoreBlock>("StoreBlock");
        store.CustomName = "poster's store";
        store.AnyoneCanUse = true;
        Add(store, 6, 1, poster);
        Add(Block<MyObjectBuilder_SafeZoneBlock>("SafeZoneBlock"), 7, 1, owner);
        for (int x = 0; x < 4; x++)
        {
            var battery = Block<MyObjectBuilder_BatteryBlock>("LargeBlockBatteryBlock");
            battery.CurrentStoredPower = 3;
            battery.Enabled = true;
            Add(battery, x, -1, owner);
        }
        if (MyEntities.CreateFromObjectBuilderAndAdd(builder, false) is not MyCubeGrid grid)
            throw new InvalidOperationException("The station was not created");

        MyStoreBlock shop = Named<MyStoreBlock>(grid, "poster's store");
        shop.GetInventory().AddItems(20, MyObjectBuilderSerializerKeen.CreateNewObject(Plate));
        shop.InsertOffer(new MyStoreItemDataSimple(Plate, 20, OfferPrice), out long offer);
        shop.InsertOrder(new MyStoreItemDataSimple(Part, 20, Price), out long order);
        grid.GetFatBlocks<MySafeZoneBlock>()
            .First()
            .GetInventory()
            .AddItems(
                5,
                MyObjectBuilderSerializerKeen.CreateNewObject(
                    MyDefinitionId.Parse("MyObjectBuilder_Component/ZoneChip")
                )
            );
        long block = Named<MyContractBlock>(grid, "poster's contracts").EntityId;
        var posted = MyAPIGateway.ContractSystem.AddContract(
            new Sandbox.ModAPI.Contracts.MyContractAcquisition(
                block,
                Reward,
                0,
                3600,
                block,
                Plate,
                3
            )
        );
        Vector3D Cell(int x) => grid.GridIntegerToWorld(new Vector3I(x, 1, 0));
        return new
        {
            grid = grid.EntityId,
            contractBlock = block,
            contract = posted.ContractId,
            offer,
            order,
            grind = Triple(Cell(3)),
            weld = Triple(Cell(4)),
            position = Triple(at),
        };
    }

    private static MyPlayer Player(ulong client) =>
        MySession.Static.Players.GetPlayerById(new MyPlayer.PlayerId(client, 0));

    private static MyCubeGrid Grid(long id) =>
        MyEntities.GetEntityById(id) as MyCubeGrid
        ?? throw new InvalidOperationException("No grid " + id + " on this node");

    private static object Request(ulong client, long gridId, string op, long contract)
    {
        MyCubeGrid grid = Grid(gridId);
        MyCharacter body =
            Player(client)?.Character
            ?? throw new InvalidOperationException("Client " + client + " has no body here");
        long identity = body.GetPlayerIdentityId();
        MyContractBlock own = Named<MyContractBlock>(grid, "own contracts"),
            posters = Named<MyContractBlock>(grid, "poster's contracts");
        MyStoreBlock store = Named<MyStoreBlock>(grid, "own store"),
            shop = Named<MyStoreBlock>(grid, "poster's store");
        long Item(StoreItemTypes type) =>
            shop.PlayerItems.First(item => item.StoreItemType == type).Id;
        if (op == "mod-post") // no player's request
            return new
            {
                op,
                MyAPIGateway
                    .ContractSystem.AddContract(
                        new Sandbox.ModAPI.Contracts.MyContractAcquisition(
                            own.EntityId,
                            Reward,
                            0,
                            3600,
                            own.EntityId,
                            Plate,
                            3
                        )
                    )
                    .Success,
            };
        using (MyEventContext.Set(new EndpointId(client), null, isInvokedLocally: false))
            switch (op)
            {
                case "give":
                    body.GetInventory()
                        .AddItems(30, MyObjectBuilderSerializerKeen.CreateNewObject(Plate));
                    body.GetInventory()
                        .AddItems(10, MyObjectBuilderSerializerKeen.CreateNewObject(Part));
                    break;
                case "deliver":
                    own.CreateCustomContractDeliver(
                        new MyContractBlock.MyContractCreationDataWrapper_Deliver
                        {
                            RewardMoney = Reward,
                            DurationInMin = 60,
                            TargetBlockId = own.EntityId,
                        }
                    );
                    break;
                case "obtain":
                    own.CreateCustomContractObtainAndDeliver(
                        new MyContractBlock.MyContractCreationDataWrapper_ObtainAndDeliver
                        {
                            RewardMoney = Reward,
                            DurationInMin = 60,
                            TargetBlockId = own.EntityId,
                            ItemTypeId = Plate,
                            ItemAmount = 3,
                        }
                    );
                    break;
                case "repair":
                    own.CreateCustomContractRepair(
                        new MyContractBlock.MyContractCreationDataWrapper_Repair
                        {
                            RewardMoney = Reward,
                            DurationInMin = 60,
                            TargetGridId = gridId,
                        }
                    );
                    break;
                case "find":
                    own.CreateCustomContractFind(
                        new MyContractBlock.MyContractCreationDataWrapper_Find
                        {
                            RewardMoney = Reward,
                            DurationInMin = 60,
                            TargetGridId = gridId,
                            SearchRadius = 1000,
                        }
                    );
                    break;
                case "finish":
                    posters.FinishContract(identity, contract, body.EntityId);
                    break;
                case "offer":
                    store.CreateNewOffer(Plate, 10, OfferPrice, null);
                    break;
                case "order":
                    store.CreateNewOrder(Plate, 10, Price);
                    break;
                case "sell":
                    shop.SellItem(Item(StoreItemTypes.Order), 5, body.EntityId, 0);
                    break;
                case "buy":
                    shop.BuyItem(Item(StoreItemTypes.Offer), 5, body.EntityId, 0);
                    break;
                case "cash":
                    store.ChangeBalance(-500, Named<MyCargoContainer>(grid, "own cargo").EntityId);
                    break;
                case "place":
                    grid.BuildBlocksRequest(
                        new MyCubeGrid.MyBlockVisuals(0, MyStringHash.NullOrEmpty),
                        new HashSet<MyCubeGrid.MyBlockLocation> { At(3, identity) },
                        body.EntityId,
                        false,
                        identity
                    );
                    break;
                case "project":
                    MyCubeGrid.MyBlockLocation at = At(1, identity);
                    grid.BuildBlockRequestInternal(
                        new MyCubeGrid.MyBlockVisuals(0, MyStringHash.NullOrEmpty),
                        at,
                        MyCubeGrid.CreateBlockObjectBuilder(
                            MyDefinitionManager.Static.GetCubeBlockDefinition(Armor),
                            at.Min,
                            MyBlockOrientation.Identity,
                            at.EntityId,
                            identity,
                            true
                        ),
                        body.EntityId,
                        false,
                        identity,
                        client,
                        isProjection: true
                    );
                    break;
                case "zone":
                    Zone(grid).OnSafezoneCreateRemove(true);
                    break;
                default:
                    throw new ArgumentException("Unknown op " + op);
            }
        return new { op };
    }

    // A free cell above the row.
    private static MyCubeGrid.MyBlockLocation At(int x, long owner)
    {
        var cell = new Vector3I(x, 2, 0);
        return new MyCubeGrid.MyBlockLocation(
            Armor,
            cell,
            cell,
            cell,
            Quaternion.Identity,
            MyEntityIdentifier.AllocateId(),
            owner
        );
    }

    private static MySafeZoneComponent Zone(MyCubeGrid grid) =>
        grid.GetFatBlocks<MySafeZoneBlock>().First().Components.Get<MySafeZoneComponent>();

    private static Dictionary<string, double> Items(MyEntity entity) =>
        entity
            .GetInventory()
            .GetItems()
            .GroupBy(item => item.Content.SubtypeName)
            .ToDictionary(group => group.Key, group => group.Sum(item => (double)item.Amount));

    private static object State(long gridId, ulong client)
    {
        MyCharacter body = Player(client)?.Character;
        if (MyEntities.GetEntityById(gridId) is not MyCubeGrid grid)
            return new { present = false, body = body == null ? null : Items(body) };
        var system = MySession.Static.GetComponent<MySessionComponentContractSystem>();
        int Offers(string name) =>
            system
                .GetAvailableContractsForBlock(Named<MyContractBlock>(grid, name).EntityId)
                .Count();
        MySlimBlock Cell(int x) => grid.GetCubeBlock(new Vector3I(x, 1, 0));
        return new
        {
            present = true,
            copy = UnitHolders.IsCopy(grid),
            body = body == null ? null : Items(body),
            contracts = Offers("own contracts"),
            postersContracts = Offers("poster's contracts"),
            listings = Named<MyStoreBlock>(grid, "own store").PlayerItems.Count,
            shop = Items(Named<MyStoreBlock>(grid, "poster's store")),
            postersGoods = grid.GetFatBlocks<MyCargoContainer>()
                .Where(cargo => cargo.CustomName.ToString() == "poster's cargo")
                .Sum(cargo => (double)cargo.GetInventory().GetItemAmount(Plate)),
            cargo = Items(Named<MyCargoContainer>(grid, "own cargo")),
            chips = Items(grid.GetFatBlocks<MySafeZoneBlock>().First()),
            zone = Zone(grid).SafeZoneEntityId != 0,
            blocks = grid.BlocksCount,
            grind = Math.Round(Cell(3)?.Integrity ?? 0),
            weld = Math.Round(Cell(4)?.Integrity ?? 0),
        };
    }

    private static double[] Triple(Vector3D v) => new[] { v.X, v.Y, v.Z };
}
