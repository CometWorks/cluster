using Sandbox.Definitions;
using Sandbox.ModAPI;
using VRage.Game.Components;

namespace Fixture
{
    // session-only, keeps a setting in SetVariable, but edits definitions: every process has its own, so B (SE-2471)
    [MySessionComponentDescriptor(MyUpdateOrder.NoUpdate)]
    public class Balance : MySessionComponentBase
    {
        public override void LoadData()
        {
            foreach (var definition in MyDefinitionManager.Static.GetAllDefinitions())
                if (definition is MyBatteryBlockDefinition battery)
                    battery.MaxPowerOutput *= 0.5f;
            MyAPIGateway.Utilities.SetVariable("fixture-balance-applied", true);
        }
    }
}
