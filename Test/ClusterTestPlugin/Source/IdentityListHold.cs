using System;
using System.Globalization;
using System.Threading.Tasks;
using ClusterPlugin;
using HarmonyLib;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.World;

namespace ClusterTestPlugin;

/// <summary>
/// SE-2849: the World Authority's identity list reaches a starting node late, as after a cluster start with a long list.
/// <c>CLUSTER_TEST_IDENTITY_HOLD_MS</c> in the node's environment: its lists wait that long from the first one on, then
/// the newest is applied. Each player's body the node loads is logged with whether its owner was known by then. Not
/// patched without the variable.
/// </summary>
internal static class IdentityListHold
{
    private static int m_holdMs;
    private static bool m_over;
    private static string m_held;

    public static void Register()
    {
        string value = Environment.GetEnvironmentVariable("CLUSTER_TEST_IDENTITY_HOLD_MS");
        if (
            !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out m_holdMs)
            || m_holdMs == 0
        )
            return;
        var harmony = new Harmony("ClusterTestPlugin.IdentityListHold");
        harmony.Patch(Apply(), prefix: new HarmonyMethod(typeof(IdentityListHold), nameof(Prefix)));
        harmony.Patch(
            AccessTools.Method(typeof(MyCharacterPatch), nameof(MyCharacterPatch.CharacterLoaded)),
            prefix: new HarmonyMethod(typeof(IdentityListHold), nameof(BodyLoaded))
        );
    }

    private static System.Reflection.MethodInfo Apply() =>
        AccessTools.Method(typeof(MyPlayerCollectionPatch), "ApplySnapshot")
        ?? throw new MissingMethodException("MyPlayerCollectionPatch.ApplySnapshot");

    // Game thread.
    private static bool Prefix(string __0)
    {
        if (m_over)
            return true;
        if (m_held == null)
        {
            Plugin.Log($"identity-list-hold: held {m_holdMs} ms (SE-2849)");
            _ = Release();
        }
        m_held = __0;
        return false;
    }

    private static void BodyLoaded(MyCharacter __0, long __1)
    {
        if (__1 != 0 && !GhostCharacters.Creating)
            Plugin.Log(
                $"identity-list-hold: body {__0.EntityId} loaded, owner known {MySession.Static?.Players?.TryGetIdentity(__1) != null}"
            );
    }

    private static async Task Release()
    {
        await Task.Delay(m_holdMs).ConfigureAwait(false);
        TestRoutes.OnGameThread(() =>
        {
            m_over = true;
            Plugin.Log("identity-list-hold: released (SE-2849)");
            return Apply().Invoke(null, [m_held]);
        });
    }
}
