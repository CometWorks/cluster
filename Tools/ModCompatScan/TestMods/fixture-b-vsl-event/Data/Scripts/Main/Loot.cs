using Sandbox.Game;
using Sandbox.ModAPI;
using VRage.Game.Components;

namespace Fixture
{
    // session-only, counts in SetVariable, but handles prefab spawns, which happen on the node: B (SE-2471)
    [MySessionComponentDescriptor(MyUpdateOrder.NoUpdate)]
    public class Loot : MySessionComponentBase
    {
        private int m_spawned;

        public override void LoadData() => MyVisualScriptLogicProvider.PrefabSpawnedDetailed += OnSpawned;

        protected override void UnloadData() => MyVisualScriptLogicProvider.PrefabSpawnedDetailed -= OnSpawned;

        private void OnSpawned(long entityId, string prefabName) =>
            MyAPIGateway.Utilities.SetVariable("fixture-loot-spawned", ++m_spawned);
    }
}
