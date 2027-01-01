using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Common.ObjectBuilders;
using VRage.Game;
using VRage.Game.ObjectBuilders.Components;
using VRage.Game.ObjectBuilders.ComponentSystem;
using VRage.ObjectBuilders;

namespace ClusterPlugin;

internal static partial class GhostGrids
{
    /// <summary>
    /// SE-2955, node self-test "ghost-seats": a unit's ghost is built with the source's ids from a builder whose
    /// cockpit names its pilot twice, in <c>Pilot</c> and as a child of the hierarchy component. The prepared builder
    /// carries neither, so the build makes no copy of the pilot's body with the real body's id.
    /// </summary>
    internal static void EmptySeatsRules()
    {
        const long pilot = 72_057_594_071_482_386;
        MyObjectBuilder_CubeGrid builder = new MyObjectBuilder_CubeGrid
        {
            EntityId = 128_014_564_749_527_614,
            CubeBlocks = new List<MyObjectBuilder_CubeBlock>
            {
                new MyObjectBuilder_CubeBlock { EntityId = 128_014_564_749_527_616 },
                new MyObjectBuilder_Cockpit
                {
                    EntityId = 128_014_564_749_527_615,
                    Pilot = new MyObjectBuilder_Character { EntityId = pilot },
                    ComponentContainer = new MyObjectBuilder_ComponentContainer
                    {
                        Components = new List<MyObjectBuilder_ComponentContainer.ComponentData>
                        {
                            new MyObjectBuilder_ComponentContainer.ComponentData
                            {
                                TypeId = "MyHierarchyComponentBase",
                                Component = new MyObjectBuilder_HierarchyComponentBase
                                {
                                    Children = new List<MyObjectBuilder_EntityBase>
                                    {
                                        new MyObjectBuilder_Character { EntityId = pilot },
                                    },
                                },
                            },
                        },
                    },
                },
            },
        };
        // SE-2848: a held grid is made from a copy, and the unit's start still seats the pilot from the original.
        MyObjectBuilder_Cockpit original = builder
            .CubeBlocks.OfType<MyObjectBuilder_Cockpit>()
            .Single();
        AsHeld(builder);
        if (
            original.Pilot == null
            || original
                .ComponentContainer.Components.Select(data => data.Component)
                .OfType<MyObjectBuilder_HierarchyComponentBase>()
                .Single()
                .Children.Count != 1
        )
            throw new InvalidOperationException(
                "ghost-seats: making a held grid took the pilot from the unit's state"
            );
        Prepare(builder, keepIds: true);
        MyObjectBuilder_Cockpit seat = builder
            .CubeBlocks.OfType<MyObjectBuilder_Cockpit>()
            .Single();
        if (seat.Pilot != null)
            throw new InvalidOperationException("ghost-seats: the ghost's cockpit keeps its Pilot");
        int children = seat
            .ComponentContainer.Components.Select(data => data.Component)
            .OfType<MyObjectBuilder_HierarchyComponentBase>()
            .Sum(hierarchy => hierarchy.Children.Count(child => child.EntityId == pilot));
        if (children != 0)
            throw new InvalidOperationException(
                "ghost-seats: the ghost's cockpit keeps its pilot as a hierarchy child, the build makes a body with id "
                    + pilot
            );
        if (builder.EntityId != 128_014_564_749_527_614 || builder.CubeBlocks.Count != 2)
            throw new InvalidOperationException("ghost-seats: the shadow's ids or blocks changed");
    }
}
