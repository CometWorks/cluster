using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Sandbox.Game.Entities;
using VRage.Game.Entity;
using VRageMath;

namespace KeepViewProbe;

/// <summary>
/// SE-3072: the safe zones, floating objects and bags the client has. object+ / object- (one entered or left the scene;
/// obj is the entity object) and object (what it is like and where, when that changed, at most once per 250 ms).
/// </summary>
internal static class LooseObjects
{
    private static readonly Dictionary<long, (MyEntity Entity, string State)> Known = new();
    private static long nextState;

    private static string KindOf(MyEntity entity) =>
        entity switch
        {
            MySafeZone => "zone",
            MyFloatingObject => "floating",
            MyInventoryBagEntity => "bag",
            MyCargoContainerInventoryBagEntity => "loot",
            _ => null,
        };

    public static void Sample(long now)
    {
        Dictionary<long, MyEntity> there = MyEntities
            .GetEntities()
            .Where(entity => entity.InScene && !entity.MarkedForClose && KindOf(entity) != null)
            .ToDictionary(entity => entity.EntityId);
        foreach (long id in Known.Keys.ToArray())
            if (!there.TryGetValue(id, out MyEntity entity) || entity != Known[id].Entity)
            {
                Write("object-", id, Known[id].Entity, "");
                Known.Remove(id);
            }
        bool states = now >= nextState;
        if (states)
            nextState = now + 250;
        foreach ((long id, MyEntity entity) in there)
        {
            bool isNew = !Known.TryGetValue(id, out var known);
            if (isNew)
                Write("object+", id, entity, "");
            else if (!states)
                continue;
            string state = StateOf(entity);
            if (isNew || state != known.State)
                Write("object", id, entity, state);
            Known[id] = (entity, state);
        }
    }

    private static void Write(string what, long id, MyEntity entity, string state) =>
        Plugin.Write(
            what,
            $",\"id\":{id},\"obj\":{RuntimeHelpers.GetHashCode(entity)},\"kind\":\"{KindOf(entity)}\"{state}"
        );

    private static string StateOf(MyEntity entity)
    {
        Vector3D at = entity.PositionComp.GetPosition();
        string state = System.FormattableString.Invariant(
            $",\"at\":[{at.X:0.0},{at.Y:0.0},{at.Z:0.0}]"
        );
        return entity switch
        {
            MySafeZone zone => state
                + System.FormattableString.Invariant(
                    $",\"enabled\":{(zone.Enabled ? "true" : "false")},\"radius\":{zone.Radius:0.0},\"actions\":\"{(int)zone.AllowedActions}\""
                ),
            MyFloatingObject item => state
                + System.FormattableString.Invariant(
                    $",\"amount\":{(double)item.Item.Amount:0.00}"
                ),
            _ => state,
        };
    }
}
