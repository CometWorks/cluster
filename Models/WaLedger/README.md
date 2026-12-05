# WaLedger model

Two modules about what the World Authority (WA) arbitrates for the nodes:

- `WaLedger.tla`: money. One payer account and one payee, the WA's banking handler behind its
  command ledger and write-ahead journal, and the three ways a node debits: the blocking balance
  change of `main`, the reserve-first store saga, and the replica approval with a background
  settlement and clawback (store trades since SE-1525, every balance change with
  `wa.asyncCommands`, SE-2193).
- `WaContracts.tla`: one contract. Its acceptance through the non-player path, its Finish or Fail,
  and the reward payment, as the blocking calls of `main` and as outbox commands (SE-2201, SE-2209).

`Mode = "Sync"` is `main` (cluster 0.3.47, `12466a7`). `Mode = "Async"` is the multi-region
integration branch `se-2189-multi-region-integration` (`d9593e9`) with its default
`wa.asyncCommands=true`.

Left to other models: the WA's lease, generation and fencing (Models 2), the global save catalog
(Models 3), the region link (Models 7).

## Sources

- `clustering-plan/Plan/WorldAuthority.md` §2 (request and success), §6.1 to §6.3 (banking, store
  saga, contracts), §9 and §10 (global save, failure model).
- `Plan/MultiRegion.md` §8, on `se-2191-multi-region-design` until clustering-plan PR 15 merges.
- `Plan/Persistence.md` §8.3 (anomaly windows).
- Code: `Shared/Cluster/Patches/MyBankingSystemPatch.cs`, `MyStoreBlockPatch.cs`,
  `StorePaymentJournal.cs`, `StorePaymentHolds.cs`, `WaOutbox.cs`, `GlobalStateChannel.cs`,
  `GlobalCommandLedger.cs`, `GlobalCommandJournal.cs`, `ContractLedger.cs`,
  `ContractLedger.SettleAsync.cs`.

Where the documents and the code differ (the models follow the code):

| Topic | Document | Code |
| --- | --- | --- |
| Banking on a node | WorldAuthority §6.1: strictly WA-ordered, "nodes never mutate a balance locally" | Since SE-1525 a store trade is approved against the node's replica and settled afterwards; with `wa.asyncCommands` every balance change is. A late refusal becomes store debt (`Collect`) |
| Store saga | §6.2: debit, wait, inventory, compensating `Credit` with the same `txnId` | The wait happens only when the replica does not cover the price or `store.asyncPayments` is off. Three operation ids per payment (reserve, refund, credit), not one `txnId`. The refund id doubles as the clawback id |
| Unanswered call | §10: P2 operations "fail fast" while the WA is down | A store reserve without an answer is asked again in the background and refunded if it applied (SE-1226). A plain balance change on `main` just throws (finding F1) |
| Account leases | MultiRegion §8, table: the WA leases an account to one node | Not built. §8 "As built" says so: replica approval and clawback instead |
| WA durability | §10: acknowledged mutations may roll back to the last global save | Banking answers wait for a journal append in the Registry (#1318) and a replacement replays the journal; contract answers wait for a global save (#1270). Only a fail-open answer (1.5 s without the Registry's acknowledgment) can be lost |
| Contracts | §6.3: the lifecycle runs on the WA, which is "the only one that pays out" | The WA arbitrates acceptance and the terminal transition; vanilla's transition and its payments run on the node that asked (findings F3, F4) |
| Node outbox | §10: P1 mutations queue in a bounded per-node outbox while the WA is down | `main` has no outbox for banking. `WaOutbox` (integration) is unbounded, in memory, with store payments in their own journal and the rest journaled only at a stop (SE-2236) |

## Command flows as built

| Command | Decided by | Operation id | Journaled | Answer and retry | Before the answer |
| --- | --- | --- | --- | --- | --- |
| Balance change, `main` | WA | new per call | WA journal only | 5 s, then `TimeoutException`; never resent | nothing; a yes is applied to the replica |
| Balance change, async | node's replica less its holds; WA settles | reserve, refund (also clawback), credit | node: `store-payments.jsonl` "async" entry; WA journal | outbox, resent under the same id until answered | replica changed, pending delta; a refused debit is collected, the rest booked as store debt |
| Transfer, async | replica; WA settles as one `Transfer` | one | same | same | both replica accounts changed; a refusal is taken back by the next snapshot (not modeled) |
| Store trade (SE-1525, both branches) | replica less holds | reserve, refund, credit | "async" entry at the trade's commit | same | goods moved, hold on the replica; clawback on refusal, payee still paid |
| Store saga (replica short, or `store.asyncPayments=false`) | WA | reserve, refund, credit | "reserve" before the call, "commit" before the credit | reserve: 5 s, then asked again in the background and refunded if it applied; credit and refund: until answered | nothing |
| Contract accept, `main` | WA | acceptance operation | none on the node | twice 5 s, then refused and a `Withdraw` | nothing |
| Contract accept, async (SE-2201) | node says yes unless it knows the contract settled | same | none (stop journal only) | outbox until answered | active copy, deposit taken; a refusal brings the offer and the deposit back |
| Finish or Fail, `main` | WA | one per settlement | memory (`UnansweredSettlements`) | asked again every 15 s until answered | nothing; the transition and its payments run after a yes |
| Finish or Fail, async (SE-2209) | node predicts, WA admits | one per settlement | "settle" entry, and each banking leg with the settlement's operation | outbox until answered | transition ran locally; its legs wait for the admission and are skipped on a refusal |

## Actors and state

`WaLedger.tla`:

| Model | Meaning | Document | Code |
| --- | --- | --- | --- |
| `wa.bal`, `wa.payee`, `wa.debt` | The payer's and the payee's balance and the payer's store debt at the WA | WorldAuthority §6.1 | `MyBankingSystem` on the WA, `StoreDebt` |
| `wa.led` | Result kept per operation id | §6.2 (`txnId`) | `GlobalCommandLedger.Results` |
| `waSave` | Newest recoverable global save | §9 | `WorldAuthorityPersistence`, `GlobalCommandLedger.TryCapture` and `Restore` |
| `journal` | Journaled commands since that save, in the Registry | none | `GlobalCommandJournal` |
| `ver` | Banking version (generation and mutation count) | none | `MyBankingSystemPatch.Version` |
| `msgs`, `resp` | Commands to the WA and its answers, never removed | §2, §10 | `GlobalStateChannel` `Command` and `Response` envelopes |
| `kind`, `st` | What a payment is and whether its game-thread call waits | | |
| `jr` | The payment's journal entry on the node: reserve, commit, async, closed | none | `StorePaymentJournal` (`store-payments.jsonl`) |
| `q` | The node's outbox with the answers each entry has | §10 (outbox) | `WaOutbox.Queue`, `StorePaymentJournal.Work` |
| `rep`, `snapBal`, `applied` | Replica balance, last snapshot's balance and version | §6.1 (replicas) | `MyBankingSystem` on the node, `SnapshotBalances`, `AppliedVersion` |
| `pend`, `held`, `rel` | Pending delta, store holds, releases waiting for a snapshot | MultiRegion §8 | `MyBankingSystemPatch.Pending`, `StorePaymentHolds.Held`, `Released` and `Settled` |
| `reported` | History: what the caller was told | | |

`WaContracts.tla`:

| Model | Meaning | Document | Code |
| --- | --- | --- | --- |
| `wa.c`, `wa.acc` | The contract at the WA (offer, active, settled) and its acceptor | WorldAuthority §6.3 | the WA's `MySessionComponentContractSystem`, `ContractLedger.Accepted`, `SettledIds` |
| `wa.led`, `waSave` | Contract results in the command ledger; the global save | §9 | `GlobalCommandLedger`, durable handlers |
| `paid` | Reward payments applied by the WA's banking | §6.3 | banking `Change` behind the settlement |
| `loc`, `cown` | A node's copy of the contract and the owner it names | §6.3 | the node's contract system, `ContractLedger.Apply` |
| `jr` | The node's journaled settlement with its reward leg | none | "settle" entry and `SettleOperation` of the legs |
| `q` | Outbox entries: an acceptance, a settlement with the answers it has | MultiRegion §8 | `WaOutbox`, `ContractLedger.SettleGate` |
| `claim`, `owner`, `reported` | History | | |

## Actions

`WaLedger.tla`:

| Action | Meaning | Document | Code |
| --- | --- | --- | --- |
| `WaHandle` | Runs a command once under its id, journals it, answers; `failOpen`: answers without the append | §2, §10 | `GlobalStateChannel.ReceiveAtAuthority`, `GlobalCommandLedger.Execute`, `MyBankingSystemPatch.HandleCommand`, `GlobalCommandJournal.Append`, `ReleaseHeldResponses` |
| `WaSave` | A global save is registered | §9 | `WorldAuthorityPersistence`, `GlobalCommandLedger.MarkDurable` |
| `WaCrash` | The WA dies; the replacement restores the save and replays the journal | §10 | `GlobalCommandLedger.Restore`, `GlobalCommandJournal.LoadForReplay` and `ReplayRestored` |
| `StartChangeSync`, `SyncChangeAnswer`, `SyncChangeTimeout` | Blocking balance change | §6.1 | `ChangeBalancePrefix`, `GlobalStateChannel.SendCommandCore` |
| `StartChangeAsync` | Replica approval of a balance change | MultiRegion §8 | `MyBankingSystemPatch.ChangeAsync`, `StorePaymentJournal.SettleBanking` |
| `StartTrade` | Replica approval of a store trade | none | `StorePaymentHolds.TryHold`, `StorePaymentScope.CommitAsync` |
| `StartSaga`, `SagaAnswer`, `SagaTimeout` | Reserve-first store payment | §6.2 | `StorePaymentScope` (constructor, `Commit`, `Dispose`), `StorePaymentJournal.Reserve`, `Commit`, `Abandon` |
| `WorkerSend`, `WorkerAnswer`, `WorkerDone` | The outbox settles one entry leg by leg and closes it | §10 | `WaOutbox.Loop`, `StorePaymentJournal.Settle`, `SettleAsync`, `Answer`, `Close` |
| `WorkerRotate` | Variant: several entries in flight | SE-2204 | not built |
| `NodeRefresh` | A snapshot arrives; releases end | §2 | `MyBankingSystemPatch.ApplySnapshot`, `ReleasePending`, `StorePaymentHolds.Update` |
| `NodeCrash`, `NodeRestart` | Process crash; restart with the open journal entries back in the outbox | §10 | `StorePaymentJournal.Reconcile` |

`WaContracts.tla`:

| Action | Meaning | Document | Code |
| --- | --- | --- | --- |
| `WaContract` | Accept, Withdraw or Settle at the WA, once per operation | §6.3 | `ContractLedger.HandleCommand`, `AcceptHere`, `WithdrawHere`, `Settle` |
| `WaSave` | A global save; held contract answers go out | §9 | `GlobalStateChannel.HeldResponses` (#1270) |
| `WaPay` | The reward credit | §6.3 | banking `Change` (see `WaLedger.tla`) |
| `WaSweep` | The WA fails a timed-out contract itself | §6.3 | `TrySettle` on the WA (`ranHere`) |
| `WaCrash` | Replacement restores the save | §10 | |
| `AcceptSync`, `AcceptAnswer`, `AcceptTimeout` | Blocking acceptance, `Withdraw` after no answer | §6.3 | `ContractLedger.Accept`, `Send` |
| `AcceptAsync`, `WorkerAccepted` | Optimistic acceptance, taken back on a refusal | MultiRegion §8 | `ContractLedger.AcceptAsync`, `AcceptRefused` |
| `SettleSync`, `SettleAnswer` | Blocking Finish or Fail | §6.3 | `ContractLedger.TrySettle`, `RetryUnanswered` |
| `SettleAsync`, `WorkerSend`, `WorkerAnswer`, `WorkerDone` | Finish or Fail on the outbox with gated legs | MultiRegion §8 | `ContractLedger.TrySettleAsync`, `SettleGate.Guard`, `SettleAdmitted`, `SettleEnd` |
| `NodeRefresh` | The published ledger arrives | §6.3 | `ContractLedger.Apply` |
| `NodeCrash`, `NodeRestart` | Crash; restart with a journaled settlement back in the outbox | §10 | `StorePaymentJournal.Reconcile`, `ContractLedger.RestoreSettleGate` |

## Simplifications and assumptions

- One payer, one payee, one price. Credits never fail (the payee's account exists), so the
  refund after a refused credit is not modeled. Transfers, account creation and removal, factions,
  identities, reputation, ship storage and respawn arbitration (WorldAuthority §11) are not modeled.
- Goods are not modeled. Whether the inventory leg of a saga worked is a nondeterministic choice,
  and a partition rollback changes nothing the money protocol reads.
- A command is handled, journaled and answered in one step. The orders the code allows in between
  (applied but not appended, appended but not answered) end in states the model has: not handled,
  or handled with the answer still to be taken.
- A WA crash and the start of its replacement are one step. A fenced old WA that still runs is
  Models 2's subject.
- Snapshots are applied in order (they carry a sequence number); a node applies the WA's current
  one or none. A release waits for the version current when its payment was closed, which is the
  payment's own version or a later one.
- The 60 s after which a release ends without its snapshot (`PendingStaleMilliseconds`) and the
  4096 results the command ledger keeps are not modeled.
- A restarted node rebuilds its outbox from the store payment journal in payment order. The code
  queues reserve entries before async entries; with one account the order does not matter.
- The stop journal of the outbox (SE-2236, `wa-outbox.jsonl`) is not modeled: a node crash loses
  queued commands that are not store payments. In the contracts model that is the acceptance.
- Contracts: one contract; a node stands for one player; only the non-player acceptance (the
  player path with its reservation is not modeled); a settlement and its reward leg are journaled
  in one step (the code writes two lines within one call); reputation and deposits are not modeled.
- Account leases are not modeled. They were not built, and MultiRegion §8 gives no grant and revoke
  protocol to check. For leases to make S4 hold, a lease needs one holder at a time, a revoke that
  waits until the holder's journal reached the WA, and no new grant while a crashed holder's
  journal is not replayed.

Non-goal: the goods-versus-money window of Persistence §8.3. A partition that rolls back keeps or
loses goods whose payment the WA kept; `txnId` idempotence protects against replay, not rollback.
The models promise nothing there.

## Properties

`WaLedger.tla`:

| | Property | Promise |
| --- | --- | --- |
| | `TypeOK` | |
| S1 | `NonNegative` | No balance and no debt below zero |
| S2 | `LedgerBalanced` | The balances are what the recorded operations add up to; each operation id moves money once |
| S3 | `ChargedOnce` | A payment is charged once at most |
| S4 | `OneWinner` | Callers are told yes for no more than the account held |
| S5 | `SettledIsCharged` | A payment told yes and settled is charged in full, as balance or debt, and a trade's payee is paid |
| S6 | `RefusedIsFree` | A payment told no (or an exception) and settled took nothing |
| S7 | `NoDebt` | No store debt. Violated by design in every clawback; its configuration records the trace |
| L1 | `Settles` | Every journaled payment is closed in the end |
| L2 | `Converges` | In the end every replica shows the WA's balance with nothing pending or held |

`WaContracts.tla`:

| | Property | Promise |
| --- | --- | --- |
| | `TypeOK` | |
| C1 | `OneAcceptor` | One player at most is told the contract is theirs |
| C2 | `SettledOnce` | One Finish or Fail at most is admitted |
| C3 | `PaidOnce`, `PaidIsAdmitted` | The reward is paid once at most, only behind an admitted Finish |
| C4 | `SettledByAcceptor` | A settlement is admitted only from a copy that names the WA's acceptor |
| L1 | `AdmittedIsPaid` | An admitted Finish is paid in the end |
| L2 | `Agrees` | In the end every node's copy is what the WA's ledger says |
| L3 | `NoOrphan` | In the end the WA holds the contract only for a player who was told yes |

## Runs

On sirius (Linux), 8 workers, 8 GB heap, 2026-12-05. Every configuration has 2 nodes. `WaLedger.tla`
runs have one payment per node, `Start = 5` and `Price = 3` unless noted. "nc", "wc": node and WA
crashes allowed. The CI set of both modules takes about 80 s here. A run that expects a violation
stops at the first counterexample, so its state counts change a little from run to run.

| Configuration | Constants | Expectation | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- |
| `Main.cfg` | Sync, Change and Saga, 1 nc, 1 wc | S1 to S6 hold | 1,143,887, 132,320 | 2 s |
| `MainSagaTimeout.cfg` | Sync, Saga, 1 nc, 1 wc, 1 timeout | S1 to S6 hold | 1,943,448, 215,929 | 3 s |
| `MainLateDebit.cfg` | Sync, Change, 1 timeout | S6 violated (F1) | 88, 45 | 1 s |
| `MainTradeTwoWinners.cfg` | Sync, Trade | S4 violated (by design, SE-1525) | 6, 3 | 1 s |
| `AsyncTwoWinners.cfg` | Async, Change | S4 violated (by design, SE-2223) | 6, 3 | 1 s |
| `AsyncClawback.cfg` | Async, Change | S7 violated (the clawback trace) | 1,007, 203 | 1 s |
| `Async.cfg` | Async, Change and Trade, 1 nc, 1 wc | S1, S2, S3, S5, S6 hold | 3,818,328, 377,731 | 5 s |
| `AsyncFailOpenLost.cfg` | Async, Change, 1 wc, 1 fail-open answer | S5 violated (F2, accepted) | 1,406, 499 | 1 s |
| `AsyncReplayDiverges.cfg` | same | S2 violated (F2) | 2,943, 867 | 1 s |
| `MainLive.cfg` | Sync, Change and Saga, 1 nc, 1 timeout | L1, L2 hold | 1,165,245, 136,488 | 15 s |
| `AsyncLive.cfg` | Async, Change and Trade, 1 nc | L1, L2 hold | 1,865,155, 188,830 | 24 s |
| `MainLiveWaCrash.cfg` (manual) | `MainLive.cfg` with 1 wc | L1, L2 hold | 4,931,169, 562,850 | 62 s |
| `AsyncLiveWaCrash.cfg` (manual) | `AsyncLive.cfg` with 1 wc | L1, L2 hold | 7,636,483, 755,432 | 95 s |
| `AsyncPipelined.cfg` (manual) | Async, Change, 2 payments per node, `Start = 7`, pipelined, no crash | S1, S2, S3, S5, S6 hold | 42,164,699, 3,247,504 | 63 s |
| `ContractsMain.cfg` | Sync, offer on both nodes, WA sweep, 1 nc, 1 wc, 1 timeout | C1, C2, C3 hold | 4,784,951, 1,518,946 | 7 s |
| `ContractsMainWrongSettler.cfg` | same | C4 violated (F4) | 60,328, 24,547 | 1 s |
| `ContractsMainLostReward.cfg` | Sync, starts accepted, 1 nc | L1 violated (F3) | 1,923, 824 | 1 s |
| `ContractsMainLateAccept.cfg` | Sync, offer, 1 timeout | L3 violated (not filed) | 18,189, 7,358 | 1 s |
| `ContractsMainFixed.cfg` | `ContractsMain.cfg` with both fixes | C1 to C4 hold | 4,549,893, 1,441,306 | 5 s |
| `ContractsMainLive.cfg` | Sync, offer, WA sweep, 1 wc | L1, L2, L3 hold | 11,797, 5,080 | 1 s |
| `ContractsMainFixedLive.cfg` | Sync, starts accepted, WA sweep, 1 nc, 1 wc, both fixes | L1, L2 hold | 18,685, 7,256 | 2 s |
| `ContractsAsync.cfg` | Async, offer, WA sweep, 1 nc, 1 wc | C2, C3 hold | 704,077, 235,372 | 1 s |
| `ContractsAsyncTwoAcceptors.cfg` | Async, offer | C1 violated (by design, SE-2201) | 26, 21 | 1 s |
| `ContractsAsyncWrongSettler.cfg` | Async, offer | C4 violated (F4) | 2,050, 940 | 1 s |
| `ContractsAsyncFixed.cfg` | `ContractsAsync.cfg` with `SettleByOwner` | C2, C3, C4 hold | 644,323, 211,212 | 1 s |
| `ContractsAsyncLive.cfg` | Async, offer, WA sweep, 1 nc, `SettleByOwner` | L1, L2 hold | 152,397, 53,664 | 4 s |

`AsyncPipelined.cfg` with store trades and a node crash added did not finish in 10 minutes (over
45 million distinct states), so the pipelined check covers balance changes without crashes only.

Switches: `SettleJournal` and `SettleByOwner` in `WaContracts.tla` are the proposed fixes of F3 and
F4 (`FALSE` is the code). `Pipelined` in `WaLedger.tla` is SE-2204, which is not built.

## Findings

**[SE-2223](https://tasks.cometworks.se/tasks/SE-2223), two winners for concurrent cross-node debits.** Allowed by the asynchronous protocol as
built, not an implementation fault. `AsyncTwoWinners.cfg`: both nodes approve the debit against
their replicas in two steps and both callers are told yes (S4). `AsyncClawback.cfg` continues: the
WA admits one reserve, refuses the other, and the `Collect` takes what is left and books the rest
as debt. With `Start = 5` and `Price = 3` that is 2 collected and 1 owed; the P2-WA-00 log of the
integration run shows the same with 100 and 60: `reserved=True` on one node and
`reserved=False ... clawback=True collected=40 debt=20` on the other. S1, S2, S3, S5 and S6 hold
in `Async.cfg`: no money is created, and both debits are charged. `main` gives one winner for
plain balance changes (`Main.cfg`), and two for store trades since SE-1525
(`MainTradeTwoWinners.cfg`): SE-2193 extended that rule to every balance change. The account
leases of MultiRegion §8 would have kept one winner and were not built.

**F1, a blocking balance change that times out can still apply (`main`).** `MainLateDebit.cfg`,
S6. The caller gets a `TimeoutException`, the WA applies the debit later. Real on `main`:
`ChangeBalancePrefix` sends once under a new id. SE-1226 fixed this for store payments only
(`MainSagaTimeout.cfg` passes). Gone with `wa.asyncCommands`. Ticket [SE-2333](https://tasks.cometworks.se/tasks/SE-2333).

**F2, a fail-open answer followed by a WA crash.** Known and accepted in the code
(`GlobalCommandJournal`: "an effect the WA applied but the node never heard of is worse than the
rare WA death the journal covers"). `AsyncFailOpenLost.cfg`, S5: the payment was told yes, closed
on the node, and the replacement WA does not know it. `AsyncReplayDiverges.cfg`, S2: the replay
runs a later command's handler on a balance that misses the lost debit, so a debit recorded as
refused applies, and the ledger keeps the recorded "no". In that trace the sum still comes out
(the replayed debit stands in for the lost one); the WA logs `replay_diverged`. No ticket; noted
on [SE-2212](https://tasks.cometworks.se/tasks/SE-2212), which is about that counter.

**F3, a node crash after the WA admitted a Finish loses the reward (`main`).**
`ContractsMainLostReward.cfg`, L1. The WA settles and forgets the contract; the transition that
pays runs on the node after the answer, which waits for a global save. Real on `main` by reading
`TrySettle` and `Settle`. With SE-2209 the settlement and its legs are journaled before the WA is
asked. Proposed fix `SettleJournal`. Ticket [SE-2334](https://tasks.cometworks.se/tasks/SE-2334).

**F4, the WA admits a settlement from a copy that names another owner.**
`ContractsAsyncWrongSettler.cfg` and `ContractsMainWrongSettler.cfg`, C4. A node whose optimistic
acceptance lost can finish or fail the winner's contract and be paid for it; on `main` the same
through a replica that still shows an acceptance the WA lost in a crash. Real by reading `Settle`,
rare: it needs the same offer on two nodes or a stale copy. Proposed fix `SettleByOwner`.
Ticket [SE-2335](https://tasks.cometworks.se/tasks/SE-2335).

**Not filed: an Accept handled after its Withdraw.** `ContractsMainLateAccept.cfg`, L3. After two
unanswered attempts the node refuses the activation and sends a `Withdraw`. If the WA handles the
`Withdraw` first, the acceptance that arrives later stays, for a player whose node said no. The
model's messages can be reordered freely; whether a frame can be delivered after one sent 10 s
later is a question for the link model (Models 7). The reservation path has an expiry for this
(`contracts.reservationSeconds`), the non-player path has none.

**By design: two acceptors in async mode.** `ContractsAsyncTwoAcceptors.cfg`, C1. SE-2201 answers
yes at once; the loser's acceptance is taken back a round trip later (`ContractsAsyncLive.cfg`, L2).

**SE-2204, pipelined outbox.** `AsyncPipelined.cfg` lets the worker take queued payments in any
order, with two payments per node. S1, S2, S3, S5 and S6 hold: no property needs one payment
settled before the next of the same account. The contract legs are ordered by the settlement's
answer (`SettleGate.Guard`), not by the queue, so a pipelined outbox must keep that guard.
