using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Sandbox.Game.Contracts;
using Sandbox.Game.SessionComponents;

namespace ClusterPlugin;

/// <summary>
/// SE-2334: the blocking Finish and Fail of a regular node survive a crash of the node.
/// <para>
/// The World Authority lets go of a contract when it admits the settlement, and the transition that pays the reward and
/// returns the collateral runs on the node only after the answer, which waits for a global save. A node that died in
/// between kept the settlement only in memory, so nobody paid. Now the node journals the settlement (operation, request
/// and the contract's builder) before it asks, and closes the entry when the transition has ended or the World Authority
/// refused it. After a restart an open entry goes back to <see cref="UnansweredSettlements"/> with its contract, and
/// <see cref="RetryUnanswered"/> runs the transition again under the same operation: the World Authority's command
/// ledger answers what it decided.
/// </para>
/// <para>
/// The commands the transition sends (its balance changes, reputation) get operation ids derived from the settlement's
/// operation and their place among the transition's commands of the same subsystem (the World Authority's command
/// ledger keys results by subsystem and id). A transition replayed after a crash in its middle sends the same commands
/// in the same order, so the legs that already applied are answered from the ledger instead of paying twice.
/// </para>
/// </summary>
internal static partial class ContractLedger
{
    private sealed class SettleScope(long contractId, Guid operation)
    {
        public readonly long ContractId = contractId;
        public readonly Guid Operation = operation;
        public readonly Dictionary<string, int> Commands = new();
    }

    /// <summary>The admitted settlement whose transition runs on this thread; set by TrySettle, ended by the finalizer.</summary>
    [ThreadStatic]
    private static SettleScope t_settle;

    /// <summary>True while an admitted settlement's transition runs on this thread.</summary>
    internal static bool InSettlement => t_settle != null;

    /// <summary>
    /// The operation id of a World Authority command that names none: a new one, or inside an admitted transition the
    /// settlement's operation with the command's index in its subsystem mixed in.
    /// </summary>
    internal static Guid NextCommandOperation(string subsystem)
    {
        SettleScope scope = t_settle;
        if (scope == null)
            return Guid.NewGuid();
        scope.Commands.TryGetValue(subsystem, out int sent);
        scope.Commands[subsystem] = ++sent;
        return LegOperation(scope.Operation, sent);
    }

    internal static Guid LegOperation(Guid settlement, int leg)
    {
        byte[] bytes = settlement.ToByteArray();
        for (int i = 0; i < 4; i++)
            bytes[i] ^= (byte)(leg >> (8 * i));
        bytes[15] ^= 0x5A; // never the settlement's own id, not even for leg 0
        return new Guid(bytes);
    }

    /// <summary>What <see cref="SettleBegin"/> saves of an enclosing transition: its blocking scope and its async gate.</summary>
    private sealed record SettleState(SettleScope Scope, object Gate);

    /// <summary>
    /// Prefix of Finish/Fail. A settlement takes one of two paths: the blocking one journals here (SE-2334), the async
    /// one gates the transition's legs (SE-2209, <see cref="TrySettleAsync"/>). The state of an enclosing transition of
    /// either kind is put back by <see cref="SettleEnd"/>.
    /// </summary>
    private static object SettleBegin() => new SettleState(t_settle, SettleGateBegin());

    private static void SettleEnd(object state, Exception exception)
    {
        var saved = state as SettleState;
        try
        {
            SettleJournalEnd(saved?.Scope, exception);
        }
        finally
        {
            SettleGateEnd(saved?.Gate);
        }
    }

    /// <summary>
    /// A blocking transition that ended closes its journal entry. One that threw keeps it, and the next start of the
    /// node replays it with the same leg ids.
    /// </summary>
    private static void SettleJournalEnd(SettleScope previous, Exception exception)
    {
        SettleScope scope = t_settle;
        t_settle = previous;
        if (scope == null || ReferenceEquals(scope, previous))
            return;
        if (exception != null)
        {
            Console.WriteLine(
                "[ClusterPlugin] contract_settle_transition_failed id="
                    + scope.ContractId
                    + " operation="
                    + scope.Operation
                    + " legs="
                    + scope.Commands.Values.Sum()
                    + " error="
                    + exception.Message
                    + " (journaled, replayed at the next start)"
            );
            return;
        }
        EndSettlement(scope.Operation, scope.ContractId);
    }

    /// <summary>
    /// StorePaymentJournal.Reconcile: a settlement journaled before this process started and never closed. Asked again
    /// from <see cref="RetryUnanswered"/>, which brings the contract back from its builder if no replica holds it.
    /// </summary>
    internal static void RestoreSettlement(Guid operation, string payload, string contract)
    {
        Request request =
            JsonSerializer.Deserialize<Request>(payload)
            ?? throw new InvalidOperationException("Invalid journaled contract settlement");
        lock (Sync)
            UnansweredSettlements[request.ContractId] = new Unanswered(
                request.Kind,
                operation,
                payload,
                request.PunishOwner,
                contract
            );
        m_nextUnansweredRetry = 0;
        Console.WriteLine(
            "[ClusterPlugin] contract_settle_restored id="
                + request.ContractId
                + " kind="
                + request.Kind
                + " operation="
                + operation
        );
    }

    /// <summary>The journaled builder of an unanswered settlement, back in the contract system as Active.</summary>
    private static MyContract Reinstall(
        MySessionComponentContractSystem system,
        Unanswered unanswered
    )
    {
        var builder = Parse(unanswered.Contract).SingleOrDefault();
        if (builder == null)
            return null;
        if (system.m_activeContracts.ContainsKey(builder.Id))
            system.RemoveActiveContract(builder.Id);
        MyContract contract = MyContractFactory.CreateInstance(builder);
        system.AddContract(contract);
        Console.WriteLine(
            "[ClusterPlugin] contract_settle_reinstalled id="
                + builder.Id
                + " kind="
                + unanswered.Kind
                + " operation="
                + unanswered.Operation
        );
        return contract;
    }
}
