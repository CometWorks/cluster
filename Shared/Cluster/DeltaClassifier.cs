using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ClusterPlugin;

/// <summary>
/// Sorts the differing paths of one entity (ImportRoundTrip.DiffPaths) into the applier tiers of
/// HandoverDelta.md §3. The classification is shared by the offline harness (CodecTest
/// --delta-saves: how much of the measured drift each tier would absorb) and, later, by the source
/// that builds the patch and the target that applies it - one table, one truth.
///
/// Paths look like
///   MyObjectBuilder_Sector/SectorObjects/MyObjectBuilder_EntityBase#ID/CubeBlocks/
///     MyObjectBuilder_CubeBlock#ID/ComponentContainer/Components/MyObjectBuilder_ComponentContainer...
/// Entities and blocks are id-addressed; anonymous repeated siblings carry [index].
/// </summary>
internal static class DeltaClassifier
{
    internal enum Tier
    {
        Unchanged,
        Derived,
        Pose,
        Component,
        Scalar,
        Rebuild,
    }

    // Derived from the pose and re-computed by the engine on the target: a cockpit's cached
    // PilotRelativeWorld follows the ship; a connector's/landing gear's MasterToSlaveTransform is
    // re-derived from the two bodies. Nothing to apply; the round-trip gate already tolerates
    // them (epsilons) or the target re-emits the same values once the pose is applied.
    private static readonly Regex Derived = new Regex(
        Entity + Block + @"/(PilotRelativeWorld|MasterToSlaveTransform)(/|$)",
        RegexOptions.Compiled
    );

    // A character's feet offset is re-derived from the ground/animation each frame (no setter and
    // no handover-visible effect); a cockpit's embedded Pilot carries it too.
    private static readonly Regex DerivedEntity = new Regex(
        Entity + @"(" + Block + @"/Pilot)?/CharacterFeetOffset$",
        RegexOptions.Compiled
    );

    private const string Entity =
        @"^MyObjectBuilder_Sector/SectorObjects/MyObjectBuilder_EntityBase#-?\d+";
    private const string Block = @"/CubeBlocks/MyObjectBuilder_CubeBlock(#-?\d+|\[\d+\])?";

    // Tier A: the entity's own dynamic record. A block's or a pilot's pose is NOT the entity's.
    private static readonly Regex Pose = new Regex(
        Entity + @"/(PositionAndOrientation|LinearVelocity|AngularVelocity)(/|$)",
        RegexOptions.Compiled
    );

    // Tier B: anything inside a component's sub-document, on the entity or on one of its blocks.
    // The applier re-deserialises the whole component, so every leaf under it is covered; a
    // component that APPEARS or VANISHES shows up as a child-count diff on Components itself and
    // is not under a component - that stays tier R.
    private static readonly Regex Component = new Regex(
        Entity + @"(" + Block + @")?/ComponentContainer/Components/[^/]+\[?\d*\]?/.+",
        RegexOptions.Compiled
    );

    // Tier C: per-class scalar setters that exist server-side today. Keyed by the element name
    // relative to the entity or block; the class check happens in the applier (a FilledRatio on
    // a block that is not a MyGasTank falls through to rebuild at apply time, logged).
    private static readonly HashSet<string> BlockScalars = new HashSet<string>
    {
        "FilledRatio",
        "CurrentStoredPower",
        "CustomName",
        "ShowOnHUD",
        "ShowInTerminal",
        "ShowInToolbarConfig",
        "ShowInInventory",
        "Enabled",
        "Owner",
        "ShareMode",
        "TradingEnabled",
        "AutoUnlockTime",
        "IsLocked",
        "ConnectedEntityId",
        "TimeOfConnection",
        "SemiautoEnabled",
        "ProducerEnabled",
        "MaxStoredPower",
        "ChargeMode",
        "OnlyRecharge",
        "OnlyDischarge",
        "OnlyDischargeEnabled",
        "IsParkingEnabled",
        "IsPowerTransferOverrideEnabled",
        "PilotJetpackEnabled",
        "OxygenLevel",
        "IsMaster",
        // SE-2851: a programmable block's script state, which the shadow stream sees change on a grid that runs scripts.
        "Storage",
        "Program",
        "DefaultRunArgument",
        // SE-3050: a timer block that counts down, which the shadow stream sees change with every state.
        "CurrentTime",
        "IsCountingDown",
        // SE-3168: what the blocks of a ship in use change all the time.
        "Rotation",
        "Elevation",
        "CurrentAngle",
        "CurrentPosition",
        "CurrOpening",
        "Opening",
        "StoredPower",
        "CurrentProgress",
        "NextItemId",
        "IsApproaching",
        "IsConnecting",
        "MasterToSlaveGrid",
        "OccupiedAt",
        // SE-3168: what scripts and pilots switch in flight.
        "CueName",
        "IsPlaying",
        "IsLoopableSound",
        "Volume",
        "Range",
        "LoopPeriod",
        "IsJukeboxPlaying",
        "CurrentSound",
        "ThrustOverride",
        "GyroPower",
        "GyroOverride",
        "TargetVelocity",
        "ColorRed",
        "ColorGreen",
        "ColorBlue",
        "ColorAlpha",
        // SE-3074: a hydrogen engine's fuel. A reactor's follows its inventory and is not compared.
        "Capacity",
        // SE-3358: what kept a base from staying in place on every move.
        "BroadcastRadius",
        "IsStockpiling",
        "IsActive",
    };

    /// <summary>SE-3168: what is applied in place only with <c>flip.keepParts</c>. Without it the grid is built again, as
    /// before.</summary>
    private static readonly HashSet<string> WithParts = new HashSet<string>
    {
        "CueName",
        "IsPlaying",
        "IsLoopableSound",
        "Volume",
        "Range",
        "LoopPeriod",
        "IsJukeboxPlaying",
        "CurrentSound",
        "SelectedSounds",
        "ThrustOverride",
        "GyroPower",
        "GyroOverride",
        "TargetAngularVelocity",
        "TargetVelocity",
        "ColorRed",
        "ColorGreen",
        "ColorBlue",
        "ColorAlpha",
        "Capacity",
        "ChargeMode",
        "ProducerEnabled",
        "DampenersEnabled",
        "BroadcastRadius",
        "IsStockpiling",
        "IsActive",
    };

    internal static bool NeedsParts(string path) =>
        WithParts.Contains(Field(path)) && Classify(path) == Tier.Scalar;

    /// <summary>SE-3168: parts of a block's builder that are applied as a whole.</summary>
    private static readonly Regex BlockPart = new Regex(
        Entity
            + Block
            + @"/(GunBase|Queue|OtherQueue|MasterToSlaveGrid|TargetData|TargetAngularVelocity|SelectedSounds)(/|$)",
        RegexOptions.Compiled
    );
    private static readonly HashSet<string> EntityScalars = new HashSet<string>
    {
        "DisplayName",
        "Name",
    };
    private static readonly HashSet<string> CharacterScalars = new HashSet<string>
    {
        "EnvironmentOxygenLevel",
        "MovementState",
        "OxygenLevel",
        "HydrogenLevel",
        "Health",
        "JetpackEnabled",
        "DampenersEnabled",
        "LightEnabled",
    };
    private static readonly Regex BlockScalar = new Regex(
        Entity + Block + @"/([A-Za-z]+)$",
        RegexOptions.Compiled
    );
    private static readonly Regex EntityScalar = new Regex(
        Entity + @"/([A-Za-z]+)$",
        RegexOptions.Compiled
    );
    private static readonly Regex PilotScalar = new Regex(
        Entity + Block + @"/Pilot/([A-Za-z]+)$",
        RegexOptions.Compiled
    );

    internal static Tier Classify(string residual)
    {
        int split = residual.IndexOf(": ", StringComparison.Ordinal);
        string path = split < 0 ? residual : residual.Substring(0, split);
        if (Pose.IsMatch(path))
            return Tier.Pose;
        if (Derived.IsMatch(path))
            return Tier.Derived;
        if (Component.IsMatch(path))
            return Tier.Component;
        if (BlockPart.IsMatch(path))
            return Tier.Scalar;
        Match m = PilotScalar.Match(path);
        if (m.Success)
            return CharacterScalars.Contains(m.Groups[m.Groups.Count - 1].Value)
                ? Tier.Scalar
                : Tier.Rebuild;
        m = BlockScalar.Match(path);
        if (m.Success)
            return BlockScalars.Contains(m.Groups[m.Groups.Count - 1].Value)
                ? Tier.Scalar
                : Tier.Rebuild;
        m = EntityScalar.Match(path);
        if (m.Success)
            return
                CharacterScalars.Contains(m.Groups[1].Value)
                || EntityScalars.Contains(m.Groups[1].Value)
                ? Tier.Scalar
                : Tier.Rebuild;
        return Tier.Rebuild;
    }

    private const string Count = " child elements";

    /// <summary>
    /// SE-3168: the differing paths without the lines that only count. An element the game writes only when it isn't the
    /// default (a velocity, a name) comes or goes with the value: the gate then reports the element and, for its parent,
    /// the number of children, and that number alone made every moving ship a rebuild.
    /// </summary>
    internal static List<string> WithoutCounts(List<string> paths)
    {
        HashSet<string> named = new HashSet<string>();
        foreach (string path in paths)
            if (path.Contains(": present on the ") || path.Contains(": absent on the "))
                named.Add(
                    path.Substring(
                        0,
                        path.LastIndexOf('/', path.IndexOf(": ", StringComparison.Ordinal))
                    )
                );
        return paths
            .Where(path =>
                !path.EndsWith(Count, StringComparison.Ordinal)
                || !named.Contains(path.Substring(0, path.IndexOf(": ", StringComparison.Ordinal)))
            )
            .ToList();
    }

    /// <summary>The element of the block that the path is in, or the leaf outside of a block's own values.</summary>
    internal static string Field(string path)
    {
        Match part = BlockPart.Match(path);
        return part.Success ? part.Groups[2].Value : Leaf(path);
    }

    /// <summary>The type of the component that the path is in, "" when the path doesn't say.</summary>
    internal static string ComponentType(string path)
    {
        Match component = ComponentKey.Match(path);
        return component.Success ? component.Groups[1].Value : "";
    }

    private static readonly Regex ComponentKey = new Regex(
        @"/ComponentContainer/Components/ComponentData#([^/]+)/",
        RegexOptions.Compiled
    );

    /// <summary>The path below the entity without ids and values, for the log.</summary>
    internal static string Where(string residual)
    {
        int split = residual.IndexOf(": ", StringComparison.Ordinal);
        string path = split < 0 ? residual : residual.Substring(0, split);
        return Regex
            .Replace(
                path,
                @"^MyObjectBuilder_Sector/SectorObjects/(MyObjectBuilder_EntityBase#-?\d+/)?|#-?\d+|\[\d+\]",
                ""
            )
            .Replace("MyObjectBuilder_", "")
            .Replace("CubeBlocks/CubeBlock/", "");
    }

    /// <summary>The leaf element name of a residual path, for the rebuild-cause histogram.</summary>
    internal static string Leaf(string residual)
    {
        int split = residual.IndexOf(": ", StringComparison.Ordinal);
        string path = split < 0 ? residual : residual.Substring(0, split);
        string leaf = path.Substring(path.LastIndexOf('/') + 1);
        int hash = leaf.IndexOf('#');
        return hash < 0 ? leaf : leaf.Substring(0, hash);
    }
}
