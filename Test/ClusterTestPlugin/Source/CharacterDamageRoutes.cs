using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using ClusterPlugin;
using HarmonyLib;
using Sandbox.Engine.Utils;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.World;
using VRage.Game.ModAPI;
using VRage.Utils;

namespace ClusterTestPlugin;

/// <summary>
/// SE-3032 test seam (ghost_character_hits_scenario.py): every <c>MyCharacter.DoDamage</c> on a character this node
/// simulates, as the game got it and with the health it left, and the kills the factions were told of. A hit from a
/// ghost ends in the same call as one of this node, so the two can be compared record by record.
/// </summary>
internal static class CharacterDamageRoutes
{
    private static readonly List<object> Hits = new();
    private static readonly List<object> Kills = new();
    private static bool m_installed;
    private static bool m_heal;

    public static void Register()
    {
        // POST /character-damage-test?heal=true|false: starts recording from nothing, everybody at full health. The first
        // call lets characters take damage in a creative world. heal=true fills the health up before each call and
        // scales a call of more than 90 down to that, so nothing kills; `damage` stays what the game got.
        TestRoutes.Add(
            "POST",
            "/character-damage-test",
            context =>
            {
                bool heal = TestRoutes.Query(context, "heal", "true") == "true";
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        Install();
                        m_heal = heal;
                        Hits.Clear();
                        Kills.Clear();
                        foreach (MyCharacter body in MyEntities.GetEntities().OfType<MyCharacter>())
                            if (
                                !body.IsDead
                                && !GhostCharacters.IsGhost(body)
                                && body.StatComp?.Health is { } health
                            )
                                health.Value = health.MaxValue;
                        return new { heal };
                    })
                );
            }
        );
        // GET /character-damage-test -> {hits: [{victim, type, damage, attacker, by, ammo, applied, before, after}],
        // kills: [{victim, killer}]}: identities in kills, killer 0 for a kill by nobody known.
        TestRoutes.Add(
            "GET",
            "/character-damage-test",
            context =>
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        new { hits = Hits.ToArray(), kills = Kills.ToArray() }
                    )
                )
        );
        // POST /character-damage-test-join?factionId=&identityId=: a player joins a faction and is accepted.
        TestRoutes.Add(
            "POST",
            "/character-damage-test-join",
            context =>
            {
                long faction = TestRoutes.Long(context, "factionId");
                long identity = TestRoutes.Long(context, "identityId");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        new
                        {
                            asked = Change(
                                MyFactionStateChange.FactionMemberSendJoin,
                                faction,
                                identity
                            ),
                            accepted = Change(
                                MyFactionStateChange.FactionMemberAcceptJoin,
                                faction,
                                identity
                            ),
                        }
                    )
                );
            }
        );
        // POST /character-damage-test-friendly-fire?factionId=&on=true|false: the faction's switch, on this node only.
        TestRoutes.Add(
            "POST",
            "/character-damage-test-friendly-fire",
            context =>
            {
                long id = TestRoutes.Long(context, "factionId");
                bool on = TestRoutes.Query(context, "on", "true") == "true";
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        if (
                            MySession.Static.Factions.TryGetFactionById(id) is not MyFaction faction
                        )
                            throw new KeyNotFoundException("No faction " + id);
                        faction.EnableFriendlyFire = on;
                        return new { faction = faction.Tag, friendlyFire = on };
                    })
                );
            }
        );
    }

    private static bool Change(MyFactionStateChange change, long faction, long identity) =>
        JsonSerializer.Deserialize<bool>(
            GlobalStateChannel.SendCommand(
                "factions",
                FactionAuthorityCodec.Write(
                    new FactionAuthorityMessage
                    {
                        Operation = "StateChange",
                        IsLocallyInvoked = true,
                        StateChange = change,
                        First = faction,
                        Second = faction,
                        Third = identity,
                    }
                )
            )
        );

    private static void Install()
    {
        if (m_installed)
            return;
        m_installed = true;
        MyFakes.CHARACTER_CAN_DIE_EVEN_IN_CREATIVE_MODE = true;
        new Harmony("ClusterTestPlugin.CharacterDamage").Patch(
            AccessTools.Method(
                typeof(MyCharacter),
                nameof(MyCharacter.DoDamage),
                new[]
                {
                    typeof(float),
                    typeof(MyStringHash),
                    typeof(bool),
                    typeof(long),
                    typeof(MyStringHash?),
                }
            ),
            prefix: new HarmonyMethod(typeof(CharacterDamageRoutes), nameof(Before)),
            postfix: new HarmonyMethod(typeof(CharacterDamageRoutes), nameof(After))
        );
        MySession.Static.Factions.PlayerKilledByPlayer += (victim, killer) =>
            Kills.Add(new { victim, killer });
        MySession.Static.Factions.PlayerKilledByUnknown += victim =>
            Kills.Add(new { victim, killer = 0L });
    }

    private static void Before(
        MyCharacter __instance,
        float damage,
        out (float Health, float Damage) __state
    )
    {
        // The game changes its damage argument, so what it was called with is kept here.
        __state = (-1, damage);
        if (GhostCharacters.IsGhost(__instance) || __instance.StatComp?.Health is not { } health)
            return;
        if (m_heal && !__instance.IsDead)
        {
            health.Value = health.MaxValue;
            __instance.CharacterGeneralDamageModifier = damage > 90 ? 90 / damage : 1;
        }
        __state.Health = health.Value;
    }

    private static void After(
        MyCharacter __instance,
        (float Health, float Damage) __state,
        bool __result,
        MyStringHash damageType,
        long attackerId,
        MyStringHash? extraInfo
    )
    {
        if (__state.Health < 0)
            return;
        __instance.CharacterGeneralDamageModifier = 1;
        if (Hits.Count >= 2000)
            return;
        MyEntities.TryGetEntityById(attackerId, out var attacker);
        Hits.Add(
            new
            {
                victim = __instance.EntityId,
                type = damageType.String,
                damage = __state.Damage,
                attacker = attackerId,
                by = attacker?.GetType().Name,
                ammo = extraInfo?.String,
                applied = __result,
                before = __state.Health,
                after = __instance.StatComp.Health.Value,
                ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            }
        );
    }
}
