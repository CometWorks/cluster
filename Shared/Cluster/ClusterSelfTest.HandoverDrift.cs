using System.Collections.Generic;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    private const string DriftHead =
        "<MyObjectBuilder_Sector xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"><SectorObjects>";
    private const string DriftTail = "</SectorObjects></MyObjectBuilder_Sector>";

    /// <summary>
    /// SE-1152..1155 (octahedron-test, 2026-11-06): benign drift the round-trip gate rejected, each part pinned to the
    /// values of the live handover-diff dump it came from, and each with a control that must still fail.
    /// </summary>
    private static void HandoverDrift()
    {
        HandoverDriftWarhead();
        HandoverDriftBlockGroups();
        HandoverDriftSuitOxygen();
        HandoverDriftInventoryLoad();
        HandoverDriftComponentOrder();
        HandoverDriftStatorLimits();
        HandoverResidualsSe1557();
        HandoverResidualsSe2291();
        HandoverResidualsSe2295();
        HandoverResidualsSe2248();
        HandoverResidualsSe2606();
        HandoverResidualsSe2613();
    }

    /// <summary>
    /// SE-1416: a headless stator's saved LimitsActive against the value MyMotorStator.Init re-derives. The values are
    /// partition 36482's SmallStator (octahedron-test, 2026-11-13); its limits and angle must stay compared.
    /// </summary>
    private static void HandoverDriftStatorLimits()
    {
        string Stator(string limitsActive, string maxAngle = "6.2831855") =>
            DriftHead
            + "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_CubeGrid\"><EntityId>1</EntityId><CubeBlocks>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_MotorStator\"><SubtypeName>SmallStator</SubtypeName><EntityId>2</EntityId>"
            + "<TopBlockId xsi:nil=\"true\" /><MinAngle>6.2831855</MinAngle><MaxAngle>"
            + maxAngle
            + "</MaxAngle>"
            + "<CurrentAngle>6.283215</CurrentAngle><LimitsActive>"
            + limitsActive
            + "</LimitsActive><RotorLock>false</RotorLock>"
            + "</MyObjectBuilder_CubeBlock></CubeBlocks></MyObjectBuilder_EntityBase>"
            + DriftTail;
        List<string> residuals = ImportRoundTrip.ResidualsOfXml(Stator("false"), Stator("true"));
        Assert(
            residuals.Count == 0,
            "a stator's LimitsActive that Init re-derives was reported: " + DriftReport(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(Stator("false"), Stator("false", "3.1415927"));
        Assert(
            residuals.Count == 1 && residuals[0].Contains("/MaxAngle: "),
            "a LOST stator limit must stay a residual, got: " + DriftReport(residuals)
        );
    }

    /// <summary>
    /// SE-1155: the stack MyInventory.InitItems restores. Partition 4519's station reactor (8 m³ times
    /// BlocksInventorySizeMultiplier 3, no mass limit) held 461538.469939 kg of uranium (0.052 L/kg) and the import
    /// re-emitted 461538.46674; a stack that fits loads unchanged, and an integral item loads whole items only.
    /// </summary>
    private static void HandoverDriftInventoryLoad()
    {
        VRage.MyFixedPoint Loaded(
            string amount,
            double maxVolume,
            float volume,
            bool integral = false
        ) =>
            ImportRoundTrip.LoadedAmount(
                VRage.MyFixedPoint.DeserializeString(amount),
                (VRage.MyFixedPoint)maxVolume,
                VRage.MyFixedPoint.MaxValue,
                volume,
                1f,
                integral
            );
        VRage.MyFixedPoint uranium = Loaded("461538.469939", 24, 0.052f / 1000);
        Assert(
            uranium.ToString() == "461538.46674",
            "an overfull reactor's uranium must load as 461538.46674, the model gives " + uranium
        );
        Assert(
            Loaded("461538.307238", 24, 0.052f / 1000).ToString() == "461538.307238",
            "a stack that fits must load unchanged"
        );
        Assert(
            Loaded("4", 0.0001, 0.00003f, integral: true).ToString() == "3",
            "an integral stack loads whole items only, got "
                + Loaded("4", 0.0001, 0.00003f, integral: true)
        );
        // SE-1556: partition 51971's harvester container (15.625 m³ times 3), stone then ice at 0.37 L/kg. Neither
        // stack is over an empty container, the ice is over what the stone leaves.
        VRage.MyFixedPoint[] ore = ImportRoundTrip.LoadedAmounts(
            new[]
            {
                (VRage.MyFixedPoint.DeserializeString("21277.571304"), 0.37f / 1000, 1f, false),
                (VRage.MyFixedPoint.DeserializeString("105411.621303"), 0.37f / 1000, 1f, false),
            },
            (VRage.MyFixedPoint)46.875,
            VRage.MyFixedPoint.MaxValue
        );
        Assert(
            ore[0].ToString() == "21277.571304" && ore[1].ToString() == "105411.620545",
            "a full container's second stack must load as 105411.620545 beside an unchanged first, the model gives "
                + ore[0]
                + " and "
                + ore[1]
        );
        ore = ImportRoundTrip.LoadedAmounts(
            new[] { (ore[0], 0.37f / 1000, 1f, false), (ore[1], 0.37f / 1000, 1f, false) },
            (VRage.MyFixedPoint)46.875,
            VRage.MyFixedPoint.MaxValue
        );
        Assert(
            ore[1].ToString() == "105411.620545",
            "a clamped stack must load unchanged the next time, got " + ore[1]
        );
    }

    /// <summary>
    /// SE-1154: a suit one breath under full against a refilled one, seated (Pilot and the hierarchy copy) or free, and
    /// a free character's reading of a room the import has not rebuilt yet. The values are partition 5888's and 5774's.
    /// </summary>
    private static void HandoverDriftSuitOxygen()
    {
        string Gases(string oxygen) =>
            "<OxygenLevel>"
            + oxygen
            + "</OxygenLevel><StoredGases>"
            + "<StoredGas><Id Type=\"MyObjectBuilder_GasProperties\" Subtype=\"Hydrogen\" /><FillLevel>0.9864242</FillLevel></StoredGas>"
            + "<StoredGas><Id Type=\"MyObjectBuilder_GasProperties\" Subtype=\"Oxygen\" /><FillLevel>"
            + oxygen
            + "</FillLevel></StoredGas></StoredGases>";
        string Character(string oxygen) =>
            "<SubtypeName>Default_Astronaut_Female</SubtypeName><EntityId>9</EntityId>"
            + Gases(oxygen)
            + "<MovementState>Sitting</MovementState>";
        string Seated(string oxygen) =>
            DriftHead
            + "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_CubeGrid\"><EntityId>1</EntityId><CubeBlocks>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_Cockpit\"><SubtypeName>LargeBlockCockpitSeat</SubtypeName><EntityId>2</EntityId>"
            + "<ComponentContainer><Components><ComponentData><TypeId>MyHierarchyComponentBase</TypeId><Component xsi:type=\"MyObjectBuilder_HierarchyComponentBase\">"
            + "<Children><MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_Character\">"
            + Character(oxygen)
            + "</MyObjectBuilder_EntityBase></Children>"
            + "</Component></ComponentData></Components></ComponentContainer>"
            + "<Pilot>"
            + Character(oxygen)
            + "</Pilot><OxygenLevel>0.8792505</OxygenLevel></MyObjectBuilder_CubeBlock></CubeBlocks></MyObjectBuilder_EntityBase>"
            + DriftTail;
        List<string> residuals = ImportRoundTrip.ResidualsOfXml(Seated("0.9979011"), Seated("1"));
        Assert(
            residuals.Count == 0,
            "a seated pilot's suit one breath under full was reported: " + DriftReport(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(Seated("0.9"), Seated("1"));
        Assert(
            residuals.Count == 4
                && residuals.TrueForAll(entry =>
                    entry.EndsWith("/OxygenLevel: 0.9 != 1")
                    || entry.EndsWith("/FillLevel: 0.9 != 1")
                ),
            "a seated pilot's LOST suit oxygen must stay a residual in both copies, got: "
                + DriftReport(residuals)
        );

        string Free(string oxygen, string environment) =>
            DriftHead
            + "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_Character\"><EntityId>8</EntityId>"
            + Gases(oxygen)
            + "<EnvironmentOxygenLevel>"
            + environment
            + "</EnvironmentOxygenLevel></MyObjectBuilder_EntityBase>"
            + DriftTail;
        residuals = ImportRoundTrip.ResidualsOfXml(Free("1", "0.99324"), Free("1", "0"));
        Assert(
            residuals.Count == 0,
            "a free character's reading of a room the import has not rebuilt was reported: "
                + DriftReport(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(Free("0.9979011", "1"), Free("1", "1"));
        Assert(
            residuals.Count == 0,
            "a free character's suit one breath under full was reported: " + DriftReport(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(Free("0.5", "1"), Free("1", "1"));
        Assert(
            residuals.Count == 2,
            "a free character's LOST suit oxygen must stay a residual, got: "
                + DriftReport(residuals)
        );
    }

    /// <summary>SE-1153: a block group without blocks is dropped by the load; one with blocks stays compared.</summary>
    private static void HandoverDriftBlockGroups()
    {
        const string empty =
            "<MyObjectBuilder_BlockGroup><Name>Railguns</Name><Blocks /></MyObjectBuilder_BlockGroup>";
        const string guns =
            "<MyObjectBuilder_BlockGroup><Name>Guns</Name><Blocks><Vector3I><X>1</X><Y>2</Y><Z>3</Z></Vector3I></Blocks></MyObjectBuilder_BlockGroup>";
        string Grid(string groups) =>
            DriftHead
            + "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_CubeGrid\"><EntityId>1</EntityId><GridSizeEnum>Small</GridSizeEnum>"
            + "<CubeBlocks>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_Thrust\"><EntityId>2</EntityId><Min x=\"1\" y=\"2\" z=\"3\" /></MyObjectBuilder_CubeBlock>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_Thrust\"><EntityId>3</EntityId><Min x=\"4\" y=\"2\" z=\"3\" /></MyObjectBuilder_CubeBlock>"
            + "</CubeBlocks>"
            + (groups == null ? "" : "<BlockGroups>" + groups + "</BlockGroups>")
            + "<DisplayName>Small Grid 766</DisplayName></MyObjectBuilder_EntityBase>"
            + DriftTail;
        List<string> residuals = ImportRoundTrip.ResidualsOfXml(Grid(empty), Grid(null));
        Assert(
            residuals.Count == 0,
            "an empty block group the load drops was reported: " + DriftReport(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(Grid(empty + guns), Grid(guns));
        Assert(
            residuals.Count == 0,
            "an empty block group next to a real one was reported: " + DriftReport(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(Grid(guns), Grid(null));
        Assert(
            residuals.Exists(entry => entry.Contains("BlockGroups")),
            "a LOST block group must stay a residual, got: " + DriftReport(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            Grid(guns),
            Grid(guns.Replace("<X>1</X>", "<X>4</X>"))
        );
        Assert(
            residuals.Count == 1 && residuals[0].Contains("/Blocks/"),
            "a group's blocks must stay compared, got: " + DriftReport(residuals)
        );
    }

    /// <summary>
    /// SE-2606 (octahedron-test 2026-12-10, partition 201740): the Kosher Moon Base's "Strike" group named 32 positions,
    /// one of them the connector of the docked drone CCP LSD 3 at -1,7,-24, which the load drops from the base's copy;
    /// and a cockpit toolbar's SelectedSlot 0 came back nil. Both must pass; a lost member of the grid's own and a changed
    /// toolbar slot item must not.
    /// </summary>
    private static void HandoverResidualsSe2606()
    {
        static string Position(int x, int y, int z) =>
            $"<Vector3I><X>{x}</X><Y>{y}</Y><Z>{z}</Z></Vector3I>";
        string Base(params string[] members) =>
            DriftHead
            + "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_CubeGrid\"><EntityId>72057625730285188</EntityId>"
            + "<CubeBlocks>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_ShipConnector\"><SubtypeName>Connector</SubtypeName><EntityId>72057625730286872</EntityId><Min x=\"-1\" y=\"6\" z=\"-24\" /></MyObjectBuilder_CubeBlock>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_Projector\"><SubtypeName>LargeProjector</SubtypeName><EntityId>72057625730286883</EntityId><Min x=\"-1\" y=\"6\" z=\"-26\" /></MyObjectBuilder_CubeBlock>"
            + "</CubeBlocks>"
            + "<BlockGroups><MyObjectBuilder_BlockGroup><Name>Strike</Name><Blocks>"
            + string.Concat(members)
            + "</Blocks></MyObjectBuilder_BlockGroup></BlockGroups>"
            + "<DisplayName>Kosher Moon Base</DisplayName></MyObjectBuilder_EntityBase>"
            + DriftTail;
        string pad = Position(-1, 6, -24),
            projector = Position(-1, 6, -26),
            drone = Position(-1, 7, -24);
        List<string> residuals = ImportRoundTrip.ResidualsOfXml(
            Base(pad, drone, projector),
            Base(pad, projector)
        );
        Assert(
            residuals.Count == 0,
            "a docked grid's group member the load drops was reported: " + DriftReport(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(Base(pad, drone, projector), Base(pad, drone));
        Assert(
            residuals.Exists(entry => entry.Contains("BlockGroups")),
            "a LOST member of the grid's own must stay a residual, got: " + DriftReport(residuals)
        );

        string Cockpit(string slot, string item) =>
            DriftHead
            + "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_CubeGrid\"><EntityId>72057625864381828</EntityId><CubeBlocks>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_Cockpit\"><EntityId>72057625864381829</EntityId><Min x=\"0\" y=\"0\" z=\"0\" />"
            + "<Toolbar><ToolbarType>Ship</ToolbarType>"
            + slot
            + "<Slots><Slot><Index>0</Index><Item>"
            + item
            + "</Item></Slot></Slots></Toolbar>"
            + "<BuildToolbar>"
            + slot
            + "</BuildToolbar></MyObjectBuilder_CubeBlock></CubeBlocks></MyObjectBuilder_EntityBase>"
            + DriftTail;
        const string selected = "<SelectedSlot>0</SelectedSlot>",
            none = "<SelectedSlot xsi:nil=\"true\" />";
        residuals = ImportRoundTrip.ResidualsOfXml(Cockpit(selected, "a"), Cockpit(none, "a"));
        Assert(
            residuals.Count == 0,
            "a toolbar's staged SelectedSlot was reported: " + DriftReport(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(Cockpit(selected, "a"), Cockpit(none, "b"));
        Assert(
            residuals.Count == 1 && residuals[0].Contains("Slots"),
            "a toolbar's slot items must stay compared, got: " + DriftReport(residuals)
        );
    }

    /// <summary>
    /// SE-2613 (octahedron-test 2026-12-10, partition 201820): two floating objects came back without the
    /// MyModStorageComponent that held their Octahedron floating cleanup age. MyModStorageComponent.Serialize writes only
    /// the keys a MyModStorageComponentDefinition claims, and the target node had not claimed that key yet ("Not saving
    /// ModStorageComponent GUID ..., not claimed"), so its save would have dropped the age too. A real loss, fixed in the
    /// plugin that owns the key: the import must keep failing on it, and pass once both sides keep the storage.
    /// </summary>
    private static void HandoverResidualsSe2613()
    {
        static string Floating(bool storage) =>
            DriftHead
            + "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_FloatingObject\"><EntityId>72057624320912436</EntityId>"
            + (
                storage
                    ? "<ComponentContainer><Components><ComponentData><TypeId>MyModStorageComponent</TypeId>"
                        + "<Component xsi:type=\"MyObjectBuilder_ModStorageComponent\"><Storage><dictionary><item>"
                        + "<Key>3c8e5a1f-2390-4f6b-9d2e-7a4c1b5e8f03</Key><Value>1809330,1889553</Value>"
                        + "</item></dictionary></Storage></Component></ComponentData></Components></ComponentContainer>"
                    : ""
            )
            + "<Item><Amount>2</Amount><PhysicalContent xsi:type=\"MyObjectBuilder_PhysicalGunObject\">"
            + "<SubtypeName>HandDrillItem</SubtypeName></PhysicalContent></Item></MyObjectBuilder_EntityBase>"
            + DriftTail;
        List<string> residuals = ImportRoundTrip.ResidualsOfXml(Floating(true), Floating(false));
        Assert(
            residuals.Exists(entry => entry.Contains("ComponentContainer")),
            "a floating object's LOST mod storage must stay a residual, got: "
                + DriftReport(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(Floating(true), Floating(true));
        Assert(
            residuals.Count == 0,
            "a floating object's kept mod storage was reported: " + DriftReport(residuals)
        );
    }

    private static string DriftReport(List<string> found) => string.Join("; ", found);

    /// <summary>SE-1152: a warhead whose countdown ran out without an explosion restarts from Init's 1000 ms clamp.</summary>
    private static void HandoverDriftWarhead()
    {
        string Warhead(string countdown, string counting) =>
            DriftHead
            + "<MyObjectBuilder_EntityBase xsi:type=\"MyObjectBuilder_CubeGrid\"><EntityId>1</EntityId><CubeBlocks>"
            + "<MyObjectBuilder_CubeBlock xsi:type=\"MyObjectBuilder_Warhead\"><SubtypeName>SmallWarhead</SubtypeName><EntityId>2</EntityId>"
            + "<CountdownMs>"
            + countdown
            + "</CountdownMs><IsArmed>false</IsArmed><IsCountingDown>"
            + counting
            + "</IsCountingDown>"
            + "</MyObjectBuilder_CubeBlock></CubeBlocks></MyObjectBuilder_EntityBase>"
            + DriftTail;
        List<string> residuals = ImportRoundTrip.ResidualsOfXml(
            Warhead("-1", "true"),
            Warhead("984", "true")
        );
        Assert(
            residuals.Count == 0,
            "a run-out warhead countdown restarted from Init's clamp was reported: "
                + DriftReport(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            Warhead("30000", "true"),
            Warhead("29984", "true")
        );
        Assert(
            residuals.Count == 0,
            "a running warhead countdown one import tick further was reported: "
                + DriftReport(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            Warhead("5000000", "false"),
            Warhead("3600000", "false")
        );
        Assert(
            residuals.Count == 0,
            "a warhead countdown over Init's maximum was reported: " + DriftReport(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            Warhead("30000", "true"),
            Warhead("10000", "true")
        );
        Assert(
            residuals.Count == 1 && residuals[0].EndsWith("/CountdownMs: 30000 != 10000"),
            "a LOST warhead countdown must stay a residual, got: " + DriftReport(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(Warhead("-1", "true"), Warhead("984", "false"));
        Assert(
            residuals.Count == 1 && residuals[0].Contains("/IsCountingDown"),
            "a stopped countdown must stay a residual, got: " + DriftReport(residuals)
        );
        residuals = ImportRoundTrip.ResidualsOfXml(
            "<A><CountdownMs>-1</CountdownMs></A>",
            "<A><CountdownMs>1000</CountdownMs></A>"
        );
        Assert(residuals.Count == 1, "CountdownMs outside a warhead was normalised away");
    }
}
