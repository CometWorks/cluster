using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Sandbox.Definitions;
using VRage.Collections;
using VRage.Game;
using VRage.Utils;

namespace Shared.Patches;

/// <summary>
/// SE-3182: every screen of every block that is built asks GetLCDTexturesDefinitions for all LCD textures. The game
/// goes through all definitions of the world for each call: 0.04 to 0.11 ms with the game's own 3,161 definitions, more
/// with mods. This prefix hands out one list until the definitions change.
///
/// Sharing it is safe: the callers get a ListReader, which cannot change the list, and a screen copies it into a list of
/// its own. Replacing a definition under the same id does not show in the dictionary's version; the game does that only
/// while it loads a world's definitions, before any block exists. CLUSTER_LCD_TEXTURE_LIST=0 leaves the game's method alone.
/// </summary>
[HarmonyPatch(typeof(MyDefinitionManager), nameof(MyDefinitionManager.GetLCDTexturesDefinitions))]
public static class LcdTextureListPatch
{
    private sealed record Cached(
        Dictionary<MyDefinitionId, MyDefinitionBase> Definitions,
        int Version,
        int Count,
        List<MyLCDTextureDefinition> Textures
    );

    private static readonly AccessTools.FieldRef<MyDefinitionManagerBase, MyDefinitionSet> SetOf =
        AccessTools.FieldRefAccess<MyDefinitionManagerBase, MyDefinitionSet>("m_definitions");

    private static readonly AccessTools.FieldRef<object, object> ById = AccessTools.FieldRefAccess<
        object,
        object
    >(
        AccessTools.Field(
            AccessTools.Inner(typeof(MyDefinitionManager), "DefinitionSet"),
            "m_definitionsById"
        )
    );

    private static readonly AccessTools.FieldRef<
        Dictionary<MyDefinitionId, MyDefinitionBase>,
        int
    > VersionOf = AccessTools.FieldRefAccess<Dictionary<MyDefinitionId, MyDefinitionBase>, int>(
        "_version"
    );

    /// <summary>The switch; the self-test turns it off to compare with the game's own list.</summary>
    internal static bool Enabled =
        Environment.GetEnvironmentVariable("CLUSTER_LCD_TEXTURE_LIST") != "0";

    // Grids are built on several threads: one reference, replaced as a whole.
    private static volatile Cached m_cached;

    [HarmonyPrefix]
    private static bool Prefix(
        MyDefinitionManager __instance,
        ref ListReader<MyLCDTextureDefinition> __result
    )
    {
        if (!Enabled)
            return true;
        var definitions = (Dictionary<MyDefinitionId, MyDefinitionBase>)ById(SetOf(__instance));
        int version = VersionOf(definitions);
        Cached cached = m_cached;
        // Dictionary.Remove leaves the version alone, so the count is part of the key.
        if (
            cached == null
            || cached.Definitions != definitions
            || cached.Version != version
            || cached.Count != definitions.Count
        )
            m_cached = cached = new Cached(
                definitions,
                version,
                definitions.Count,
                definitions.Values.OfType<MyLCDTextureDefinition>().ToList()
            );
        __result = new ListReader<MyLCDTextureDefinition>(cached.Textures);
        return false;
    }
}
