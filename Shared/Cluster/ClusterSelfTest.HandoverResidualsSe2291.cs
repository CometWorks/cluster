using System.Collections.Generic;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// SE-2291 (octahedron-test, 2026-12-05): the residuals that kept a player's AI drones and the Moon partition beside
    /// them HandoverBlocked, each pinned to the values of the live handover-diff dumps (partitions 145810 and 145547), and
    /// each with a control that must still fail.
    /// </summary>
    private static void HandoverResidualsSe2291()
    {
        HandoverResidualsCombatInterval();
        HandoverResidualsOccupiedAt();
        HandoverResidualsOrbitWaypoint();
        HandoverResidualsRotorTurn();
        HandoverResidualsSoundClock();
        HandoverResidualsToolCoreActivated();
    }

    private static List<string> BlockResiduals(string left, string right) =>
        ImportRoundTrip.ResidualsOfXml(Grid(left), Grid(right));

    private static string Block(string type, string fields) =>
        "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_"
        + type
        + "\"><EntityId>2</EntityId>"
        + fields
        + "</MyObjectBuilder_CubeBlock>";

    /// <summary>Drone 72057618465708894: its PB set the scan interval to 1 s, Init loads it as 5.</summary>
    private static void HandoverResidualsCombatInterval()
    {
        string Combat(int seconds) =>
            Block(
                "OffensiveCombatBlock",
                "<UpdateTargetInterval>" + seconds + "</UpdateTargetInterval>"
            );
        List<string> residuals = BlockResiduals(Combat(1), Combat(5));
        Assert(
            residuals.Count == 0,
            "a PB-set scan interval of 1 s must compare as the 5 s Init clamps it to: "
                + DriftReport(residuals)
        );
        residuals = BlockResiduals(Combat(90), Combat(60));
        Assert(
            residuals.Count == 0,
            "a scan interval over 60 s must compare as 60: " + DriftReport(residuals)
        );
        residuals = BlockResiduals(Combat(10), Combat(5));
        Assert(
            residuals.Count == 1 && residuals[0].Contains("/UpdateTargetInterval"),
            "a scan interval inside [5, 60] must stay compared, got: " + DriftReport(residuals)
        );
    }

    /// <summary>Drone 72057618465708894's remote control: 341650 on the source node, 258913 on the target.</summary>
    private static void HandoverResidualsOccupiedAt()
    {
        string Remote(int occupiedAt, string name = "Remote") =>
            Block(
                "RemoteControl",
                "<CustomName>" + name + "</CustomName><OccupiedAt>" + occupiedAt + "</OccupiedAt>"
            );
        List<string> residuals = BlockResiduals(Remote(341650), Remote(258913));
        Assert(
            residuals.Count == 0,
            "a ship controller's node-local OccupiedAt stamp must not be compared: "
                + DriftReport(residuals)
        );
        residuals = BlockResiduals(Remote(341650), Remote(258913, "Renamed"));
        Assert(
            residuals.Count == 1 && residuals[0].Contains("/CustomName"),
            "the rest of the controller must stay compared, got: " + DriftReport(residuals)
        );
    }

    /// <summary>Partition 145547's drone 72057618465677234: an Offensive Combat orbit waypoint around another drone.</summary>
    private static void HandoverResidualsOrbitWaypoint()
    {
        string Waypoint(long related, string offset, string current, string coords = "0") =>
            Block(
                "RemoteControl",
                "<ComponentContainer><Components><ComponentData><TypeId>MyAutopilotComponent</TypeId>"
                    + "<Component xsi:type=\"MyObjectBuilder_AutopilotComponent\"><Waypoints>"
                    + "<MyObjectBuilder_AutopilotWaypoint xsi:type=\"MyObjectBuilder_AutopilotWaypoint\">"
                    + "<Coords><X>"
                    + coords
                    + "</X><Y>0</Y><Z>0</Z></Coords>"
                    + "<RelatedEntityId>"
                    + related
                    + "</RelatedEntityId>"
                    + "<RelatedMatrixCurrent><Position x=\""
                    + current
                    + "\" y=\"145821.59848738127\" z=\"-113367.18776332359\" />"
                    + "<Forward x=\"0.002349496\" y=\"0.99968344\" z=\"0.025049679\" />"
                    + "<Up x=\"0.6225709\" y=\"-0.021065257\" z=\"0.7822798\" /></RelatedMatrixCurrent>"
                    + "<RelatedEntityWorldOffset><X>"
                    + offset
                    + "</X><Y>0</Y><Z>0</Z></RelatedEntityWorldOffset>"
                    + "</MyObjectBuilder_AutopilotWaypoint></Waypoints></Component></ComponentData></Components></ComponentContainer>"
            );
        const long drone = 72057618599975385;
        List<string> residuals = BlockResiduals(
            Waypoint(drone, "864.89929", "16406.816837180708"),
            Waypoint(drone, "864.89929", "16406.81926")
        );
        Assert(
            residuals.Count == 0,
            "an entity-relative waypoint's target's live matrix must not be compared: "
                + DriftReport(residuals)
        );
        // SE-2248: MyAutopilotWaypointPatch makes the load restore the offset, so a lost one fails the gate again.
        residuals = BlockResiduals(
            Waypoint(drone, "864.89929", "16406.816837180708"),
            Waypoint(drone, "0", "16406.81926")
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("/RelatedEntityWorldOffset/X"),
            "an entity-relative waypoint's world offset must stay compared, got: "
                + DriftReport(residuals)
        );
        residuals = BlockResiduals(
            Waypoint(drone, "864.89929", "16406.816837180708", "5"),
            Waypoint(drone, "864.89929", "16406.81926")
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("/Coords/X"),
            "the waypoint's own coords must stay compared, got: " + DriftReport(residuals)
        );
        residuals = BlockResiduals(
            Waypoint(0, "864.89929", "16406.816837180708"),
            Waypoint(0, "0", "16406.816837180708")
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("/RelatedEntityWorldOffset/X"),
            "a waypoint without a related entity keeps its offset compared, got: "
                + DriftReport(residuals)
        );
    }

    /// <summary>Partition 145547's LargeAdvancedStator 72057618583202697: frozen at 6.3272686, wrapped to 0.04408.</summary>
    private static void HandoverResidualsRotorTurn()
    {
        string Rotor(string angle, string limits) =>
            Block("MotorAdvancedStator", limits + "<CurrentAngle>" + angle + "</CurrentAngle>");
        const string unlimited = "<MinAngle xsi:nil=\"true\" /><MaxAngle xsi:nil=\"true\" />";
        List<string> residuals = BlockResiduals(
            Rotor("6.3272686", unlimited),
            Rotor("0.04408348", unlimited)
        );
        Assert(
            residuals.Count == 0,
            "an unlimited rotor one full turn on must compare as the same angle: "
                + DriftReport(residuals)
        );
        residuals = BlockResiduals(Rotor("6.2831850", unlimited), Rotor("0", unlimited));
        Assert(
            residuals.Count == 0,
            "an unlimited rotor at 2π must compare as 0: " + DriftReport(residuals)
        );
        residuals = BlockResiduals(Rotor("1", unlimited), Rotor("2", unlimited));
        Assert(
            residuals.Count == 1 && residuals[0].Contains("/CurrentAngle"),
            "an unlimited rotor's angle must stay compared, got: " + DriftReport(residuals)
        );
        // Partition 142849's MotorStator 72057617660299949: limits 0..0, frozen at 6.2831855, loaded as 0.
        const string locked = "<MinAngle>0</MinAngle><MaxAngle>0</MaxAngle>";
        residuals = BlockResiduals(Rotor("6.2831855", locked), Rotor("0", locked));
        Assert(
            residuals.Count == 0,
            "a rotor limited to 0..0 at 2π must compare as 0: " + DriftReport(residuals)
        );
        residuals = BlockResiduals(Rotor("0.5", locked), Rotor("0", locked));
        Assert(
            residuals.Count == 1 && residuals[0].Contains("/CurrentAngle"),
            "a limited rotor's angle must stay compared, got: " + DriftReport(residuals)
        );
    }

    /// <summary>Partition 145556's drone 72057618465733498: a looping sound block, 968.7191 against 968.51215.</summary>
    private static void HandoverResidualsSoundClock()
    {
        string Sound(string elapsed, string cue = "DroneLoopSmall") =>
            Block(
                "SoundBlock",
                "<CueName>"
                    + cue
                    + "</CueName><LoopPeriod>1800</LoopPeriod><IsPlaying>true</IsPlaying><ElapsedSoundSeconds>"
                    + elapsed
                    + "</ElapsedSoundSeconds>"
            );
        List<string> residuals = BlockResiduals(Sound("968.7191"), Sound("968.51215"));
        Assert(
            residuals.Count == 0,
            "a sound block's wall-clock elapsed time must not be compared: "
                + DriftReport(residuals)
        );
        residuals = BlockResiduals(Sound("968.7191"), Sound("968.51215", "OtherCue"));
        Assert(
            residuals.Count == 1 && residuals[0].Contains("/CueName"),
            "the sound block's cue must stay compared, got: " + DriftReport(residuals)
        );
    }

    /// <summary>Partition 145547's OmniArcDestro 72057618599883918: an active ToolCore tool loads inactive.</summary>
    private static void HandoverResidualsToolCoreActivated()
    {
        string Tool(string value, string key = "75bbb4f5-4fb9-4230-aaaa-bb79c9811618") =>
            Block(
                "ConveyorSorter",
                "<ComponentContainer><Components><ComponentData><TypeId>MyModStorageComponent</TypeId>"
                    + "<Component xsi:type=\"MyObjectBuilder_ModStorageComponent\"><Storage><dictionary><item><Key>"
                    + key
                    + "</Key><Value>"
                    + value
                    + "</Value></item></dictionary></Storage></Component></ComponentData></Components></ComponentContainer>"
            );
        const string active = "CAEQABgQIAAoDzABOg8NAAAAACUAAAA/PQAAgD9AAQ==",
            inactive = "CAAQABgQIAAoDzABOg8NAAAAACUAAAA/PQAAgD9AAQ==",
            otherMode = "CAEQABgIIAAoDzABOg8NAAAAACUAAAA/PQAAgD9AAQ==";
        List<string> residuals = BlockResiduals(Tool(active), Tool(inactive));
        Assert(
            residuals.Count == 0,
            "ToolCore's Activated flag must not be compared: " + DriftReport(residuals)
        );
        residuals = BlockResiduals(Tool(active), Tool(otherMode));
        Assert(
            residuals.Count == 1 && residuals[0].Contains("/Value"),
            "the rest of ToolCore's record must stay compared, got: " + DriftReport(residuals)
        );
        const string otherMod = "00000000-0000-0000-0000-000000000001";
        residuals = BlockResiduals(Tool(active, otherMod), Tool(inactive, otherMod));
        Assert(
            residuals.Count == 1 && residuals[0].Contains("/Value"),
            "another mod's storage must stay compared byte for byte, got: " + DriftReport(residuals)
        );
    }
}
