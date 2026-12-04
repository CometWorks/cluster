using System;
using System.Linq;
using System.Threading;
using HarmonyLib;
using Sandbox.Game.Contracts;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using Sandbox.ModAPI;

namespace ClusterTestPlugin;

/// <summary>SE-2209 bench routes: Fail of a mod contract, a faction (so Finish and Fail change reputation) and a hold
/// of the node's WA outbox, which delays its settlement until another node has settled the same contract.</summary>
internal static class ContractSettleRoutes
{
    public static void Register()
    {
        // POST /contract-test-fail-custom?contract= - a mod failing its contract (IMyContractSystem.TryFailCustomContract).
        TestRoutes.Add(
            "POST",
            "/contract-test-fail-custom",
            context =>
            {
                long contract = TestRoutes.Long(context, "contract");
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                        (object)
                            new
                            {
                                contract,
                                failed = MyAPIGateway.ContractSystem.TryFailCustomContract(
                                    contract
                                ),
                            }
                    )
                );
            }
        );
        // POST /contract-test-set-faction?contract=&reputation=&failReputation= - gives this node's active copy of the
        // contract the first NPC faction and reputation terms, as a station contract has. Returns the faction.
        TestRoutes.Add(
            "POST",
            "/contract-test-set-faction",
            context =>
            {
                long contract = TestRoutes.Long(context, "contract");
                int reputation = int.Parse(TestRoutes.Query(context, "reputation", "10")),
                    failReputation = int.Parse(TestRoutes.Query(context, "failReputation", "5"));
                TestRoutes.Json(
                    context,
                    200,
                    TestRoutes.OnGameThread(() =>
                    {
                        MyContract active = MySession
                            .Static.GetComponent<MySessionComponentContractSystem>()
                            .GetActiveContractById(contract);
                        if (active == null)
                            return (object)new { contract, faction = 0L };
                        long faction = MySession
                            .Static.Factions.Select(pair => pair.Value)
                            .Where(entry => entry.IsEveryoneNpc())
                            .OrderBy(entry => entry.FactionId)
                            .First()
                            .FactionId;
                        // Private setters on MyContract: set through the declaring type's PropertyInfo.
                        void Set(string name, object value) =>
                            AccessTools.Property(typeof(MyContract), name).SetValue(active, value);
                        Set("StartFaction", faction);
                        Set("RewardReputation", reputation);
                        Set("FailReputationPrice", failReputation);
                        return new { contract, faction };
                    })
                );
            }
        );
        // POST /test-wa-outbox-hold?ms= - the WA outbox's worker sleeps this long before its next item.
        TestRoutes.Add(
            "POST",
            "/test-wa-outbox-hold",
            context =>
            {
                int ms = int.Parse(TestRoutes.Query(context, "ms", "5000"));
                AccessTools
                    .Method(
                        AccessTools.TypeByName("ClusterPlugin.WaOutbox"),
                        "Enqueue",
                        new[] { typeof(string), typeof(Action) }
                    )
                    .Invoke(null, new object[] { "test-hold", (Action)(() => Thread.Sleep(ms)) });
                TestRoutes.Json(context, 200, new { ms });
            }
        );
    }
}
