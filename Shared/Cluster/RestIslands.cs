using System.Collections.Generic;
using VRageMath;

namespace ClusterPlugin;

/// <summary>
/// SE-3029: which bodies a moving one may be connected with. Putting a body to sleep puts all that is connected to it to
/// sleep, and a ship among it that just arrived at speed stood still. A Havok island also holds bodies that have nothing
/// to do with each other, so the boxes decide: bodies whose boxes come near each other count as touching, and so on from one to the next. That takes too
/// many rather than too few; a resting body taken by mistake goes to sleep by itself later.
///
/// No game types, so Test/GhostGrids checks it without the game.
/// </summary>
internal static class RestIslands
{
    /// <summary>Boxes this close may touch, meters: Havok bodies meet before their hulls do.</summary>
    internal const double TouchMeters = 0.5;

    /// <summary>For each body whether it moves or is in touch with one that does, over any number of others.
    /// <paramref name="boxes"/> of moving bodies include the way they came.</summary>
    internal static bool[] WithMoving(IReadOnlyList<BoundingBoxD> boxes, IReadOnlyList<bool> moving)
    {
        bool[] reached = new bool[boxes.Count];
        Queue<int> open = new Queue<int>();
        for (int i = 0; i < boxes.Count; i++)
            if (moving[i])
            {
                reached[i] = true;
                open.Enqueue(i);
            }
        while (open.Count > 0)
        {
            BoundingBoxD near = boxes[open.Dequeue()].GetInflated(TouchMeters);
            for (int i = 0; i < boxes.Count; i++)
                if (!reached[i] && near.Intersects(boxes[i]))
                {
                    reached[i] = true;
                    open.Enqueue(i);
                }
        }
        return reached;
    }
}
