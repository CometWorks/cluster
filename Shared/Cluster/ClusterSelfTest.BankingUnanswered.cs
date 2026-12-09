using System;
using System.Collections.Generic;

namespace ClusterPlugin;

internal static partial class ClusterSelfTest
{
    /// <summary>
    /// SE-2333: a blocking balance change or transfer the World Authority did not answer in time. Its caller was told it
    /// failed, so it must end with no effect: asked again under its id, undone if it applied. A fake WA keeps its results
    /// by operation id, as GlobalCommandLedger does. A late command is one the WA applied while the node heard nothing.
    /// </summary>
    private static void BankingUnanswered()
    {
        void Check(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException("banking-unanswered: " + message);
        }
        const long Owner = 1,
            Other = 2;
        var balances = new Dictionary<long, long>();
        var ledger = new Dictionary<Guid, bool>();
        Guid flaky = Guid.Empty;
        int calls = 0;
        BankingAuthorityResult Command(BankingAuthorityRequest request, Guid operation)
        {
            calls++;
            if (!ledger.TryGetValue(operation, out bool applied))
            {
                long from = request.OwnerId;
                long delta = request.Kind == "Transfer" ? -request.Amount : request.Amount;
                applied = balances[from] + delta >= 0;
                if (applied)
                {
                    balances[from] += delta;
                    if (request.Kind == "Transfer")
                        balances[request.ToId] += request.Amount;
                }
                ledger[operation] = applied;
            }
            if (operation == flaky)
            {
                flaky = Guid.Empty;
                throw new TimeoutException("World Authority command timed out");
            }
            return new BankingAuthorityResult(applied);
        }
        (long, long) Settle(
            long start,
            BankingAuthorityRequest request,
            bool late,
            bool lostAgain = false
        )
        {
            balances[Owner] = start;
            balances[Other] = 0;
            ledger.Clear();
            Guid operation = Guid.NewGuid(),
                undo = Guid.NewGuid();
            if (late)
                Command(request, operation);
            calls = 0;
            if (lostAgain)
                flaky = operation;
            StorePaymentJournal.SettleUnansweredNow(Command, operation, undo, request);
            Check(
                balances[Owner] + balances[Other] == start,
                "the money adds up: " + balances[Owner] + " + " + balances[Other] + " of " + start
            );
            return (balances[Owner], balances[Other]);
        }
        var debit = new BankingAuthorityRequest("Change", Owner, -300);
        var credit = new BankingAuthorityRequest("Change", Owner, 300);
        var transfer = new BankingAuthorityRequest("Transfer", Owner, 300, Other);

        Check(
            Settle(1000, debit, late: true) == (1000, 0) && calls == 2,
            "a debit applied late is undone once (the MainLateDebit trace): " + calls + " calls"
        );
        Check(
            Settle(1000, debit, late: false) == (1000, 0),
            "a debit that never arrived applies on the retry and is undone"
        );
        Check(
            Settle(100, debit, late: false) == (100, 0) && calls == 1,
            "a debit refused on the retry needs no undo: " + calls + " calls"
        );
        Check(
            Settle(1000, credit, late: true) == (1000, 0),
            "a credit applied late is taken back, not paid twice"
        );
        Check(
            Settle(1000, transfer, late: true) == (1000, 0),
            "a transfer applied late goes back to its sender"
        );
        Check(
            Settle(1000, debit, late: true, lostAgain: true) == (1000, 0) && calls == 3,
            "a debit whose answer is lost again is asked until the WA answers: " + calls + " calls"
        );
    }
}
