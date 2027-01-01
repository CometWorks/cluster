using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Sandbox.Engine.Multiplayer;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Character.Components;
using Sandbox.Game.Replication;
using Sandbox.Game.Replication.StateGroups;
using Sandbox.Game.World;
using VRage;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Network;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2052 bench routes: any entity's first inventory (a block, or with entity=0 the character of client=), by item
/// id. Add or remove a stack on this node and read the items with their ids, the inventory's next item id and this
/// node's record of what the client holds of it (ClientItems).
/// </summary>
internal static class InventoryDupeRoutes
{
    public static void Register()
    {
        // POST /inv-dupe-test-add?entity=&client=&type=Ore&subtype=Iron&amount=10
        TestRoutes.Add(
            "POST",
            "/inv-dupe-test-add",
            context =>
            {
                long entity = TestRoutes.Long(context, "entity");
                ulong client = Client(context);
                string type = TestRoutes.Query(context, "type", "Ore");
                string subtype = TestRoutes.Query(context, "subtype", "Iron");
                double amount = double.Parse(
                    TestRoutes.Query(context, "amount", "1"),
                    CultureInfo.InvariantCulture
                );
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyInventory inventory = Inventory(entity, client);
                        var content = (MyObjectBuilder_PhysicalObject)
                            MyObjectBuilderSerializerKeen.CreateNewObject(
                                MyDefinitionId.Parse("MyObjectBuilder_" + type + "/" + subtype)
                            );
                        bool added = inventory.AddItems((MyFixedPoint)amount, content);
                        return State(entity, client, added);
                    })
                );
            }
        );
        // POST /inv-dupe-test-remove?entity=&client=&itemId= - the whole stack.
        TestRoutes.Add(
            "POST",
            "/inv-dupe-test-remove",
            context =>
            {
                long entity = TestRoutes.Long(context, "entity");
                ulong client = Client(context);
                uint itemId = uint.Parse(
                    TestRoutes.Query(context, "itemId"),
                    CultureInfo.InvariantCulture
                );
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyInventory inventory = Inventory(entity, client);
                        MyPhysicalInventoryItem item =
                            inventory.GetItemByID(itemId)
                            ?? throw new KeyNotFoundException("No item " + itemId);
                        inventory.RemoveItems(itemId, item.Amount);
                        return State(entity, client, true);
                    })
                );
            }
        );
        // POST /inv-dupe-test-close?entity= - a plain Close of the entity, as the Hangar's store does to a grid.
        TestRoutes.Add(
            "POST",
            "/inv-dupe-test-close",
            context =>
            {
                long entity = TestRoutes.Long(context, "entity");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyEntity found = Entity(entity, 0);
                        found.Close();
                        return (object)new { entity, closed = true };
                    })
                );
            }
        );
        // POST /inv-dupe-test-forget?entity=&client= - this node drops the entity's inventory from the client's view
        // without telling the client, as an adopt does with an entry it cannot resolve; the child repair adds it back.
        TestRoutes.Add(
            "POST",
            "/inv-dupe-test-forget",
            context =>
            {
                long entity = TestRoutes.Long(context, "entity");
                ulong clientId = Client(context);
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyInventory inventory = Inventory(entity, clientId);
                        var server = (MyReplicationServer)MyMultiplayer.Static.ReplicationLayer;
                        MyClient client = server.m_clientStates.Values.First(c =>
                            c.State.EndpointId.Id.Value == clientId
                        );
                        var replicable = (MyInventoryReplicable)
                            MyExternalReplicable.FindByObject(inventory);
                        bool held = client.Replicables.ContainsKey(replicable);
                        server.RemoveForClient(replicable, client, false);
                        return (object)
                            new
                            {
                                entity,
                                held,
                                holds = client.Replicables.ContainsKey(replicable),
                            };
                    })
                );
            }
        );
        // POST /inv-dupe-test-move?entity=&client=&to=&subtype= - moves the first stack of the subtype as a player's
        // drag does. entity and to: a grid stands for its first block with an inventory, 0 for the client's body.
        TestRoutes.Add(
            "POST",
            "/inv-dupe-test-move",
            context =>
            {
                long entity = long.Parse(TestRoutes.Query(context, "entity", "0"));
                long to = TestRoutes.Long(context, "to");
                ulong client = Client(context);
                string subtype = TestRoutes.Query(context, "subtype");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyInventory from = Inventory(entity, client);
                        MyPhysicalInventoryItem item = from.GetItems()
                            .First(x => x.Content.SubtypeName == subtype);
                        MyInventory.TransferByUser(from, Inventory(to, client), item.ItemId);
                        return new
                        {
                            from = State(entity, client, null),
                            to = State(to, client, null),
                        };
                    })
                );
            }
        );
        // /body-test?client=[&entity=][&health=][&hydrogen=][&helmet=true][&kill=true][&remove=true] - the body's suit on this node, changed first
        // when a value is given. remove: taken out of its seat and closed, as a plugin does (SE-3100).
        foreach (string method in new[] { "GET", "POST" })
            TestRoutes.Add(
                method,
                "/body-test",
                context =>
                {
                    long entity = long.Parse(TestRoutes.Query(context, "entity", "0"));
                    ulong client = Client(context);
                    string health = TestRoutes.Query(context, "health", "");
                    string hydrogen = TestRoutes.Query(context, "hydrogen", "");
                    string helmet = TestRoutes.Query(context, "helmet", "");
                    TestRoutes.Json(
                        context,
                        200,
                        TestRoutes.OnGameThread(() =>
                        {
                            var body = (MyCharacter)Entity(entity, client);
                            MyDefinitionId gas = MyCharacterOxygenComponent.HydrogenId;
                            if (health.Length > 0)
                                body.StatComp.Health.Value = float.Parse(
                                    health,
                                    CultureInfo.InvariantCulture
                                );
                            if (hydrogen.Length > 0)
                                body.OxygenComponent.UpdateStoredGasLevel(
                                    ref gas,
                                    float.Parse(hydrogen, CultureInfo.InvariantCulture)
                                );
                            if (
                                helmet.Length > 0
                                && bool.Parse(helmet) != body.OxygenComponent.HelmetEnabled
                            )
                                body.OxygenComponent.SwitchHelmet();
                            if (TestRoutes.Query(context, "kill", "") == "true")
                                body.DoDamage(1000f, MyDamageType.Suicide, true, body.EntityId);
                            if (TestRoutes.Query(context, "remove", "") == "true")
                            {
                                (body.Parent as MyCockpit)?.RemovePilot();
                                body.Close();
                            }
                            return new
                            {
                                entity = body.EntityId,
                                dead = body.IsDead,
                                health = body.StatComp.Health.Value,
                                hydrogen = body.OxygenComponent.GetGasFillLevel(gas),
                                helmet = body.OxygenComponent.HelmetEnabled,
                            };
                        })
                    );
                }
            );
        // GET /inv-dupe-test-state?entity=&client=
        TestRoutes.Add(
            "GET",
            "/inv-dupe-test-state",
            context =>
            {
                // grid=&cell=x,y,z names a block by its grid and a cell it covers (Remote's block_list has no
                // entity ids): P1-HND-04 reads both counters inventories on both nodes when the client's amounts
                // are wrong.
                string grid = TestRoutes.Query(context, "grid", "");
                string cell = TestRoutes.Query(context, "cell", "");
                long entity = grid.Length == 0 ? TestRoutes.Long(context, "entity") : 0;
                ulong client = Client(context);
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        State(
                            grid.Length == 0 ? entity : BlockAt(long.Parse(grid), cell),
                            client,
                            null
                        )
                    )
                );
            }
        );
        // GET /client-packet-ids?client= - SE-2228: this node's state-sync and streaming packet ids for the client,
        // and whether its view is suspended for a handover. A source must not move them once it exported them.
        TestRoutes.Add(
            "GET",
            "/client-packet-ids",
            context =>
            {
                ulong client = Client(context);
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyReplicationServer server =
                            MyMultiplayer.Static?.ReplicationLayer as MyReplicationServer;
                        MyClient state = server?.m_clientStates.Values.FirstOrDefault(c =>
                            c.State.EndpointId.Id.Value == client
                        );
                        return state == null
                            ? (object)new { connected = false }
                            : new
                            {
                                connected = true,
                                stateSync = state.m_stateSyncPacketId,
                                streaming = state.m_streamingPacketId,
                                lastAck = state.m_lastReceivedAckId,
                                suspended = IsSuspended(server, state.State.EndpointId),
                            };
                    })
                );
            }
        );
    }

    // Looked up by name so the route also runs against a package from before SE-2228 (null there).
    private static bool? IsSuspended(MyReplicationServer server, Endpoint endpoint) =>
        AppDomain
            .CurrentDomain.GetAssemblies()
            .Select(assembly => assembly.GetType("ClusterPlugin.ReplicationClientViewPatch"))
            .FirstOrDefault(type => type != null)
            ?.GetMethod("IsSuspended")
            ?.Invoke(null, new object[] { server, endpoint }) as bool?;

    private static ulong Client(System.Net.HttpListenerContext context) =>
        ulong.Parse(TestRoutes.Query(context, "client", "0"), CultureInfo.InvariantCulture);

    private static long BlockAt(long gridId, string cell)
    {
        int[] at = cell.Split(',').Select(int.Parse).ToArray();
        MyCubeGrid grid =
            MyEntities.GetEntityById(gridId) as MyCubeGrid
            ?? throw new KeyNotFoundException("No grid " + gridId + " on this node");
        return grid.GetCubeBlock(new VRageMath.Vector3I(at[0], at[1], at[2]))?.FatBlock?.EntityId
            ?? throw new KeyNotFoundException("No block at " + cell + " on grid " + gridId);
    }

    private static MyEntity Entity(long entityId, ulong client)
    {
        if (entityId != 0)
            return
                MyEntities.TryGetEntityById(entityId, out MyEntity found) && !found.MarkedForClose
                ? found is MyCubeGrid grid
                    ? grid.GetFatBlocks().First(block => block.HasInventory)
                    : found
                : throw new KeyNotFoundException("No entity " + entityId + " on this node");
        long identity = MySession.Static.Players.TryGetIdentityId(client);
        return MyEntities
                .GetEntities()
                .OfType<MyCharacter>()
                .FirstOrDefault(character =>
                    !character.MarkedForClose
                    && !character.IsDead
                    && character.GetPlayerIdentityId() == identity
                )
            ?? throw new KeyNotFoundException("No character of " + client + " on this node");
    }

    private static MyInventory Inventory(long entityId, ulong client) =>
        Entity(entityId, client).GetInventory(0)
        ?? throw new ArgumentException("No inventory on " + entityId);

    private static object State(long entityId, ulong clientId, bool? done)
    {
        MyEntity entity = Entity(entityId, clientId);
        MyInventory inventory = entity.GetInventory(0);
        MyClient client = null;
        if (MyMultiplayer.Static?.ReplicationLayer is MyReplicationServer server)
            client = server.m_clientStates.Values.FirstOrDefault(c =>
                c.State.EndpointId.Id.Value == clientId
            );
        MyEntityInventoryStateGroup.InventoryClientData data = null;
        bool? held = null;
        if (MyExternalReplicable.FindByObject(inventory) is MyInventoryReplicable replicable)
        {
            if (client != null)
            {
                held = client.Replicables.ContainsKey(replicable);
                replicable.m_stateGroup?.m_clientInventoryUpdate?.TryGetValue(
                    client.State.EndpointId,
                    out data
                );
            }
        }
        return new
        {
            entity = entity.EntityId,
            done,
            nextItemId = inventory.m_nextItemID,
            items = inventory
                .GetItems()
                .Select(item => new
                {
                    itemId = item.ItemId,
                    type = item.Content.TypeId.ToString(),
                    subtype = item.Content.SubtypeName,
                    amount = (double)item.Amount,
                })
                .ToArray(),
            clientHolds = held,
            clientData = data == null
                ? null
                : new
                {
                    dirty = data.Dirty,
                    messageId = data.CurrentMessageId,
                    failed = data.FailedIncompletePackets.Count,
                    unacked = data.SendPackets.Count,
                    items = data
                        .ClientItems.Select(item => new
                        {
                            itemId = item.Item.ItemId,
                            subtype = item.Item.Content.SubtypeName,
                            amount = (double)item.Amount,
                        })
                        .ToArray(),
                },
        };
    }
}
