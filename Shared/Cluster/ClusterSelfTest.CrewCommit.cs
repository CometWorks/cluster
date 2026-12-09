using System;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// SE-2237: a crew handover whose target adopted some riders and whose gateway dropped the rest (a client that
    /// crashed or was never ready) commits on the target; the gateway names the dropped ones in the commit.
    private static void CrewCommitRules() => ClusterControlServer.CrewCommitRules();
}

internal sealed partial class ClusterControlServer
{
    /// <summary>
    /// SE-2237, node self-test "crew-commit": the commit readiness of a real <see cref="Transfer"/> with a crew. The
    /// commit waits for every rider the gateway did not drop; it never treats a rider as dropped that the gateway did
    /// not name; naming is idempotent; and a crew none of which was adopted is not committed (the gateway rolls it back).
    /// No game state: the transfer is not registered anywhere.
    /// </summary>
    internal static void CrewCommitRules()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("crew-commit: " + message);
        }
        Transfer Crew(int riders)
        {
            Transfer transfer = new Transfer(Guid.NewGuid(), 7_237_000, 3) { Imported = true };
            transfer.Clients = new ulong[riders];
            for (int i = 0; i < riders; i++)
            {
                transfer.Clients[i] = 7_237_000_100 + (ulong)i;
                transfer.ClientStates[transfer.Clients[i]] = "view-" + i;
            }
            return transfer;
        }
        void Adopt(Transfer transfer, int rider) =>
            transfer.AdoptCounts[transfer.Clients[rider]] = 3;

        foreach (int riders in new[] { 2, 4 })
        {
            // One rider was never adopted (its game crashed): not ready until the gateway names it.
            Transfer one = Crew(riders);
            for (int i = 0; i < riders; i++)
                if (i != 1)
                    Adopt(one, i);
            Check(
                !one.Adopted,
                riders + " riders: ready to commit with a rider neither adopted nor dropped"
            );
            Check(
                one.Drop(new[] { 7_237_999_999UL }) == 0,
                riders + " riders: dropped a client it does not carry"
            );
            Check(!one.Adopted, riders + " riders: an unknown name settled the missing rider");
            Check(
                one.Drop(new[] { one.Clients[1] }) == 1,
                riders + " riders: the named rider was not dropped"
            );
            Check(
                one.Adopted,
                riders + " riders: not ready to commit after the gateway dropped the missing rider"
            );
            Check(
                one.Drop(new[] { one.Clients[1] }) == 0,
                riders + " riders: a retried commit dropped it again"
            );
            Check(one.Adopted, riders + " riders: a retried commit changed the readiness");
            Check(
                !one.ClientStates.ContainsKey(one.Clients[1])
                    && one.ClientStates.ContainsKey(one.Clients[0]),
                riders
                    + " riders: the dropped rider's pending view was kept, or an adopted one's was removed"
            );

            // Every rider dropped after the first adoption: the grid has moved and one rider's view is here, commit.
            Transfer late = Crew(riders);
            Adopt(late, 0);
            late.Drop(late.Clients);
            Check(
                late.Adopted,
                riders + " riders: a crew with an adopted rider, all dropped later, does not commit"
            );
            Check(
                late.ClientStates.ContainsKey(late.Clients[0]),
                riders + " riders: dropping an adopted rider removed its adopted view"
            );

            // Nobody adopted: never committed, whatever is named (the gateway rolls the handover back).
            Transfer none = Crew(riders);
            none.Drop(none.Clients);
            Check(
                !none.Adopted,
                riders + " riders: a crew nobody of which was adopted is ready to commit"
            );
        }
    }
}
