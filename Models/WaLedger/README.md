# WaLedger model

[Maintenance](../Maintenance/README.md) models the planned pause around WA and Gateway swaps.
It covers game-thread acknowledgments, the restart marker and the conditions for resuming play.

Five modules about what the World Authority (WA) arbitrates for the nodes and sends them:

- `WaLedger.tla`: money. One payer account and one payee, the WA's banking handler behind its
  command ledger and write-ahead journal, and the three ways a node debits: the blocking balance
  change of `main`, the reserve-first store saga, and the replica approval with a background
  settlement and clawback (store trades since SE-1525, every balance change with
  `wa.asyncCommands`, SE-2193).
- `WaZones.tla` covers the ledger cost of admin safe-zone commands and retries (see [Safe-zone replies](#safe-zone-replies)).
- `WaContracts.tla`: one contract. Its acceptance through the non-player path, its Finish or Fail,
  and the reward payment, as the blocking calls of `main` and as outbox commands (SE-2201, SE-2209).
- `RateBroadcast.tla` and `RateFanout.tla`: the offline rate cache's broadcasts on the WA's ordered
  link (see [Offline rate broadcasts](#offline-rate-broadcasts)). They came from the
  OfflinePartitions model, retired in SE-2946; the cache stays in the code.

`Mode = "Sync"` is `main` (cluster 0.3.49, `4d84a7d`, read on 2026-12-06), with the contract
settlement journal of SE-2334 (`SettleJournal = TRUE`, `LegIds = TRUE`). `Mode = "Async"` is the
multi-region integration branch `se-2189-multi-region-integration` (`cedcd24`) with its default
`wa.asyncCommands=true`; it is not on `main`.

The model was written against `main` at `12466a7`. Since then `main` got the Gateway swap (SE-2104)
and the Quasar-managed warm standby (SE-2155). Neither changed a file of the banking, store payment
or contract code. What they add to the model is the planned WA swap, the unplanned Gateway restart
and the resend of unanswered commands; see `WaSwap`, `GwCrash` and finding F5. SE-2414 changed the
journal's code for F5: `Rejournal`, `WaRejournal`.

Left out: the WA's lease, generation and fencing, and the global save. The region link is
[RegionLinkLoss](../RegionLinkLoss/README.md)'s.

## Sources

- `clustering-plan/Plan/WorldAuthority.md` §2 (request and success), §6.1 to §6.3 (banking, store
  saga, contracts), §9 and §10 (global save, failure model).
- `Plan/MultiRegion.md` §8, on `se-2191-multi-region-design` until clustering-plan PR 15 merges.
- `Plan/Persistence.md` §8.3 (anomaly windows).
- `Docs/Gateway/WorldAuthoritySwap.md` (warm standby, swap, "Under Quasar"),
  `Docs/Gateway/GatewaySwap.md` ("What has to survive": the command journal).
- Code: `ClusterRegistry/GlobalJournal.cs`, `WorldAuthoritySwap.cs`, `GatewaySwap.cs`,
  `Shared/Cluster/Patches/MyBankingSystemPatch.cs`, `MyStoreBlockPatch.cs`,
  `StorePaymentJournal.cs`, `StorePaymentHolds.cs`, `WaOutbox.cs`, `GlobalStateChannel.cs`,
  `GlobalCommandLedger.cs`, `GlobalCommandJournal.cs`, `ContractLedger.cs`,
  `ContractLedger.SettleAsync.cs`.

Where the documents and the code differ (the models follow the code):

| Topic | Document | Code |
| --- | --- | --- |
| Banking on a node | WorldAuthority §6.1: strictly WA-ordered, "nodes never mutate a balance locally" | Since SE-1525 a store trade is approved against the node's replica and settled afterwards; with `wa.asyncCommands` every balance change is. A late refusal becomes store debt (`Collect`) |
| Store saga | §6.2: debit, wait, inventory, compensating `Credit` with the same `txnId` | The wait happens only when the replica does not cover the price or `store.asyncPayments` is off. Three operation ids per payment (reserve, refund, credit), not one `txnId`. The refund id doubles as the clawback id |
| Unanswered call | §10: P2 operations "fail fast" while the WA is down | A store reserve without an answer is asked again in the background and refunded if it applied (SE-1226). Since SE-2333 a plain balance change or transfer is too, after its caller got the exception (finding F1) |
| Account leases | MultiRegion §8, table: the WA leases an account to one node | Not built. §8 "As built" says so: replica approval and clawback instead |
| WA durability | §10: acknowledged mutations may roll back to the last global save | Banking answers wait for a journal append at the Gateway (#1318) and a replacement replays the journal; contract answers wait for a global save (#1270). The journal is in the Gateway's memory: a fail-open answer (1.5 s without the acknowledgment) can be lost, and so can everything journaled since the save if the WA dies before it appended it again to a Gateway restarted without a swap (F5, SE-2414) |
| Contracts | §6.3: the lifecycle runs on the WA, which is "the only one that pays out" | The WA arbitrates acceptance and the terminal transition; vanilla's transition and its payments run on the node that asked (finding F3). Since SE-2335 the WA admits it only from a copy that names one of the owners it holds (finding F4) |
| Node outbox | §10: P1 mutations queue in a bounded per-node outbox while the WA is down | `main` has no outbox for banking. `WaOutbox` (integration) is unbounded, in memory, with store payments in their own journal and the rest journaled only at a stop (SE-2236) |

## Command flows as built

| Command | Decided by | Operation id | Journaled | Answer and retry | Before the answer |
| --- | --- | --- | --- | --- | --- |
| Balance change or transfer, `main` | WA | new per call; inside a contract's transition derived from the settlement (SE-2334) | WA journal; on the node an "unanswered" entry once the wait gave up (SE-2333) | 5 s, then the exception at the caller. Resent under the same id only inside a freeze: the wait is held through a WA swap, and the command goes again after a Gateway swap (SE-2104). Without an answer it is journaled, asked again in the background under its id and undone (opposite amount, or the transfer back) if it applied (SE-2333); not inside a contract's transition, whose settlement journal replays the leg | nothing; a yes is applied to the replica |
| Balance change, async | node's replica less its holds; WA settles | reserve, refund (also clawback), credit | node: `store-payments.jsonl` "async" entry; WA journal | outbox, resent under the same id until answered | replica changed, pending delta; a refused debit is collected, the rest booked as store debt |
| Transfer, async | replica; WA settles as one `Transfer` | one | same | same | both replica accounts changed; a refusal is taken back by the next snapshot (not modeled) |
| Store trade (SE-1525, both branches) | replica less holds | reserve, refund, credit | "async" entry at the trade's commit | same | goods moved, hold on the replica; clawback on refusal, payee still paid |
| Store saga (replica short, or `store.asyncPayments=false`) | WA | reserve, refund, credit | "reserve" before the call, "commit" before the credit | reserve: 5 s, then asked again in the background and refunded if it applied; credit and refund: until answered | nothing |
| Contract accept, `main` | WA | acceptance operation | none on the node | twice 5 s, then refused and a `Withdraw` | nothing |
| Contract accept, async (SE-2201) | node says yes unless it knows the contract settled | same | none (stop journal only) | outbox until answered | active copy, deposit taken; a refusal brings the offer and the deposit back |
| Finish or Fail, `main` | WA | one per settlement; the transition's commands get ids derived from it (SE-2334) | node: "settle-sync" entry with the request and the contract's builder, closed when the transition ended or the WA said no (SE-2334) | asked again every 15 s until answered, and after a restart from the journal | nothing; the transition and its payments run after a yes |
| Finish or Fail, async (SE-2209) | node predicts, WA admits | one per settlement | "settle" entry, and each banking leg with the settlement's operation | outbox until answered | transition ran locally; its legs wait for the admission and are skipped on a refusal |

## Actors and state

`WaLedger.tla`:

| Model | Meaning | Document | Code |
| --- | --- | --- | --- |
| `wa.bal`, `wa.payee`, `wa.debt` | The payer's and the payee's balance and the payer's store debt at the WA | WorldAuthority §6.1 | `MyBankingSystem` on the WA, `StoreDebt` |
| `wa.led` | Result kept per operation id | §6.2 (`txnId`) | `GlobalCommandLedger.Results` |
| `waSave` | Newest recoverable global save | §9 | `WorldAuthorityPersistence`, `GlobalCommandLedger.TryCapture` and `Restore` |
| `journal` | Journaled commands since that save. `gw`: the Gateway holds the entry; FALSE after a Gateway restart until the WA appended it again (only the WA holds it) | `GatewaySwap.md` | `GlobalCommandJournal.Entries` on the WA (kept since the newest registered save, `GlobalCommandLedger.DurableOrder`), `GatewayRegistry._globalJournal` (`GlobalJournal.cs`) |
| `ver` | Banking version (generation and mutation count) | none | `MyBankingSystemPatch.Version` |
| `msgs`, `resp` | Commands to the WA and its answers, never removed | §2, §10 | `GlobalStateChannel` `Command` and `Response` envelopes; `UnansweredCommands` and `ResendUnanswered` are why one command can arrive twice |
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
| `jr` | The node's journaled settlement with its reward leg | none | Async: "settle" entry and `SettleOperation` of the legs. Sync: "settle-sync" entry (SE-2334) |
| `payled`, `twice` | Reward legs the WA's banking handled, and whether one node's reward was applied a second time | §6.2 (`txnId`) | `GlobalCommandLedger.Results`; the leg ids of `ContractLedger.NextCommandOperation` |
| `q` | Outbox entries: an acceptance, a settlement with the answers it has | MultiRegion §8 | `WaOutbox`, `ContractLedger.SettleGate` |
| `claim`, `owner`, `reported` | History | | |

## Actions

`WaLedger.tla`:

| Action | Meaning | Document | Code |
| --- | --- | --- | --- |
| `WaHandle` | Runs a command once under its id, journals it, answers; `failOpen`: answers without the append | §2, §10 | `GlobalStateChannel.ReceiveAtAuthority`, `GlobalCommandLedger.Execute`, `MyBankingSystemPatch.HandleCommand`, `GlobalCommandJournal.Append`, `ReleaseHeldResponses` |
| `WaSave` | A global save is registered. Also the save of a Gateway swap, whose new process starts with an empty journal | §9, `GatewaySwap.md` step 3 | `WorldAuthorityPersistence`, `GlobalCommandLedger.MarkDurable`, `GatewaySwap.cs` (`/cluster/global-save-capture`) |
| `WaSwap` | Planned swap onto the warm standby: freeze, settle, Final save, promotion under a new generation | `WorldAuthoritySwap.md` | `ClusterRegistry/WorldAuthoritySwap.cs`, `ClusterRuntime.WaitAsStandby`, `ManagedDeployment.cs` (the standby slot) |
| `GwCrash` | The Gateway process is replaced without a swap: its journal is gone. Before SE-2414 the WA kept appending to the new process (`Rejournal = FALSE`); since then it still holds its entries since the save | `GatewaySwap.md` ("lives in the Gateway's memory only") | `GlobalJournal.cs` (class comment), `GlobalCommandJournal.WriteLoop` |
| `WaRejournal` | SE-2414: the WA sees the new Gateway process (heartbeat, or an append refused with 412) and appends its entries since the save to it again, ahead of new ones. In `WaHandle` the same happens in the append's own batch | none | `DirectGateway` (`POST /registry/global-journal`, `instance`), `ClusterRuntime` heartbeat, `GlobalCommandJournal.GatewaySeen`, `Rejournal` |
| `WaCrash` | The WA dies; the replacement (a new process, or the standby promoted when the lease lapsed) restores the save and replays the journal | §10, `WorldAuthoritySwap.md` | `GlobalCommandLedger.Restore`, `GlobalCommandJournal.LoadForReplay` and `ReplayRestored`. It replays only what the Gateway holds; what only the dead WA held is gone. `WaCrashOutsideGwWindow` replaces it where a configuration leaves out the window after a Gateway restart |
| `StartChangeSync`, `SyncChangeAnswer`, `SyncChangeTimeout` | Blocking balance change; after a timeout the journal asks again and undoes it (SE-2333) | §6.1 | `ChangeBalancePrefix`, `Blocking`, `GlobalStateChannel.SendCommandCore`, `StorePaymentJournal.Unanswered`, `SettleUnanswered` |
| `StartChangeAsync` | Replica approval of a balance change | MultiRegion §8 | `MyBankingSystemPatch.ChangeAsync`, `StorePaymentJournal.SettleBanking` |
| `StartTrade` | Replica approval of a store trade | none | `StorePaymentHolds.TryHold`, `StorePaymentScope.CommitAsync` |
| `StartSaga`, `SagaAnswer`, `SagaTimeout` | Reserve-first store payment. One without a payee has the same steps: its credit is 0 and goes to the payer. The deposit of a player's contract isn't modeled: the confirmation of the acceptance is its credit step (`StorePaymentOrphans.Keep`) | §6.2 | `StorePaymentScope` (constructor, `Commit`, `Dispose`), `StorePaymentJournal.Reserve`, `Commit`, `Abandon` |
| `WorkerSend`, `WorkerAnswer`, `WorkerDone` | The outbox settles one entry leg by leg and closes it | §10 | `WaOutbox.Loop`, `StorePaymentJournal.Settle`, `SettleAsync`, `SettleUnanswered`, `Answer`, `Close` |
| `WorkerRotate` | Variant: several entries in flight | SE-2204 | not built |
| `NodeRefresh` | A snapshot arrives; releases end | §2 | `MyBankingSystemPatch.ApplySnapshot`, `ReleasePending`, `StorePaymentHolds.Update` |
| `NodeCrash`, `NodeRestart` | Process crash; restart with the open journal entries back in the outbox. Without `FailedIdRestarts` the restart is a new node id on an empty data root: the open entries are `lost` (SE-2499) | §10 | `StorePaymentJournal.Reconcile` |
| `WaComplete`, `orphan`, `NodeReport`, `recd`, `recOpen` | PR 365: once the payment's node epoch is gone, the WA runs the missing legs (a trade: clawback if the reserve was refused, then the credit; a blocking saga: a refund of an admitted reserve with no credit) and refuses the rest (`block`). With `SameIdReconcile` a live newer epoch of the same id must have sent its store-payment-reconcile report without the payment first. With `ReportRecharges` (`wr`, `Recharge`) the WA keeps the blocking payments it refunded and charges the payer again when a report lists one | MultiRegion §8 | PR 365 (stacked on 364): `StorePaymentPlan` on each leg, the WA's payment record, `StorePaymentOrphans` |

`WaContracts.tla`:

| Action | Meaning | Document | Code |
| --- | --- | --- | --- |
| `WaContract` | Accept, Withdraw or Settle at the WA, once per operation. Settle only from a copy that names the acceptor (SE-2335) | §6.3 | `ContractLedger.HandleCommand`, `AcceptHere`, `WithdrawHere`, `Settle`, `NamesOwner` |
| `WaSave` | A global save; held contract answers go out. A WA swap's Final and a Gateway swap's save are this step | §9 | `GlobalStateChannel.HeldResponses` (#1270) |
| `WaPay` | The reward credit | §6.3 | banking `Change` (see `WaLedger.tla`) |
| `WaSweep` | The WA fails a timed-out contract itself | §6.3 | `TrySettle` on the WA (`ranHere`) |
| `WaCrash` | Replacement restores the save | §10 | |
| `AcceptSync`, `AcceptAnswer`, `AcceptTimeout` | Blocking acceptance, `Withdraw` after no answer | §6.3 | `ContractLedger.Accept`, `Send` |
| `AcceptAsync`, `WorkerAccepted` | Optimistic acceptance, taken back on a refusal | MultiRegion §8 | `ContractLedger.AcceptAsync`, `AcceptRefused` |
| `SettleSync`, `SettleAnswer`, `SettlePaid` | Blocking Finish or Fail: journaled and asked, the transition runs after a yes, its entry closes after the reward leg | §6.3 | `ContractLedger.TrySettle`, `StorePaymentJournal.OpenSettlement`, `RetryUnanswered`, `SettleEnd` (finalizer of Finish/Fail) |
| `SettleAsyncQueue`, `SettleAsyncJournal`, `WorkerSend`, `WorkerAnswer`, `WorkerDone` | Finish or Fail on the outbox with gated legs. The gate is journaled and the ask queued first; vanilla's transition journals the legs in a later step. With `SettleAfterJournal` the settlement goes out only after the legs are on disk | MultiRegion §8 | `ContractLedger.TrySettleAsync`, `SettleGateEnd` (queues the settlement and the held work, 13f93601), `RestoreSettleGate`, `SettleGate.Guard`, `SettleEnd` |
| `NodeRefresh` | The published ledger arrives | §6.3 | `ContractLedger.Apply` |
| `NodeCrash`, `NodeRestart` | Crash; restart with a journaled settlement back in the outbox | §10 | `StorePaymentJournal.Reconcile`; Async: `ContractLedger.RestoreSettleGate`; Sync: `RestoreSettlement`, then `RetryUnanswered` with `Reinstall`. Without `FailedIdRestarts` the restart is a new node id on an empty data root (SE-2499) |
| `ReplayBy`, `wa.aw`, `retired` | SE-2499: the WA keeps each admitted settlement with its origin epoch; once that epoch is dead, a live node replays it under the same operation | MultiRegion §8 | se-2499-orphan-settlements (b103da65): the WA's settlement record, its 15 s `/registry/nodes` sweep and replayer choice in the ledger snapshot; the replayer's `RestoreSettlement`, `RetryUnanswered`, `Reinstall` |

## Simplifications and assumptions

- One payer, one payee, one price. A blocking balance change is a debit; the code's undo of an
  unanswered credit or transfer (SE-2333) is the same two legs with the signs or the accounts
  swapped. An unanswered change is the store saga's abandoned reserve (`abandonU`, `jr = "reserve"`):
  the code journals it when the wait gives up, not before the send, so a node crash during the wait
  leaves no entry, and no caller was told anything. Credits never fail (the payee's account exists), so the
  refund after a refused credit is not modeled. Transfers, account creation and removal, factions,
  identities, reputation, ship storage and respawn arbitration (WorldAuthority §11) are not modeled.
- Goods are not modeled. Whether the inventory leg of a saga worked is a nondeterministic choice,
  and a unit that rolls back to its last save changes nothing the money protocol reads.
- A command is handled, journaled and answered in one step. The orders the code allows in between
  (applied but not appended, appended but not answered) end in states the model has: not handled,
  or handled with the answer still to be taken.
- A WA crash and the start of its replacement are one step. A fenced old WA that still runs is
  NodeLifecycle's subject. The warm standby holds no lease, no generation and no state until it is
  promoted, so it is not an actor: one WA at a time writes and serves the ledger, and a promotion is
  `WaSwap` (planned) or `WaCrash` (the lease lapsed).
- A WA swap and a Gateway swap are one step each. Their freeze only delays commands; the commands
  a node holds or sends again are already in `msgs`. A swap that fails after the WA was closed
  "recovers as after a WA crash", which is `WaCrash`.
- A node the Registry declared Dead is not modeled. On the integration branch it drops its outbox
  (SE-2366); its store payment journal still replays at the next start, which SE-2366 notes as open.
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
  In Sync mode a restart's replay is the outbox worker's `set` and `pay` legs: the code's
  `RetryUnanswered` runs vanilla's transition again from the journaled builder, and its reward leg
  goes under the id derived from the settlement. A leg that times out (F1) leaves the entry open
  until the next start; the model's reward leg is always answered in the end.
- Goods are outside this model too: the courier package that SE-1923 gives back to a character
  recovered from a save older than the grant (`ContractLedger.PackageRestore.cs`) reads the
  acceptance time the WA publishes with the ledger, which changes nothing the properties read.
- Account leases are not modeled. They were not built, and MultiRegion §8 gives no grant and revoke
  protocol to check. For leases to make S4 hold, a lease needs one holder at a time, a revoke that
  waits until the holder's journal reached the WA, and no new grant while a crashed holder's
  journal is not replayed.

Non-goal: the goods-versus-money window of Persistence §8.3. A unit that rolls back keeps or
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

On sirius (Linux), 8 workers, 8 GB heap, 2026-12-06 (all 30 runs of `runs.txt`); the contract runs
again on 2026-12-07 for SE-2334 (with other runs on the host, so slower). Every configuration
has 2 nodes. `WaLedger.tla` runs have one payment per node, `Start = 5` and `Price = 3` unless
noted. "nc", "wc": node and WA crashes allowed. The CI set of both modules (29 runs) takes about 100
s here. A run that expects a violation stops at the first counterexample, so its state counts change
a little from run to run.

| Configuration | Constants | Expectation | States (generated, distinct) | Time |
| --- | --- | --- | --- | --- |
| `Main.cfg` | Sync, Change and Saga, 1 nc, 1 wc, 1 WA swap | S1 to S6 hold | 3,603,480, 404,161 | 28 s (sdx2, 2 workers, 2026-12-09, on cluster#412) |
| `MainSagaTimeout.cfg` | Sync, Saga, 1 nc, 1 wc, 1 timeout | S1 to S6 hold | 2,303,729, 257,719 | 17 s (sdx2, 2 workers, 2026-12-09, on cluster#412) |
| `MainChangeTimeout.cfg` | Sync, Change, 1 nc, 1 wc, 1 WA swap, 1 timeout, SE-2333 | S1 to S6 hold | 590,760, 74,665 | 7 s (sdx2, 2 workers, 2026-12-09, on cluster#412) |
| `MainTradeTwoWinners.cfg` | Sync, Trade | S4 violated (by design, SE-1525) | 6, 3 | 1 s |
| `MainGatewayRestartLost.cfg` | Sync, Change, 1 wc, 1 Gateway restart, before SE-2414 | S5 violated (F5, the documented part) | 1,023, 325 | 1 s |
| `MainGatewayRestartDiverges.cfg` | same | S2 violated (F5) | 3,867, 857 | 2 s |
| `MainGatewayRestartWindow.cfg` | `MainGatewayRestartLost.cfg` with `Rejournal` | S5 violated (the WA dies before it appended again) | 2,351, 544 | 2 s |
| `MainGatewayRestartFixed.cfg` | Sync, Change and Saga, 1 nc, 1 wc, 1 Gateway restart, `Rejournal`, no WA crash in the window | S1 to S6 hold | 3,843,245, 399,284 | 28 s (sdx2, 2 workers, 2026-12-09, on cluster#412) |
| `AsyncTwoWinners.cfg` | Async, Change | S4 violated (by design, SE-2223) | 6, 3 | 1 s |
| `AsyncClawback.cfg` | Async, Change | S7 violated (the clawback trace) | 1,007, 203 | 1 s |
| `Async.cfg` | Async, Change and Trade, 1 nc, 1 wc, 1 WA swap | S1, S2, S3, S5, S6 hold | 11,404,275, 1,100,393 | 82 s (sdx2, 2 workers, 2026-12-09, on cluster#412) |
| `AsyncFailOpenLost.cfg` | Async, Change, 1 wc, 1 fail-open answer | S5 violated (F2, accepted) | 1,406, 499 | 1 s |
| `AsyncReplayDiverges.cfg` | same | S2 violated (F2) | 2,943, 867 | 1 s |
| `AsyncGatewayRestartFixed.cfg` | Async, Change and Trade, 1 nc, 1 wc, 1 Gateway restart, `Rejournal`, no WA crash in the window | S1, S2, S3, S5, S6 hold | 12,520,325, 1,111,470 | 83 s (sdx2, 2 workers, 2026-12-09, on cluster#412) |
| `MainLive.cfg` | Sync, Change and Saga, 1 nc, 1 timeout | L1, L2 hold | 2,040,283, 238,630 | 146 s (sdx2, 2 workers, 2026-12-09, on cluster#412) |
| `AsyncLive.cfg` | Async, Change and Trade, 1 nc | L1, L2 hold | 1,917,059, 194,766 | 98 s (sdx2, 2 workers, 2026-12-09, on cluster#412) |
| `MainLiveWaCrash.cfg` (manual) | `MainLive.cfg` with 1 wc and 1 WA swap | L1, L2 hold | 20,822,285, 2,273,404 | 1259 s (sdx2, 2 workers, 2026-12-09, with SE-2333) |
| `AsyncLiveWaCrash.cfg` (manual) | `AsyncLive.cfg` with 1 wc and 1 WA swap | L1, L2 hold | 22,230,377, 2,138,054 | 279 s |
| `AsyncLiveRetiredId.cfg` | `AsyncLive.cfg` without `FailedIdRestarts` (node control) | violates L3 `Completes` (SE-2499) | 202,904, 33,398 | 3 s |
| `AsyncLiveRetiredIdFixed.cfg` | the same with `WaFinishesPayments` (PR 365) | S1-S6, L3 hold | 10,620,647, 1,087,528 | 404 s (sdx2, 2 workers, 2026-12-09, on cluster#412) |
| `AsyncLiveSameIdNoWait.cfg` | `AsyncLive.cfg` with `WaFinishesPayments`, the same id restarts, without `SameIdReconcile` | S1-S6, L3 hold | 4,468,593, 448,326 | 63 s |
| `MainLiveRetiredId.cfg` | Sync, Saga, 1 nc, 1 timeout, without `FailedIdRestarts` | violates L3 `Completes` (SE-2499) | 191,880, 33,904 | 3 s |
| `MainLiveRetiredIdFixed.cfg` | the same with `WaFinishesPayments` (PR 365) | S1-S6, L3 hold | 9,768,381, 1,122,014 | 394 s (sdx2, 2 workers, 2026-12-09, on cluster#412) |
| `MainLiveSameIdNoWait.cfg` | Sync, Saga, `WaFinishesPayments`, the same id restarts, without `SameIdReconcile` | violates S5 `SettledIsCharged`: what the report protects | 66,990, 16,752 | 2 s |
| `MainLiveSameIdReconcileNoRecharge.cfg` | the same with `SameIdReconcile` (PR 365 before 95f7f345) | violates S5 `SettledIsCharged` in 11 steps: the WA finishes while the id is down, then the same id restarts on its own data root | 185,283, 44,370 | 10 s |
| `MainLiveSameIdReconcile.cfg` | the same with `ReportRecharges` (PR 365 at 95f7f345) | S1-S6, L3 hold | 12,224,745, 1,393,992 | 310 s |
| `AsyncPipelined.cfg` (manual) | Async, Change, 2 payments per node, `Start = 7`, pipelined, no crash | S1, S2, S3, S5, S6 hold | 42,164,699, 3,247,504 | 63 s |
| `ContractsMain.cfg` | Sync, offer on both nodes, WA sweep, 1 nc, 1 wc, 1 timeout | C1 to C4 hold | 4,905,131, 1,581,950 | 23 s (sdx2, 2 workers, 2026-12-09, on cluster#412) |
| `ContractsMainLostReward.cfg` | Sync, starts accepted, 1 nc, `SettleJournal = FALSE` (before SE-2334) | L1 violated (F3) | 1,819, 824 | 2 s |
| `ContractsMainSettleJournal.cfg` | `ContractsMainLostReward.cfg` with the journal (SE-2334) | L1, L2 hold | 3,143, 1,557 | 1 s (sdx2, 2 workers, 2026-12-09, on cluster#412) |
| `ContractsMainRetiredId.cfg` | the same without `FailedIdRestarts` (node control) | violates `AdmittedIsPaid` (SE-2499) | 2,419, 1,165 | 1 s |
| `ContractsMainRetiredIdFixed.cfg` | the same with `OrphanReplay` | L1, L2, C3 hold | 2,903, 1,325 | 1 s |
| `ContractsMainReplayRace.cfg` | `ContractsMainSettleJournal.cfg` with `OrphanReplay`: the same id restarts and replays while the WA replays too | L1, L2, C3 hold | 3,747, 1,717 | 1 s |
| `ContractsMainReplayNewIds.cfg` | the same without `LegIds` | violates `PaidOnce`: a replay needs the derived leg id | 1,340, 761 | 1 s |
| `ContractsMainSettleJournalNewIds.cfg` | same, the replayed reward leg under a new id (`LegIds = FALSE`) | C3 violated | 2,745, 1,383 | 2 s |
| `ContractsMainLateAccept.cfg` | Sync, offer, 1 timeout | L3 violated (not filed) | 19,607, 8,222 | 2 s |
| `ContractsMainLive.cfg` | Sync, offer, WA sweep, 1 wc | L1, L2, L3 hold | 12,123, 5,340 | 3 s |
| `ContractsMainAcceptedLive.cfg` | Sync, starts accepted, WA sweep, 1 nc, 1 wc | L1, L2 hold | 21,555, 8,801 | 2 s (sdx2, 2 workers, 2026-12-09, on cluster#412) |
| `ContractsAsync.cfg` | Async, offer, WA sweep, 1 nc, 1 wc | C2, C3, C4 hold | 1,036,932, 332,412 | 5 s (sdx2, 2 workers, 2026-12-09, on cluster#412) |
| `ContractsAsyncTwoAcceptors.cfg` | Async, offer | C1 violated (by design, SE-2201) | 25, 21 | 1 s |
| `ContractsAsyncLive.cfg` | Async, offer, WA sweep, 1 nc, `SettleAfterJournal` | L1, L2 hold | 262,719, 91,215 | 15 s (sdx2, 2 workers, 2026-12-09, on cluster#412) |
| `ContractsAsyncSettleEarly.cfg` | the same without `SettleAfterJournal` (0.3.62, before PR 255) | violates `AdmittedIsPaid` (SE-2209 review) | 520,537, 168,194 | 18 s |
| `ContractsAsyncRetiredId.cfg` | `ContractsAsyncLive.cfg` without `FailedIdRestarts` (node control) | violates `AdmittedIsPaid` (SE-2499) | 193,067, 65,579 | 11 s |
| `ContractsAsyncRetiredIdFixed.cfg` | the same with `OrphanReplay` (the async gate entries take this path once main is merged into PR 255) | L1, L2, C3 hold | 198,865, 66,743 | 11 s |

`AsyncPipelined.cfg` with store trades and a node crash added did not finish in 10 minutes (over
45 million distinct states), so the pipelined check covers balance changes without crashes only.

Switches: `SettleJournal` in `WaContracts.tla` is the fix of F3, on `main` since SE-2334 (`TRUE` is
the code; `ContractsMainLostReward.cfg` keeps `FALSE` as the record of the defect). `LegIds` says
whether a replayed transition sends its reward leg under the same operation id (`TRUE` is the code
on both branches); `ContractsMainSettleJournalNewIds.cfg` shows that a journal without it pays
twice. `Rejournal` in `WaLedger.tla` is the fix of F5 (SE-2414, `TRUE` is the code; `FALSE` keeps the two
configurations that show the defect). `Pipelined` in `WaLedger.tla` is SE-2204, which is not built.
`WaFinishesPayments`, `SameIdReconcile` and `ReportRecharges` in `WaLedger.tla` are PR 365 (`TRUE`
is the PR; `ReportRecharges` is its commit 95f7f345, and `MainLiveSameIdReconcileNoRecharge.cfg`
keeps `FALSE` to show what it closes).

## Findings

F3 was read again on `main` at `4d84a7d`: its files did not change, so it still stood. F1 is fixed
by SE-2333, F4 by SE-2335.

**[SE-2223](https://tasks.cometworks.se/tasks/SE-2223), two winners for concurrent cross-node
debits.** Allowed by the asynchronous protocol as built, not an implementation fault.
`AsyncTwoWinners.cfg`: both nodes approve the debit against their replicas in two steps and both
callers are told yes (S4). `AsyncClawback.cfg` continues: the WA admits one reserve, refuses the
other, and the `Collect` takes what is left and books the rest as debt. With `Start = 5` and `Price
= 3` that is 2 collected and 1 owed; the P2-WA-00 log of the integration run shows the same with 100
and 60: `reserved=True` on one node and `reserved=False ... clawback=True collected=40 debt=20` on
the other. S1, S2, S3, S5 and S6 hold in `Async.cfg`: no money is created, and both debits are
charged. `main` gives one winner for plain balance changes (`Main.cfg`), and two for store trades
since SE-1525 (`MainTradeTwoWinners.cfg`): SE-2193 extended that rule to every balance change. The
account leases of MultiRegion §8 would have kept one winner and were not built.

**F1, a blocking balance change that times out can still apply (`main`).** Fixed by
[SE-2333](https://tasks.cometworks.se/tasks/SE-2333). The caller got a `TimeoutException`, and the
WA applied the debit later: `ChangeBalancePrefix` sent once under a new id, and so did the transfer
seam. SE-1226 had fixed this for store payments only (`MainSagaTimeout.cfg`). `MainLateDebit.cfg`
showed it (S6: `StartChangeSync`, `SyncChangeTimeout`, then the WA applies the debit). Since SE-2333
a change or transfer without an answer is journaled as "unanswered", asked again under its id until
the WA answers, and undone if it applied, which is what `SyncChangeTimeout` now does. That
configuration passes now and became `MainChangeTimeout.cfg`, with crashes and a WA swap added.
Confirmed on a rig by `P2-WA-CHANGE-TIMEOUT` (`Test/scenarios_wa.py`). Inside a contract's admitted
transition the undo is skipped: the settlement journal of SE-2334 replays the leg under the same id
at the next start, and an undo there would take back a reward the replay then finds paid.

**F5, a Gateway restart leaves a journal with a hole.** Fixed by
[SE-2414](https://tasks.cometworks.se/tasks/SE-2414). `MainGatewayRestartLost.cfg`, S5, and
`MainGatewayRestartDiverges.cfg`, S2, with `Rejournal = FALSE`. After a Gateway restart that was not
a swap the journal was empty and the WA was not told. It kept appending, and if it died before its
next global save the replacement replayed only the commands after the restart, on balances that
missed the ones before: a debit recorded as refused applied, with no warning (`DroppedThrough` was 0
in the new process). Confirmed on a rig by `P2-WA-09-GW` (`Test/scenarios_wa.py`): account 1000,
a debit of 300 told yes, the Gateway restarted, a debit of 800 told no, the WA killed; the
replacement came back with 200. Since SE-2414 an append names the Gateway process, the WA appends
its entries since its newest registered save again to a new one (on its heartbeat or on the 412
of an append), and the same rig ends with 700. What remains is the window before that append:
`MainGatewayRestartWindow.cfg`, S5, the loss a Gateway and WA that die together already have.
`MainGatewayRestartFixed.cfg` and `AsyncGatewayRestartFixed.cfg` leave the window out
(`WaCrashOutsideGwWindow`) and hold. The idealized fix the model first checked, a global save in
the same step as the restart (`SaveOnGwRestart`), is gone: the code does not have it. A replacement
that finds a journal with a hole after its save (`DroppedThrough`) now replays none of it, which the
model does not cover (the 16384 and 4096 entry limits are not modeled).

**F2, a fail-open answer followed by a WA crash.** Known and accepted in the code
(`GlobalCommandJournal`: "an effect the WA applied but the node never heard of is worse than the
rare WA death the journal covers"). A Gateway that is away makes every append in that time fail
open; a Gateway swap avoids that with its freeze and its save. `AsyncFailOpenLost.cfg`, S5: the
payment was told yes, closed on the node, and the replacement WA does not know it.
`AsyncReplayDiverges.cfg`, S2: the replay runs a later command's handler on a balance that misses
the lost debit, so a debit recorded as refused applies, and the ledger keeps the recorded "no". In
that trace the sum still comes out (the replayed debit stands in for the lost one); the WA logs
`replay_diverged`. No ticket; noted on [SE-2212](https://tasks.cometworks.se/tasks/SE-2212), which
is about that counter.

**F3, a node crash after the WA admitted a Finish loses the reward (`main`).**
`ContractsMainLostReward.cfg`, L1. The WA settles and forgets the contract; the transition that
pays runs on the node after the answer, which waits for a global save. Real on `main` by reading
`TrySettle` and `Settle`. With SE-2209 the settlement and its legs are journaled before the WA is
asked. Fixed on `main` by [SE-2334](https://tasks.cometworks.se/tasks/SE-2334) (`SettleJournal`):
the node journals the settlement before it asks and replays it after a restart; the transition's
commands get ids derived from the settlement (`LegIds`), so a crash in the middle of the transition
does not pay a leg twice. `ContractsMainSettleJournal.cfg` passes L1 and L2;
`ContractsMainSettleJournalNewIds.cfg` violates C3 without the derived ids.

**F4, the WA admits a settlement from a copy that names another owner.** Fixed by
[SE-2335](https://tasks.cometworks.se/tasks/SE-2335). `Settle` admitted a Finish or Fail whenever
it held the contract as Active, without comparing the asking node's copy with its own acceptance. A
node whose optimistic acceptance lost (integration branch) could finish or fail the winner's
contract and be paid for it; on `main` the same through a replica that still shows an acceptance
the WA lost in a crash. `ContractsAsyncWrongSettler.cfg` and `ContractsMainWrongSettler.cfg`
violated C4. Since SE-2335 the request carries the copy's owners, and `Settle` refuses it ("another
owner's copy") unless one of them is the WA's acceptor or an owner of its own copy (a share reaches
the WA as an Update). A request without owners (journaled before the change) is compared by its
first owner. The model's single-owner check `wa.acc = claim[m.n]` is that rule; the `SettleByOwner`
switch and the two configurations are gone, and `ContractsMain.cfg` and `ContractsAsync.cfg` check
C4. In Async mode (SE-2209) the refused node has already run the transition on its copy; nothing
pays, because the legs wait for the answer, and `ContractLedger.Apply` puts the WA's active copy
back once no settlement of it is admitted, in flight or unanswered there (`NodeRefresh` with
`Seen`). Confirmed on a rig by `P3-CON-OWNER` (`Test/scenarios_contracts.py`).

**Not filed: an Accept handled after its Withdraw.** `ContractsMainLateAccept.cfg`, L3. After two
unanswered attempts the node refuses the activation and sends a `Withdraw`. If the WA handles the
`Withdraw` first, the acceptance that arrives later stays, for a player whose node said no. The
model's messages can be reordered freely; whether a frame can be delivered after one sent 10 s
later is a question for the link model (RegionLinkLoss). The reservation path has an expiry for this
(`contracts.reservationSeconds`), the non-player path has none.

**By design: two acceptors in async mode.** `ContractsAsyncTwoAcceptors.cfg`, C1. SE-2201 answers
yes at once; the loser's acceptance is taken back a round trip later (`ContractsAsyncLive.cfg`, L2).

**SE-2204, pipelined outbox.** `AsyncPipelined.cfg` lets the worker take queued payments in any
order, with two payments per node. S1, S2, S3, S5 and S6 hold: no property needs one payment
settled before the next of the same account. The contract legs are ordered by the settlement's
answer (`SettleGate.Guard`), not by the queue, so a pipelined outbox must keep that guard.

## SE-2209: the async settlement and its legs (2026-12-07)

`TrySettleAsync` journals the settlement's gate. The game thread then runs vanilla's transition,
which journals the reward leg. In 0.3.62, before PR 255, the settlement is queued on the outbox in
`TrySettleAsync`, so the outbox could send it and have it admitted before the leg was on disk. A
node crash in that gap leaves the WA's contract settled, a restored gate with no leg, and nobody
to pay the reward: `ContractsAsyncSettleEarly.cfg` breaks `AdmittedIsPaid` (SE-2334's loss on the
async path).

The fix (13f93601, PR 255, in the 0.3.63 tree) queues nothing in `TrySettleAsync`. The gate holds what the
transition queues on the WA outbox. `SettleGateEnd`, the Finish/Fail finalizer, runs after the
legs are journaled (also on an exception) and queues the settlement first, with the held work
behind it. Nothing waits on the worker, and a transition that never ends sends nothing. The
other async configurations have the fix on (`SettleAfterJournal`): the send waits for
`SettleAsyncJournal`. A gate restored from the journal with no leg is registered
(`RestoreSettleGate`), but nothing asks the WA about it.

## SE-2499: a failed node id never comes back

Every contract configuration assumes that a crashed node restarts on its own data root, so
`NodeRestart` finds the journaled settlement and its leg (`jr`) and queues them again. Under node
control the Registry answers `node_id_retired` to the failed id, a new id starts on an empty data
root, and hostd's sweep deletes the stopped folder later. Nothing reconciles the old journal, so a
settlement the WA admitted before the crash is never paid. With `FailedIdRestarts` FALSE,
`NodeRestart` stands for the new id: no journal and an empty outbox.
`ContractsMainRetiredId.cfg` (crash between the admitted settlement and its leg, 9 steps) and
`ContractsAsyncRetiredId.cfg` (14 steps) break `AdmittedIsPaid`.

The fix (`OrphanReplay`, branch se-2499-orphan-settlements at b103da65) gives the WA the job. It
records every settlement it admits (`wa.aw`) in the contract record, so a WA crash before the save
loses the record together with the admission. When the Registry says the origin epoch is dead
(`retired`), a live node replays the settlement (`ReplayBy`): the command ledger answers the stored
admission and the reward leg goes under its derived id. `ContractsMainRetiredIdFixed.cfg` and
`ContractsAsyncRetiredIdFixed.cfg` pass L1 with C3. The async gate entries of PR 255 use this path
only after main is merged into that branch; until then the async case is `ContractsAsyncRetiredId.cfg`. `ContractsMainReplayRace.cfg` lets the same id
restart and reconcile while the WA replays as well, and any number of replays; C3 holds because
the leg id is derived. Without that (`ContractsMainReplayNewIds.cfg`) a replay pays twice.

Left out: the 30 s age, the 2 min rotation and the timing of the sweep (any live node may replay
at any time, which covers them); the node's "Ended" report (an entry the WA keeps only allows
replays the ledger answers); and the ledger's bound. The model's ledger keeps everything. Since
PR 364 (08c41142) the command ledger evicts the admission and legs of a settlement still waiting
for its end last, so that holds up to 4096 waiting settlements; past that the oldest waiting entry
is dropped with an ERROR log and its replay would be refused.

## SE-2499 for store payments: the WA finishes them (PR 365)

A store payment's legs come from the node's store payment journal. Without `FailedIdRestarts` a
failed id never reconciles that journal, so a trade whose reserve reached the WA is charged and
never credited, and a blocking reserve is never refunded. L3 `Completes` (a payment one of whose
legs reached the WA ends charged and credited, or neither) breaks in `AsyncLiveRetiredId.cfg` and
`MainLiveRetiredId.cfg` (11 steps).

With `WaFinishesPayments` (PR 365) the WA runs the missing legs itself once the origin epoch is
gone and refuses every later leg: `AsyncLiveRetiredIdFixed.cfg` and `MainLiveRetiredIdFixed.cfg`
pass L3 and S1 to S6.

**Who finishes a payment of a restarted id.** `MainLiveSameIdNoWait.cfg` (`SameIdReconcile` off: the
WA finishes as soon as the payment's epoch is gone, while the same id already runs again on its own
data root) breaks S5 `SettledIsCharged` in 11 steps. The reserve is admitted, the goods move, the
credit is sent, and the node dies. The same id restarts, and the WA completes before the restarted
node's credit gets through: it refunds the reserve and refuses the credit. The node then closes the
entry with the credit refused, so the buyer keeps the goods and paid nothing. The first version of
PR 365 waited a fixed 5 min here. Since then (`SameIdReconcile`, `NodeReport`, `recd`, `recOpen`) a
node reports its epoch and its open payments after it reads its journal at start
(store-payment-reconcile), and the WA finishes a payment of a live newer epoch only once that epoch
reported and did not list it. That closes the race while the newer epoch runs, but not the one
before it starts: `MainLiveSameIdReconcileNoRecharge.cfg` breaks S5 in 11 steps. The node dies with
the credit sent and the entry open; while no epoch of the id is live the WA finishes the payment
(refund, credit refused); then the same id restarts on its own data root, reports the entry, and
its credit gets the stored refusal. Under node control a failed id never restarts on its data
root (`FailedIdRestarts` off), so this needs a same-id restart after the WA finished: an
unmanaged cluster, or a host restart that brings the old id back.

PR 365 at 95f7f345 closes it (`ReportRecharges`, `wr`, `Recharge`): the WA keeps the blocking
payments it refunded, and when a reconcile report lists one it charges the payer again and drops
the stored refusal, so the node's credit goes through as before. The node sends its report before
it sends or answers any leg again (`WorkerSend` and `WorkerAnswer` wait for `recd`), and the WA
answers it once applied. `MainLiveSameIdReconcile.cfg` passes S1 to S6 and L3 with it. The model
keeps `wr` in memory and does not crash the WA in these configurations; the code keeps the refunded
payments in `StorePaymentOrphans`. The charge again takes what the payer has and books
the rest as store debt (`Effect` "collect"), as a clawback does. The async trade passes even
without the recharge (`AsyncLiveSameIdNoWait.cfg`): the WA's completion credits, and the node's
late credit gets the stored answer. Left out of the report: the rule for a payment that was not checked before
the restart (it is the newer epoch's only when the report came after its legs).

Left out: a payment none of whose legs reached the WA (nothing moved there; the trade sits in the
dead node's unit, which goes back to its last save), and a goods move that a unit save
kept although the WA refunded the reserve.

## Safe-zone replies

`WaZones.tla` models the size of the ledger separately from the zone set. Each
`Command` adds a zone under a distinct operation ID or retries one already in
`GlobalCommandLedger`. `Save` and `Recover` capture and restore the set and
IDs together. `Answer` models delivery after the durability check in
`GlobalStateChannel`. A successful reply carries a versioned view of the set.
Only membership of the operation in the saved prefix is required for delivery.
`Once` checks retries and `Durable` checks the reply against that prefix.

`ZonesFullReplies.cfg` charges one unit per ID plus the number of zones in
each historical reply. It violates `Fits` before the four IDs fill the table.
`Zones.cfg` charges only the acknowledgements. The model omits eviction,
failed commands, other subsystems and the byte size of individual zones.

## Offline rate broadcasts

[SE-2802](https://tasks.cometworks.se/tasks/SE-2802) covers the cache snapshots that
share the World Authority's ordered link with other global state. The model
counts complete, live-sized broadcasts waiting in LiteNetLib. Up to 256 trailing
packets, traffic from other subsystems and targeted resyncs are outside the count.

| Model | Code in `Shared/Cluster` |
| --- | --- |
| `Change`, `revision`, `dirty` | `Offline/OfflineRateCache.Receive` merges contributions and `ClearOnAuthority` advances the epoch. Each sets the dirty flag (`OfflineRateCache.BroadcastPending`). The revision represents cache contents, separate from the channel sequence. |
| `Start`, `building` | `OfflineRateCache.Update` schedules `Report`. On the authority, `Report` takes the publisher lock, checks `DirectTransportNodeLinkPatch.GlobalOrderedDepth` and consumes the dirty flag before capture. The model takes the earliest possible capture so changes during serialization must survive. |
| `Send`, `queue`, `Retry` | `GlobalStateChannel.Publish` enqueues one full record via `SendGlobal`. Failure before enqueue marks the cache dirty again. |
| `Drain`, `replica` | The ordered link drains and `OfflineRateCache.Restore` replaces the replica. The model collapses delivery into one step and assumes a stable authority generation. |

S1. `Bounded` permits one whole cache broadcast in the queue. `RateBurst.cfg`
reproduces the old behavior with two contributions before a drain.
S2. `PendingVisible` requires the dirty flag while the latest change has yet to
reach the publisher, the queue or the replica.
L1. `Converges` requires replicas to catch up once changes stop, assuming the
queue makes progress, ticks continue and sends eventually succeed.

### The relay queue after a resync

`RateFanout` checks a GPS snapshot followed by an offline-rate snapshot on
one local replica. A reconnect requests both through `GlobalStateChannel.LinkChanged`.
The two frames may overlap even when the authority paces its periodic rate
broadcasts. A complete drain between frames and no drain cover the extremes
for this pair. Other frames and arbitrary payload sizes are outside this model.
`RatePlain.cfg` violates `Fits`. `RatePacked.cfg`, `RateTrimmed.cfg` and
`RateBoth.cfg` pass.

| Model | Code |
| --- | --- |
| `OmitObserved`, `Rates` | Concealment's `AccountingEngine.Capture` stores sampled ports in the grid profile. Its `OfflineRateCache.Merge` ignores old port entries from saves and peers. |
| `PackLocal`, `Frames` | `DirectGateway.GlobalPayload` uses `GlobalWire.Pack` for readers advertising `global-brotli`. |
| `Send`, `Drain`, `Fits` | `GatewayRs/lnl/src/peer.rs` counts queued and unacknowledged packets plus all fragments of the new frame. Exceeding `TRANSPORT_PACKETS` resets the connection. |

The counts come from reconstructed envelopes for a December 15, 2026 replica
sample at MTU 1,024. Each fragment carries 1,014 bytes. The plain pair takes
4,682 + 7,888 packets. Either removing the redundant entries or compressing
the envelopes brings this sample under 8,192. With both, it takes 216 + 51.
The ratios depend on content. A legacy reader still gets the plain envelopes.
