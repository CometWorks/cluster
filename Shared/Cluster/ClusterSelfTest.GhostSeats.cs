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
        ShadowPilotRules(pilot);
    }

    /// <summary>
    /// SE-3033: a shadow's seats are empty, so a pilot who breathes, looks around or sits down is no change to its
    /// entity (<see cref="IgnorePilots"/>). A change of the seat itself still is one.
    /// </summary>
    private static void ShadowPilotRules(long pilot)
    {
        static MyObjectBuilder_CubeGrid Ship(MyObjectBuilder_Character body, float built) =>
            new MyObjectBuilder_CubeGrid
            {
                CubeBlocks = new List<MyObjectBuilder_CubeBlock>
                {
                    new MyObjectBuilder_Cockpit
                    {
                        EntityId = 128_014_564_749_527_615,
                        Pilot = body,
                        PilotJetpackEnabled = body == null ? null : true,
                        IsInFirstPersonView = body != null,
                        BuildPercent = built,
                    },
                },
            };
        static int Changes(MyObjectBuilder_CubeGrid before, MyObjectBuilder_CubeGrid after)
        {
            IgnorePilots(before);
            IgnorePilots(after);
            return ImportRoundTrip.DiffPaths(before, after).Count;
        }
        MyObjectBuilder_Character Body(float energy) =>
            new MyObjectBuilder_Character
            {
                EntityId = pilot,
                Battery = new MyObjectBuilder_Battery { CurrentCapacity = energy },
            };
        if (Changes(Ship(Body(1), 1), Ship(Body(0.5f), 1)) != 0)
            throw new InvalidOperationException("ghost-seats: a pilot's state rebuilds the shadow");
        if (Changes(Ship(null, 1), Ship(Body(1), 1)) != 0)
            throw new InvalidOperationException("ghost-seats: sitting down rebuilds the shadow");
        if (Changes(Ship(Body(1), 1), Ship(Body(1), 0.5f)) == 0)
            throw new InvalidOperationException("ghost-seats: a change of the seat is not seen");
    }
}
