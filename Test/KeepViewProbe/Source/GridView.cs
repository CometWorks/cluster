using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using SpaceEngineers.Game.Entities.Blocks;
using VRage.Game;
using VRage.Game.ObjectBuilders.ComponentSystem;
using VRage.ObjectBuilders.Private;
using VRage.Sync;
using VRageMath;

namespace KeepViewProbe;

/// <summary>
/// What a player sees of a grid, one value per key "x,y,z type field". Compiled into the client's probe and into the test
/// plugin of the nodes, so both sides answer alike (changes_view_scenario.py).
/// </summary>
public static class GridView
{
    /// <summary>Game thread: PATH.view.json with the view of each grid that is there, by id, and PATH.ID.xml with its
    /// builder.</summary>
    public static void Write(long[] ids, string path)
    {
        var views = new Dictionary<string, Dictionary<string, string>>();
        foreach (long id in ids)
        {
            if (
                !MyEntities.TryGetEntityById(id, out MyCubeGrid grid)
                || grid is not { MarkedForClose: false, InScene: true }
            )
                continue;
            views[id.ToString()] = Of(grid);
            using FileStream file = File.Create($"{path}.{id}.xml");
            MyObjectBuilderSerializerKeen.SerializeXML(file, Builder(grid));
        }
        File.WriteAllText(path + ".view.tmp", JsonSerializer.Serialize(views));
        File.Move(path + ".view.tmp", path + ".view.json", overwrite: true);
    }

    /// <summary>The grid's builder with its blocks in the order of their places.</summary>
    public static MyObjectBuilder_CubeGrid Builder(MyCubeGrid grid)
    {
        var builder = (MyObjectBuilder_CubeGrid)grid.GetObjectBuilder();
        builder.CubeBlocks.Sort(
            (a, b) => (a.Min.X, a.Min.Y, a.Min.Z).CompareTo((b.Min.X, b.Min.Y, b.Min.Z))
        );
        // An unfinished armor block has a model of its own, and each side draws the id of that itself.
        foreach (MyObjectBuilder_CubeBlock block in builder.CubeBlocks)
            if (block.GetType() == typeof(MyObjectBuilder_CubeBlock))
            {
                block.EntityId = 0;
                block.Name = null;
            }
            // Custom data that was sent empty leaves an entry without a value.
            else
                block.ComponentContainer?.Components?.RemoveAll(one =>
                    one.Component is MyObjectBuilder_ModStorageComponent { Storage: { } kept }
                    && kept.Dictionary.Values.All(string.IsNullOrEmpty)
                );
        return builder;
    }

    /// <summary>Game thread.</summary>
    public static Dictionary<string, string> Of(MyCubeGrid grid)
    {
        var view = new Dictionary<string, string>
        {
            ["grid name"] = grid.DisplayName,
            ["grid static"] = grid.IsStatic.ToString(),
            ["grid dampeners"] = grid.DampenersEnabled.ToString(),
            ["grid speed"] = N(grid.Physics?.LinearVelocity.Length() ?? 0),
            ["grid x"] = N(grid.PositionComp.GetPosition().X),
            ["grid y"] = N(grid.PositionComp.GetPosition().Y),
            ["grid z"] = N(grid.PositionComp.GetPosition().Z),
            ["grid blocks"] = grid.BlocksCount.ToString(),
        };
        foreach (MyObjectBuilder_BlockGroup group in Builder(grid).BlockGroups)
            view["group " + group.Name] = string.Join(
                " ",
                group.Blocks.Select(At).OrderBy(at => at)
            );
        foreach (MySlimBlock block in grid.CubeBlocks)
        {
            string key =
                At(block.Position)
                + " "
                + (block.FatBlock?.GetType().Name ?? block.BlockDefinition.Id.SubtypeName)
                + " ";
            view[key + "whole"] = N(block.Integrity / block.MaxIntegrity);
            view[key + "built"] = N(block.BuildLevelRatio);
            view[key + "color"] = block.ColorMaskHSV.PackHSVToUint().ToString("x");
            if (block.FatBlock is { } fat)
                Fat(view, key, fat);
        }
        return view;
    }

    internal static string Items(MyInventory inventory, bool ids = false) =>
        string.Join(
            " ",
            inventory
                .GetItems()
                .Select(item =>
                    (ids ? item.ItemId + "/" : "")
                    + item.Content.SubtypeName
                    + ":"
                    + N((double)item.Amount)
                )
        );

    private static void Fat(Dictionary<string, string> view, string key, MyCubeBlock block)
    {
        view[key + "owner"] = block.OwnerId.ToString();
        view[key + "share"] = (block.IDModule?.ShareMode).ToString();
        view[key + "functional"] = block.IsFunctional.ToString();
        view[key + "working"] = block.IsWorking.ToString();
        if (block.HasInventory)
        {
            view[key + "mass"] = N((double)block.GetInventory(0).CurrentMass);
            for (int i = 0; i < block.InventoryCount; i++)
                view[key + "items" + i] = Items(block.GetInventory(i));
        }
        // Whatever the game syncs of it, by the property's place.
        if (block is MySyncedBlock { SyncType: { } synced })
            foreach (SyncBase value in synced.Properties)
                view[key + "sync " + value.DebugName] = Text(
                    value.GetType().GetProperty("Value").GetValue(value)
                );
        if (block is MyTerminalBlock terminal)
        {
            view[key + "name"] = terminal.CustomName.ToString();
            view[key + "data"] = terminal.CustomData;
        }
        if (block is MyFunctionalBlock functional)
            view[key + "on"] = functional.Enabled.ToString();
        switch (block)
        {
            case MyCockpit seat:
                view[key + "pilot"] = (seat.Pilot?.EntityId ?? 0).ToString();
                view[key + "pilot name"] = seat.Pilot?.DisplayName ?? "";
                view[key + "pilot sits"] = Sits(seat).ToString();
                break;
            case MyTextPanel panel:
                var surface = (Sandbox.ModAPI.Ingame.IMyTextSurface)panel;
                view[key + "text"] = surface.GetText();
                view[key + "font"] = N(surface.FontSize);
                break;
            // A refinery's follows from its ore, which a client gets once it opens the inventory.
            case MyAssembler assembler:
                view[key + "queue"] = string.Join(
                    " ",
                    assembler.Queue.Select(item =>
                        item.Blueprint.Id.SubtypeName + ":" + N((double)item.Amount)
                    )
                );
                break;
            case MyLightingBlock light:
                view[key + "light"] = light.Color.PackedValue.ToString("x");
                view[key + "radius"] = N(light.Radius);
                view[key + "falloff"] = N(light.Falloff);
                break;
            case MyDoorBase door:
                view[key + "open"] = door.Open.ToString();
                view[key + "ratio"] = N(((Sandbox.ModAPI.Ingame.IMyDoor)door).OpenRatio);
                break;
            case MyLandingGear gear:
                view[key + "lock"] = gear.LockMode.ToString();
                view[key + "locked to"] = (gear.GetAttachedEntity()?.EntityId ?? 0).ToString();
                break;
            case MyShipConnector connector:
                view[key + "status"] = (
                    (Sandbox.ModAPI.Ingame.IMyShipConnector)connector
                ).Status.ToString();
                view[key + "other"] = (
                    connector.Connected ? connector.Other?.EntityId ?? 0 : 0
                ).ToString();
                break;
            case MyMechanicalConnectionBlockBase mechanical:
                MyAttachableTopBlockBase top = mechanical.TopBlock;
                view[key + "top"] = (top?.EntityId ?? 0).ToString();
                view[key + "top grid"] = (mechanical.TopGrid?.EntityId ?? 0).ToString();
                if (top != null)
                {
                    MatrixD from = mechanical.WorldMatrix,
                        to = top.WorldMatrix;
                    Vector3D way = to.Translation - from.Translation;
                    double along = Vector3D.Dot(way, from.Up);
                    view[key + "extended"] = N(along);
                    view[key + "top off"] = N((way - from.Up * along).Length());
                    view[key + "angle"] = N(
                        MathHelper.ToDegrees(
                            Math.Atan2(
                                Vector3D.Dot(to.Forward, from.Left),
                                Vector3D.Dot(to.Forward, from.Forward)
                            )
                        )
                    );
                }
                if (mechanical is MyPistonBase piston)
                    view[key + "speed"] = N(piston.Velocity);
                if (mechanical is MyMotorStator rotor)
                    view[key + "speed"] = N(rotor.TargetVelocityRPM);
                break;
            case MyGyro gyro:
                view[key + "power"] = N(gyro.GyroPower);
                view[key + "override"] = gyro.GyroOverride.ToString();
                break;
            case MyThrust thrust:
                view[key + "override"] = N(thrust.ThrustOverride / 1000);
                break;
            case MyBatteryBlock battery:
                view[key + "mode"] = (
                    (Sandbox.ModAPI.Ingame.IMyBatteryBlock)battery
                ).ChargeMode.ToString();
                view[key + "charge"] = N(battery.CurrentStoredPower / battery.MaxStoredPower);
                break;
            case MyGasTank tank:
                view[key + "filled"] = N(tank.FilledRatio);
                break;
            case MySoundBlock sound:
                view[key + "sound"] =
                    ((SpaceEngineers.Game.ModAPI.Ingame.IMySoundBlock)sound).SelectedSound ?? "";
                view[key + "volume"] = N(sound.Volume);
                break;
        }
    }

    /// <summary>The pilot hangs on its seat: a body that follows only its own updates lags behind the ship.</summary>
    private static bool Sits(MyCockpit seat) =>
        seat.Pilot is { MarkedForClose: false } pilot
        && pilot.Parent == seat
        && pilot.InScene
        && Vector3D.Distance(pilot.WorldMatrix.Translation, seat.WorldMatrix.Translation) < 2.5;

    private static string Text(object value) =>
        value is float or double
            ? N(Convert.ToDouble(value))
            : Convert.ToString(value, CultureInfo.InvariantCulture);

    private static string At(Vector3I at) => $"{at.X},{at.Y},{at.Z}";

    internal static string N(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
