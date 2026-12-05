using System.Collections.Generic;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// SE-2295 (octahedron-test, 2026-12-05): the residuals left in the live handover-diff dumps after SE-2291, each pinned to
    /// the values of those dumps and each with a control that must still fail.
    /// </summary>
    private static void HandoverResidualsSe2295()
    {
        HandoverResidualsExpiredUpkeep();
        HandoverResidualsHandbrakeWithoutWheels();
        HandoverResidualsRaisedOreDetector();
        HandoverResidualsReactorCapacity();
    }

    /// <summary>Partition 142849's station safe zone block: -4476762 ms on the source, 0 on the target.</summary>
    private static void HandoverResidualsExpiredUpkeep()
    {
        string Zone(string upkeep) =>
            Block(
                "SafeZoneBlock",
                "<ComponentContainer><Components><ComponentData><TypeId>MySafeZoneComponent</TypeId>"
                    + "<Component xsi:type=\"MyObjectBuilder_SafeZoneComponent\"><UpkeepTime>"
                    + upkeep
                    + "</UpkeepTime><Activating>false</Activating></Component>"
                    + "</ComponentData></Components></ComponentContainer>"
            );
        List<string> residuals = BlockResiduals(Zone("-4476762"), Zone("0"));
        Assert(
            residuals.Count == 0,
            "an expired safe zone upkeep must compare as the 0 the import restores: "
                + DriftReport(residuals)
        );
        residuals = BlockResiduals(Zone("3600000"), Zone("0"));
        Assert(
            residuals.Count == 1 && residuals[0].Contains("/UpkeepTime"),
            "a running upkeep countdown reset to 0 must stay a residual, got: "
                + DriftReport(residuals)
        );
    }

    /// <summary>Partition 138552's grid 72057609556852741: Handbrake true on the source, no suspension left on it.</summary>
    private static void HandoverResidualsHandbrakeWithoutWheels()
    {
        string Vehicle(string blocks, bool handbrake) =>
            DriftHead
            + "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_CubeGrid\"><EntityId>1</EntityId><CubeBlocks>"
            + blocks
            + "</CubeBlocks>"
            + (handbrake ? "<Handbrake>true</Handbrake>" : "")
            + "<DisplayName>Cepheus M-500 Badger - Miner</DisplayName></MyObjectBuilder_EntityBase>"
            + DriftTail;
        string tops = Block("Wheel", "<SubtypeName>Wheel5x5</SubtypeName>");
        List<string> residuals = ImportRoundTrip.ResidualsOfXml(
            Vehicle(tops, true),
            Vehicle(tops, false)
        );
        Assert(
            residuals.Count == 0,
            "a handbrake on a grid without a parking suspension must compare as off: "
                + DriftReport(residuals)
        );
        string suspension = Block(
            "MotorSuspension",
            "<SubtypeName>Suspension5x5</SubtypeName><IsParkingEnabled>true</IsParkingEnabled>"
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            Vehicle(suspension, true),
            Vehicle(suspension, false)
        );
        Assert(
            residuals.Exists(residual => residual.Contains("/Handbrake")),
            "a lost handbrake on a grid with a parking suspension must stay a residual, got: "
                + DriftReport(residuals)
        );
    }

    /// <summary>Partition 142235's ore detector 72057617442252934: 150 m on the source, 250 m after the import.</summary>
    private static void HandoverResidualsRaisedOreDetector()
    {
        string Detector(string subtype, string radius) =>
            Block(
                "OreDetector",
                "<SubtypeName>"
                    + subtype
                    + "</SubtypeName><DetectionRadius>"
                    + radius
                    + "</DetectionRadius>"
            );
        List<string> residuals = BlockResiduals(
            Detector("LargeOreDetector", "150"),
            Detector("LargeOreDetector", "250")
        );
        Assert(
            residuals.Count == 0,
            "a large ore detector at the old full 150 m must compare as the 250 m a load lifts it to: "
                + DriftReport(residuals)
        );
        residuals = BlockResiduals(
            Detector("SmallBlockOreDetector", "50"),
            Detector("SmallBlockOreDetector", "250")
        );
        Assert(
            residuals.Count == 0,
            "a small ore detector at the old full 50 m must compare as 250 m: "
                + DriftReport(residuals)
        );
        residuals = BlockResiduals(
            Detector("LargeOreDetector", "120"),
            Detector("LargeOreDetector", "250")
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("/DetectionRadius"),
            "any other detector range must stay compared, got: " + DriftReport(residuals)
        );
        residuals = BlockResiduals(
            Detector("LargeOreDetector", "150"),
            Detector("LargeOreDetector", "100")
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("/DetectionRadius"),
            "a detector that came back shorter must stay a residual, got: " + DriftReport(residuals)
        );
    }

    /// <summary>Partition 144816's station reactor 90280430799624706: Capacity 461538.5 against 461538.47.</summary>
    private static void HandoverResidualsReactorCapacity()
    {
        string Producer(string type, string capacity, string uranium = "461538.46674") =>
            Block(
                type,
                "<ComponentContainer><Components><ComponentData><TypeId>MyInventoryBase</TypeId>"
                    + "<Component xsi:type=\"MyObjectBuilder_Inventory\"><Items><MyObjectBuilder_InventoryItem><Amount>"
                    + uranium
                    + "</Amount><PhysicalContent xsi:type=\"MyObjectBuilder_Ingot\"><SubtypeName>Uranium</SubtypeName>"
                    + "</PhysicalContent><ItemId>0</ItemId></MyObjectBuilder_InventoryItem></Items></Component>"
                    + "</ComponentData></Components></ComponentContainer><Capacity>"
                    + capacity
                    + "</Capacity>"
            );
        List<string> residuals = BlockResiduals(
            Producer("Reactor", "461538.5"),
            Producer("Reactor", "461538.47")
        );
        Assert(
            residuals.Count == 0,
            "a reactor's Capacity is re-derived from its fuel on load and must not be compared: "
                + DriftReport(residuals)
        );
        residuals = BlockResiduals(
            Producer("Reactor", "461538.5"),
            Producer("Reactor", "461538.47", "1000")
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("/Amount"),
            "the reactor's fuel must stay compared, got: " + DriftReport(residuals)
        );
        residuals = BlockResiduals(
            Producer("HydrogenEngine", "461538.5"),
            Producer("HydrogenEngine", "461538.47")
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("/Capacity"),
            "a hydrogen engine's Capacity must stay compared, got: " + DriftReport(residuals)
        );
    }
}
