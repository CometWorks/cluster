using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using VRage.Game.Entity;

namespace ClusterTestPlugin;

/// <summary>SE-2944 routes: a dead body for the unit converter (P2-UNIT-CONVERT).</summary>
internal static class ConvertTestRoutes
{
    public static void Register()
    {
        // POST /convert-test-kill?entity= - the character on this node dies where it is (dead: true once it has); its body stays
        TestRoutes.Add(
            "POST",
            "/convert-test-kill",
            context =>
            {
                long id = TestRoutes.Long(context, "entity");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        if (
                            !MyEntities.TryGetEntityById(id, out MyEntity entity)
                            || entity is not MyCharacter character
                        )
                            throw new System.InvalidOperationException(
                                $"Character {id} is not on this node"
                            );
                        // Kill, not DoDamage: a creative world's uncontrolled body takes no damage. The death
                        // lands after the frame's simulation, so the caller asks again until dead is true.
                        if (!character.IsDead)
                            character.Kill(
                                sync: true,
                                new VRage.Game.ModAPI.MyDamageInformation(
                                    false,
                                    1000f,
                                    VRage.Utils.MyStringHash.GetOrCompute("Suicide"),
                                    id
                                )
                            );
                        return new { dead = character.IsDead };
                    })
                );
            }
        );
    }
}
