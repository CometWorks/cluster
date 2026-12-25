using System.Collections.Generic;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// ImportRoundTrip compares whole numbers exactly: two long ids that differ in the last digits are two ids. A
    /// field with a tolerance of its own keeps it, and so do numbers with a fraction.
    /// </summary>
    private static void WholeNumbers()
    {
        // The two differ by 1 in 1.4e17, far below the relative tolerance for floats.
        const string Id = "144115188075855873";
        const string Other = "144115188075855874";
        (string Name, string Type, string Xml)[] ids =
        {
            ("Owner", "Beacon", "<Owner>ID</Owner>"),
            ("BuiltBy", "Beacon", "<BuiltBy>ID</BuiltBy>"),
            (
                "toolbar target",
                "TimerBlock",
                "<Toolbar><Slots><Slot><Index>0</Index><Item></Item><Data xsi:type=\"MyObjectBuilder_ToolbarItemTerminalBlock\">"
                    + "<_Action>OnOff</_Action><BlockEntityId>ID</BlockEntityId></Data></Slot></Slots></Toolbar>"
            ),
            (
                "toolbar group's block",
                "TimerBlock",
                "<Toolbar><Slots><Slot><Index>0</Index><Item></Item><Data xsi:type=\"MyObjectBuilder_ToolbarItemTerminalGroup\">"
                    + "<_Action>OnOff</_Action><BlockEntityId>ID</BlockEntityId><GroupName>Lights</GroupName></Data></Slot></Slots></Toolbar>"
            ),
            (
                "connected connector",
                "ShipConnector",
                "<ConnectedEntityId>ID</ConnectedEntityId><Connected>true</Connected>"
            ),
            ("rotor's top", "MotorStator", "<TopBlockId>ID</TopBlockId>"),
            ("bound camera", "RemoteControl", "<BindedCamera>ID</BindedCamera>"),
            (
                "mod storage",
                "Beacon",
                "<ComponentContainer><Components><ComponentData><TypeId>MyModStorageComponentBase</TypeId>"
                    + "<Component xsi:type=\"MyObjectBuilder_ModStorageComponent\"><Storage><dictionary><item>"
                    + "<Key>74de02b3-27f9-4960-b1c4-27351f2b06d1</Key><Value>ID</Value></item></dictionary></Storage>"
                    + "</Component></ComponentData></Components></ComponentContainer>"
            ),
        };
        foreach ((string name, string type, string xml) in ids)
        {
            List<string> same = Compare(type, xml.Replace("ID", Id), xml.Replace("ID", Id));
            Assert(same.Count == 0, name + ": the same id was reported: " + DriftReport(same));
            List<string> other = Compare(type, xml.Replace("ID", Id), xml.Replace("ID", Other));
            Assert(other.Count == 1, name + ": another id must be reported: " + DriftReport(other));
        }
        Assert(
            Compare("Beacon", Radius("1234.56789"), Radius("1234.56790")).Count == 0,
            "a float one step apart was reported"
        );
        Assert(
            Compare("Beacon", Radius("50"), Radius("50.00001")).Count == 0,
            "a float next to a whole number was reported"
        );

        static string Radius(string radius) => "<BroadcastRadius>" + radius + "</BroadcastRadius>";

        static List<string> Compare(string type, string left, string right) =>
            BlockResiduals(Block(type, left), Block(type, right));
    }
}
