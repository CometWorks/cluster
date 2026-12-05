using Sandbox.Common.ObjectBuilders;
using Sandbox.Game.Entities;
using Shared.Patches;
using VRageMath;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// SE-2248 (octahedron-test, 2026-12-04): the load half of the orbit waypoint residual. The gate rules for the AI block
    /// fields are SE-2291's (HandoverResidualsSe2291); this checks the vanilla load bug behind the lost world offset.
    /// </summary>
    private static void HandoverResidualsSe2248() => HandoverResidualsWaypointOffsetLoad();

    /// <summary>
    /// MyAutopilotWaypoint(builder) leaves RelatedEntityWorldOffsetOriginal at zero, which GetObjectBuilder writes and the
    /// circle orbit copies back into the offset. MyAutopilotWaypointPatch restores it. Offline the patch is not installed,
    /// so the vanilla loss is asserted first and the postfix is applied by hand; on a node the patched constructor must
    /// restore it alone.
    /// </summary>
    private static void HandoverResidualsWaypointOffsetLoad()
    {
        Vector3D offset = new Vector3D(-463.7395982752377, -824.3537373325659, 324.6328422310178);
        MyObjectBuilder_AutopilotWaypoint builder = new MyObjectBuilder_AutopilotWaypoint
        {
            RelatedEntityWorldOffset = offset,
        };
        MyAutopilotWaypoint waypoint = new MyAutopilotWaypoint(builder);
        // On a node Harmony has patched the constructor, so it must have restored the offset by itself.
        Assert(
            !ClusterRuntime.IsClustered || waypoint.RelatedEntityWorldOffsetOriginal == offset,
            "MyAutopilotWaypointPatch is not applied on this node"
        );
        if (waypoint.RelatedEntityWorldOffsetOriginal != offset)
        {
            Assert(
                waypoint.RelatedEntityWorldOffsetOriginal == Vector3D.Zero,
                "the unpatched constructor was expected to leave the original offset at zero"
            );
            MyAutopilotWaypointPatch.Postfix(waypoint, builder);
        }
        // GetObjectBuilder writes RelatedEntityWorldOffsetOriginal; it needs the object builder factory, which only a game
        // session has, so the field it reads is checked here.
        Assert(
            waypoint.RelatedEntityWorldOffsetOriginal == offset
                && waypoint.RelatedEntityWorldOffset == offset,
            "a loaded waypoint must keep the world offset it was loaded with, for its orbit and its next save"
        );
    }
}
