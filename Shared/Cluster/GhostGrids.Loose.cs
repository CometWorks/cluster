using System.Collections.Generic;
using System.IO;
using System.Linq;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.World;
using VRage.Game;
using VRage.Game.Entity;
using VRage.ObjectBuilders;
using VRage.ObjectBuilders.Private;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3072: the floating objects and bags near a unit go with it in a flip. They close at the source when the unit stops
/// and are built where it runs next: at the target from the end marker, here when the flip comes back, elsewhere from the
/// stop's save. So each is simulated by one node at a time. The clients that go along keep theirs (<see cref="KeptView"/>).
/// </summary>
internal static partial class GhostGrids
{
    /// <summary>A loose entity as it closed. Its builder may lack its motion.</summary>
    private sealed record LooseState(
        MyObjectBuilder_EntityBase Builder,
        Vector3 Linear,
        Vector3 Angular
    );

    /// <summary>What a target that builds the loose entities of an end marker adds to its ack.</summary>
    private const string TakesLooseField = "\"loose\":true";

    private static long m_looseSent;
    private static long m_looseArrived;

    /// <summary>A floating object, a player's bag or the loot bag of a destroyed container.</summary>
    internal static bool IsItemOrBag(MyEntity entity) =>
        entity is MyFloatingObject or MyInventoryBagEntity or MyCargoContainerInventoryBagEntity;

    internal static bool CarriesLoose => LifecycleOn && ClusterConfig.GetBool("flip.carryLoose");

    /// <summary>Game thread, at T: takes what goes along with the unit and closes it here. Before the grids close or turn
    /// into ghosts, after the bodies aboard are known (<see cref="CharacterUnits.AtStop"/>).</summary>
    private static LooseState[] TakeLoose(long unit, List<MyCubeGrid> grids)
    {
        List<MyEntity> loose = MyEntities
            .GetEntities()
            .Where(entity => IsItemOrBag(entity) && !entity.MarkedForClose && entity.Save)
            .ToList();
        if (loose.Count == 0)
            return [];
        double reach = ClusterConfig.GetInt("unit.looseMeters");
        List<BoundingBoxD> own = grids.Select(grid => grid.PositionComp.WorldAABB).ToList();
        List<BoundingBoxD> others = UnitService
            .Owned(includeParking: true)
            .Where(other => other.Unit != unit)
            .SelectMany(other => UnitGrids(other.Unit))
            .Select(grid => grid.PositionComp.WorldAABB)
            .ToList();
        List<(Vector3D At, bool Goes)> players = MySession
            .Static.Players.GetOnlinePlayers()
            .Where(player =>
                player.Character is { IsDead: false } body && !GhostCharacters.IsGhost(body)
            )
            .Select(player =>
                (
                    player.Character.PositionComp.GetPosition(),
                    CharacterUnits.GoesWith(player.Id.SteamId, unit)
                )
            )
            .ToList();
        List<MyEntity> leaving = new();
        List<LooseState> taken = new();
        foreach (MyEntity entity in loose)
        {
            Vector3D at = entity.PositionComp.GetPosition();
            double Nearest(bool goes) =>
                players
                    .Where(player => player.Goes == goes)
                    .Select(player => Vector3D.Distance(player.At, at))
                    .DefaultIfEmpty(double.PositiveInfinity)
                    .Min();
            double distance = own.Min(box => box.Distance(at));
            if (
                distance > reach
                || !UnitRegroupPlanner.GoesAlong(
                    distance,
                    others.Count == 0
                        ? double.PositiveInfinity
                        : others.Min(box => box.Distance(at)),
                    Nearest(goes: true),
                    Nearest(goes: false),
                    reach
                )
            )
                continue;
            try
            {
                if (entity.GetObjectBuilder() is not { } builder)
                    continue;
                taken.Add(
                    new LooseState(
                        builder,
                        entity.Physics?.LinearVelocity ?? Vector3.Zero,
                        entity.Physics?.AngularVelocity ?? Vector3.Zero
                    )
                );
                leaving.Add(entity);
            }
            catch (System.Exception exception)
            {
                Log(
                    "loose entity "
                        + entity.EntityId
                        + " stays behind, unit "
                        + unit
                        + " goes: "
                        + exception.Message
                );
            }
        }
        foreach (MyEntity entity in leaving)
        {
            KeptView.HoldWhole(entity, client => CharacterUnits.GoesWith(client, unit));
            Adopted.TryRemove(entity.EntityId, out _);
        }
        CloseNow(leaving);
        m_looseSent += taken.Count;
        return taken.ToArray();
    }

    /// <summary>Game thread: builds what came or comes back with a unit, in motion as it was.</summary>
    private static void BuildLoose(long unit, LooseState[] loose, long savedTicks)
    {
        if (loose is not { Length: > 0 })
            return;
        // One that is here already (it can't have been closed with the unit) keeps its own motion.
        List<LooseState> missing = loose
            .Where(state => !MyEntities.EntityExists(state.Builder.EntityId))
            .ToList();
        int built = BuildLoose(unit, missing.Select(state => state.Builder), savedTicks);
        foreach (LooseState state in missing)
            if (MyEntities.GetEntityById(state.Builder.EntityId)?.Physics is { } physics)
            {
                physics.LinearVelocity = state.Linear;
                physics.AngularVelocity = state.Angular;
            }
        m_looseArrived += built;
        Log(
            "unit " + unit + ": " + built + " of " + loose.Length + " loose entities built with it"
        );
    }

    private static MyObjectBuilder_EntityBase[] BuildersOf(LooseState[] loose) =>
        loose?.Select(state => state.Builder).ToArray();

    private static void WriteLoose(BinaryWriter writer, LooseState[] loose)
    {
        byte[] body = PartitionSaveFile.SerializeEntities(BuildersOf(loose));
        writer.Write(loose.Length);
        writer.Write(body.Length);
        writer.Write(body);
        foreach (LooseState state in loose)
        foreach (Vector3 motion in new[] { state.Linear, state.Angular })
        {
            writer.Write(motion.X);
            writer.Write(motion.Y);
            writer.Write(motion.Z);
        }
    }

    private static LooseState[] ReadLoose(BinaryReader reader)
    {
        int count = reader.ReadInt32();
        MyObjectBuilder_EntityBase[] builders = PartitionSaveFile.DeserializeEntities(
            reader.ReadBytes(reader.ReadInt32()),
            count
        );
        Vector3 Motion() => new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        return builders.Select(builder => new LooseState(builder, Motion(), Motion())).ToArray();
    }

    /// <summary>For the self-test: an end marker with one floating object, there and back.</summary>
    internal static bool LooseSurvivesTheWire()
    {
        var item = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_FloatingObject>();
        item.EntityId = 42;
        item.Item = new MyObjectBuilder_InventoryItem
        {
            Amount = 10,
            PhysicalContent = MyObjectBuilderSerializerKeen.CreateNewObject<MyObjectBuilder_Ore>(
                "Iron"
            ),
        };
        ShadowMessage read = ReadShadow(
            WriteShadow(
                1,
                2,
                3,
                4,
                0,
                new(),
                null,
                end: true,
                pluginStates: "{}",
                loose: [new LooseState(item, new Vector3(1, 2, 3), new Vector3(4, 5, 6))]
            )
        );
        return read.PluginStates == "{}"
            && read.Loose is [var back]
            && back.Linear == new Vector3(1, 2, 3)
            && back.Angular == new Vector3(4, 5, 6)
            && back.Builder is MyObjectBuilder_FloatingObject { EntityId: 42 } same
            && same.Item.Amount == 10;
    }
}
