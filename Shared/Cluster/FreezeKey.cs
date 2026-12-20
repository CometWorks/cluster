using Sandbox.Game.Entities;
using VRage.Game.Entity;

namespace ClusterPlugin;

// Staged import and recovery suspend ID allocation. Several subparts of one
// grid can then have ID zero. Only registered entities have a global freeze
// mark and can be found by ID at thaw. Retain the others just for this transfer.
internal readonly record struct FreezeKey
{
    internal readonly long Id;
    private readonly MyEntity child;

    internal FreezeKey(MyEntity entity)
    {
        Id = entity.EntityId;
        child = Id == 0 ? entity : null;
    }

    internal MyEntity Resolve()
    {
        if (Id != 0)
            return MyEntities.TryGetEntityById(Id, out MyEntity entity) ? entity : null;
        if (child == null || child.Closed || child.MarkedForClose)
            return null;
        var root = child.GetTopMostParent();
        return root.Closed || root.MarkedForClose ? null : child;
    }
}
