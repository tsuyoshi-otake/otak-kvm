# OtakKvmSessions: TLA+ model of otak-kvm session and ownership logic

Status: **a model, checked with TLC. Nothing here proves that the C# code conforms to it.**
Every statement about the code below is "observed by reading the working tree on
2026-10-07 (HEAD `a162327` plus uncommitted edits; line numbers move)". Every statement
about behaviour is "model-only" unless it says otherwise. Section 9 lists what the model
does not cover.

Revision 2 (2026-10-07): the model now follows the code after the F3, F6 and G2 fixes
(switch gate, registry-checking handler, ownership-derived cursor visibility). The pre-fix
behaviour is still reachable through flags, so each fix keeps a regression witness.

Next action if you only have two minutes: read section 6 (the table of which defence is
sufficient on its own, and what TLC cannot show), then run `OtakKvmSessions.fixed.cfg` and
`OtakKvmSessions.buggy-HandlerChecksRegistry.cfg` (section 1).

## 0. Files

| File | Purpose |
|---|---|
| `OtakKvmSessions.tla` | The single specification. Behaviour variants are chosen by CONSTANTS only. |
| `OtakKvmSessions.fixed*.cfg` | Designed behaviour (all flags TRUE except `DisposeMayKillLoop`). TLC must report no error. |
| `OtakKvmSessions.redundant-<Flag>.cfg` | Designed behaviour with exactly one defence removed (`SwitchGateLock`, `PostSwitchRecheck` or `AtomicCursorEffect`). TLC must report no error. They show the removed defence is not load-bearing in the model when the others stay on (section 6). |
| `OtakKvmSessions.buggy-<Flag>.cfg` | One design flag flipped. TLC must report a violation. Exceptions: `buggy-PostSwitchRecheck` and `buggy-AtomicCursorEffect` also set `SwitchGateLock=FALSE` (the code before the gate), because with the gate on those two flags are redundant. `buggy-HandlerChecksRegistry-action` is the same flag as `buggy-HandlerChecksRegistry`, checked through the action property. `buggy-InstanceCheckedRemove-UniqueInstance` is `InstanceCheckedRemove=FALSE` with inbound sessions on, so that `C_BR_UniqueInstance` is exercised. |
| `OtakKvmSessions.shortest-<Flag>.cfg` | Safety restatement of a liveness property, so BFS returns the shortest operation sequence (liveness counterexamples are not shortest). `shortest-PostSwitchRecheck` uses `SwitchGateLock=FALSE`. |
| `OtakKvmSessions.finding-*.cfg` | Properties that fail in the **designed** variant. They document findings, not flag bugs. |
| `OtakKvmSessions.witness-<Name>.cfg` | Non-vacuity: the invariant `W_<Name>` is expected to be violated, which proves the scenario is reachable. 18 files. `witness-SpuriousReturn` sets `HandlerChecksRegistry=FALSE`. |

50 cfg files in total.

## 1. How to run

TLC 2.19 (`tla2tools.jar`), Java 11. Run from `specs/tla/`. Keep `-metadir` outside the
repository (TLC otherwise creates a `states/` directory there), and delete it afterwards.

```
java -Xmx8g -XX:+UseParallelGC -cp tla2tools.jar tlc2.TLC -workers 4 -metadir <tmpdir> -config OtakKvmSessions.fixed.cfg OtakKvmSessions.tla
```

- `-Xmx8g` is what every `fixed*` and `redundant-*` run of revision 2 used. A smaller heap
  was not re-tested in revision 2. Revision 1 saw an `IOException` (insufficient system
  resources) in the liveness phase with the default heap.
- Use `-workers 1` for `shortest-*`, `witness-*` and the buggy invariant configs if you want
  deterministic BFS-shortest traces. Multi-worker counts and traces vary run to run.
- Every cfg sets `CHECK_DEADLOCK FALSE` (the model has intentional terminal states) and uses
  no VIEW and no SYMMETRY (both are unsound or unnecessary for the liveness checks here).
- Do not start two TLC JVMs in the same second. They race on the temporary copy of the
  standard modules (`%TEMP%\Naturals.tla`) and one fails at parse time with a
  `NullPointerException` (exit code 150). Re-run it alone, or stagger the starts by a few
  seconds. This is a tooling race, not a model problem.
- TLC exit codes seen: 0 pass, 12 invariant violated, 13 temporal or action property violated.

## 2. Scope: what is modelled

| Component | Modelled behaviour |
|---|---|
| `LegacyReconnector` | Dial, Attach (outbound), Wait, Teardown, Backoff loop. One reconnector, one current session. |
| `LegacyPeer` | live, dead (TCP dead, pump unaware), lost, disposed. Disposed is also Lost (the code has no Disposed state). |
| `BridgeService` | Pump observe/complete, auto-detach, instance-checked removal, replace-if-Lost on attach, `PeerDetached` raised once, `disposeOnDetach` for inbound sessions, replace-stop (cancel then await the pump, then notify). |
| `PacketRouter` | The id to session map (`reg`). The bridge and router maps are merged into one. |
| Inbound sessions | Arrive any time the network is up and race with outbound ones. |
| Machine ids | Pool `IDS`. Each dial/arrival presents any id in the pool (an MWB peer may present a new id per handshake). |
| `MachineSwitcher` | One switcher thread with separate atomic steps: (a) reachability check (`SwStart`), (b) ownership write (`SwWrite`), cursor Hide (`SwHide`), (c) post-commit re-check (`SwRecheck`), Show after a return (`SwShow`). With `SwitchGateLock=TRUE` (designed) the handler cannot run between these steps (see `PeerDetached` handler below). |
| Remote-edge trigger | `EdgeReturn` (neighbour is Self, ReturnLocal). Neighbour is another remote: the same `SwStart`/`SwWrite`/`SwRecheck` path (gate and post-check apply). The matrix is abstracted as a complete graph. |
| `PeerDetached` handler | `Notify` step: runs any time after the router removal; with `SwitchGateLock=TRUE` only while the switcher is idle. **One atomic step**: it returns control iff the owner equals the detached id and, with `HandlerChecksRegistry=TRUE`, no session is registered under that id (the code's `ReturnLocalIfUnreachable`). With `HandlerChecksRegistry=FALSE` it returns whenever the owner equals the id (the old id-only handler). |
| Cursor hide depth | Optional (`ModelCursor`): refcounted hide depth, clamped at 0 like `CursorParker`. `AtomicCursorEffect=TRUE`: hide depth is set together with the ownership change. `FALSE`: the handler's Show is a separate pending step (`HShow`). |

## 3. Bounds, environment assumptions, fairness

Bounds in the default configs: 3 session slots, 2 machine ids, environment budget 4
(`fixed-outbound-only` uses 5). Larger configs: 4 slots, 3 ids, budget 3 or 4. Slots are
recycled once nothing refers to a disposed session, so the slot count bounds concurrency,
not total sessions. The budget bounds environment events: net down, connection drop, inbound
arrival, user switch, edge return. Results hold **within these bounds only**.

Environment assumptions (all model-only, none verified against a running system):

1. Net down only blocks dials and inbound arrivals. It does not kill established sessions;
   a session dies by `DropClean` (peer notices) or `DropSilent` (TCP dead, pump unaware).
2. `NetUp` is weakly fair, so "faults eventually cease". Liveness therefore means
   "stabilises after faults stop".
3. `Observe` is weakly fair: a dead connection is eventually noticed. This assumes the
   heartbeat write (`LegacyPeer.cs:68`, `:314-337`) makes the write pump fail
   (`:509`). There is no timing bound and the assumption is not verified.
4. All internal actions are weakly fair: reconnector steps, attach, pump observe/complete,
   stop, notify, dispose, recycle, `SwWrite`, `SwHide`, `SwRecheck`, `SwShow`, `HShow`.
5. User and edge actions (`SwStart`, `SwRefuse`, `EdgeReturn`), drops, arrivals and `NetDown`
   have **no** fairness.
6. One switcher thread (the hook thread) plus one handler thread. The handler never throws.
   With `SwitchGateLock=TRUE` the handler and a switch exclude each other: `Notify` is
   enabled only when the switcher is idle. A pending notice simply waits (the code's
   `lock` blocks). Nothing else is gated: router removal (`PumpComplete`), drops, arrivals
   and attach run in the middle of a switch, because they use the bridge's membership
   lock, not `_switchGate`. Starvation of the handler by endless switches is not modelled
   (the environment budget bounds switches; the code's `lock` has no fairness guarantee).
7. Dial is atomic and presents an id from the pool, never `Self`.
8. `HideCursorWhenRemote` is a constant TRUE (the option itself is not modelled).
9. Reachability is **registration**, not liveness. The code's `IsReachable` is
   `router.HasPeer` (`KvmWorker.cs:530`, `PacketRouter.cs:123`): a registered session that is
   already Lost counts as reachable. The model does the same, which is why a dead owner is
   defined as "owner id has no registered session" (`DeadOwner`).

Free slots are indistinguishable, so allocation is deterministic (`Alloc == CHOOSE ...`).
This is a sound symmetry break and is why no SYMMETRY declaration is used.

## 4. Properties

Required names (all present):

| Property | Kind | Meaning in the model |
|---|---|---|
| `TypeOK` | safety | Type invariant. |
| `C_BR_UniqueInstance` | safety | Registry entries are coherent, and at most one attached live session exists per id. Has teeth: `buggy-InstanceCheckedRemove-UniqueInstance` violates it (section 5.2). |
| `C_BR_NoStaleEviction` | safety | Every attached live session is the registered one for its id (a stale completion never evicts a newer session). |
| `C_BR_DetachOnce` | safety | `PeerDetached` for one session is raised at most once (pending plus delivered is at most 1). |
| `C_REC_SingleLive` | safety | The reconnector never holds two live outbound sessions. |
| `C_OWN_GateAtDecision` | safety | `swpc \in {"wr","fx","chk"} => swgate`: whenever the switcher is past the check (a), the check passed, i.e. the id was registered when it ran. Meaning unchanged from the brief. |
| `C_REC_EventuallyReconnects` | liveness | `<>[]OutUp`: a live, attached, registered outbound session exists forever after some point. |
| `C_BR_EventuallyDetached` | liveness | A registered session that is Lost is eventually not registered. |
| `C_OWN_EventuallyReturnsLocal` | liveness | `[](DeadOwner => <>(~DeadOwner))`. `DeadOwner` means ownership is on an id with no registered session (the precondition: a dead owner with no replacement). It is repaired by ReturnLocal, by the id registering again, or by a user move to a registered id. `W_DeadOwner` shows the precondition is reachable. |

Added in revision 2:

| Property | Kind | Meaning in the model |
|---|---|---|
| `C_OWN_NoSpuriousReturn` | safety (ghost history) | The handler never returns control while a **live** session is registered for the detached id. **Near-tautological with `HandlerChecksRegistry=TRUE`**: the ghost is written by the same step whose guard the flag adds, and a returning step implies the id is unregistered. Its content is the pair: the old handler reaches the violation (`buggy-HandlerChecksRegistry`, 11 operations) and the guarded handler still returns control when it should (liveness plus `W_HandlerReturn`). It is not an independent check of the code. |
| `C_OWN_ReturnOnlyIfUnregistered` | action property, every step | A step that moves ownership from a remote back to `Self` has the owner id unregistered in the pre-state, or is `EdgeReturn`. For the handler this restates the guard. For the post-commit re-check and any path added later it is an independent check on the real pre-state. TLC evaluates it inline (no graph phase in safety-only runs); `buggy-HandlerChecksRegistry-action` proves it is evaluated. |

Additional invariants:

| Invariant | Role |
|---|---|
| `C_OWN_CursorMatchesOwner` | At rest (switcher idle, no handler Show pending), the cursor is hidden exactly while a remote owns input. Only with `ModelCursor`. |
| `C_REC_LoopNeverDies`, `C_REC_OutboundAttached`, `C_BR_DoneNotResident`, `C_BR_InboundNotLeaked`, `C_OWN_NoOrphanedOwner` | Safety restatements of the liveness properties and the `DisposeMayKillLoop` mutation. They exist only to obtain BFS-shortest traces. A shortest violation of a restatement shows the cause. It is not TLC's liveness lasso. |
| `C_BR_InboundEventuallyDisposed` | Liveness: an inbound session whose `PeerDetached` was delivered is eventually disposed (or its slot freed). |
| `C_BR_NoDisposedResident` | Strict "never a Disposed session in the router". Expected to fail (finding F5). |

## 5. Results

Spec md5 `8793f2410d1bbc0865a3edd5e4740e96`, TLC 2.19, Java 11, same pinned JAR for every
run. Passing runs used 4 workers. Violation runs used 1 worker, so counts at the stop point
are indicative; liveness counts depend on timing. Error lines are exact. State counts from
revision 1 are not comparable (the handler and gate semantics changed).

### 5.1 Designed variants (expected: no error)

All six check the safety invariants of section 4 (including `C_OWN_NoSpuriousReturn`), the
action property `C_OWN_ReturnOnlyIfUnregistered`, and the liveness properties named.

| Config | Bounds | Also checked | TLC result |
|---|---|---|---|
| `fixed` | 3 slots, 2 ids, EB 4, out+in | `C_BR_EventuallyDetached`, `C_OWN_EventuallyReturnsLocal`, `C_BR_InboundEventuallyDisposed` | No error. 1,746,046 generated, 421,533 distinct, depth 38, 1m47s |
| `fixed-outbound-only` | 3, 2, EB 5, outbound only | all three required liveness | No error. 1,773,099 generated, 359,625 distinct, depth 48, 1m33s |
| `fixed-cursor-atomic` | 3, 2, EB 4, out+in, `ModelCursor` | as `fixed`, plus `C_OWN_CursorMatchesOwner` | No error. 1,746,046 generated, 421,533 distinct, depth 38, 1m57s (same count as `fixed`: hide depth is derived from ownership) |
| `fixed-larger-safety` | 4, 3, EB 4, out+in, `ModelCursor` | no liveness | No error. 20,826,958 generated, 4,919,756 distinct, depth 39, 44s |
| `fixed-larger-liveness` | 4, 3, EB 3, out+in | as `fixed` | No error. 888,594 generated, 263,635 distinct, depth 30, 1m39s |
| `fixed-larger-outbound-liveness` | 4, 3, EB 3, outbound only | all three required liveness | No error. 285,705 generated, 76,786 distinct, depth 33, 19s |

`C_REC_EventuallyReconnects` is checked only in the outbound-only configs. With inbound
sessions enabled it fails in the designed variant (finding F4).
`C_OWN_EventuallyReturnsLocal` holds in all liveness configs, including both larger ones,
with `HandlerChecksRegistry=TRUE` (the guarded handler does not starve the repair).

### 5.1b One defence removed (expected: no error)

| Config | Flags changed from designed | Bounds | TLC result |
|---|---|---|---|
| `redundant-SwitchGateLock` | `SwitchGateLock=FALSE` | 3, 2, EB 4, out+in | No error. 2,049,042 generated, 486,459 distinct, depth 38, 2m10s |
| `redundant-SwitchGateLock-cursor` | `SwitchGateLock=FALSE`, `ModelCursor` | 3, 2, EB 4, out+in | No error. 2,049,042 generated, 486,459 distinct, depth 38, 2m14s |
| `redundant-PostSwitchRecheck` | `PostSwitchRecheck=FALSE` (gate on) | 3, 2, EB 4, out+in | No error. 1,713,846 generated, 413,151 distinct, depth 38, 22s |
| `redundant-AtomicCursorEffect` | `AtomicCursorEffect=FALSE` (gate on), `ModelCursor` | 3, 2, EB 4, out+in | No error. 2,108,804 generated, 512,561 distinct, depth 38, 28s |

`redundant-PostSwitchRecheck` and `redundant-AtomicCursorEffect` check the property subsets
listed in their cfg files (including `C_OWN_EventuallyReturnsLocal` and the action
property), not the full `fixed` set.

### 5.2 Buggy variants (expected: violation; one flag flipped per config)

| Config (flag flipped) | Violated | TLC error line | Distinct states at stop |
|---|---|---|---|
| `buggy-DisposeMayKillLoop` (`DisposeMayKillLoop=TRUE`) | `C_REC_EventuallyReconnects` | `Error: Temporal properties were violated.` | 28,052 |
| `buggy-AutoDetach` (`AutoDetach=FALSE`) | `C_BR_EventuallyDetached` | `Error: Temporal properties were violated.` | 8,769 |
| `buggy-InstanceCheckedRemove` (`=FALSE`) | `C_BR_NoStaleEviction` | `Error: Invariant C_BR_NoStaleEviction is violated.` | 794 (depth 11) |
| `buggy-InstanceCheckedRemove-DetachOnce` (`=FALSE`) | `C_BR_DetachOnce` | `Error: Invariant C_BR_DetachOnce is violated.` | 1,691 (depth 13) |
| `buggy-InstanceCheckedRemove-UniqueInstance` (`=FALSE`, out+in, EB 4) | `C_BR_UniqueInstance` | `Error: Invariant C_BR_UniqueInstance is violated.` | 33,818 (depth 10) |
| `buggy-ReplaceLostOnAttach` (`=FALSE`) | `C_REC_EventuallyReconnects` | `Error: Temporal properties were violated.` | 29,892 |
| `buggy-ReachabilityGate` (`=FALSE`) | `C_OWN_GateAtDecision` | `Error: Invariant C_OWN_GateAtDecision is violated.` | 5 (depth 2) |
| `buggy-ReturnLocalOnDetach` (`=FALSE`) | `C_OWN_EventuallyReturnsLocal` | `Error: Temporal properties were violated.` | 26,419 |
| `buggy-PostSwitchRecheck` (`PostSwitchRecheck=FALSE`, **`SwitchGateLock=FALSE`**) | `C_OWN_EventuallyReturnsLocal` | `Error: Temporal properties were violated.` | 25,507 |
| `buggy-InboundDisposeOnDetach` (`=FALSE`) | `C_BR_InboundEventuallyDisposed` | `Error: Temporal properties were violated.` | 225,755 |
| `buggy-AtomicCursorEffect` (`AtomicCursorEffect=FALSE`, **`SwitchGateLock=FALSE`**, `ModelCursor`) | `C_OWN_CursorMatchesOwner` | `Error: Invariant C_OWN_CursorMatchesOwner is violated.` | 1,459 (depth 12) |
| `buggy-HandlerChecksRegistry` (`HandlerChecksRegistry=FALSE`) | `C_OWN_NoSpuriousReturn` | `Error: Invariant C_OWN_NoSpuriousReturn is violated.` | 73,419 (depth 12) |
| `buggy-HandlerChecksRegistry-action` (same flag) | `C_OWN_ReturnOnlyIfUnregistered` | `Error: Action property C_OWN_ReturnOnlyIfUnregistered is violated.` | 73,419 (depth 12) |

`C_BR_UniqueInstance` now has a demonstrated violation, but only with inbound sessions on:
with `InstanceCheckedRemove=FALSE` the stale pump completion evicts a live inbound session
and a second attach then registers a second live session for the id (9 operations, section 6).
Revision 1 claimed the opposite from an outbound-only probe; that claim was incomplete.
Probes that were **not** kept as cfg files: `InstanceCheckedRemove=FALSE`, outbound only,
EB 5: no violation of `C_BR_UniqueInstance` or `C_REC_SingleLive`. `InstanceCheckedRemove=FALSE`,
out+in, EB 4, `C_REC_SingleLive` alone: no violation (3,606,864 generated, 915,527 distinct,
depth 46). So `C_REC_SingleLive` still has no mutation in this model that violates it.

### 5.3 Findings (violated in the designed variant)

| Config | TLC error line | Distinct states at stop |
|---|---|---|
| `finding-inbound-outbound-collision` (`C_REC_EventuallyReconnects`, inbound on) | `Error: Temporal properties were violated.` | 32,906 |
| `finding-strict-NoDisposedResident` | `Error: Invariant C_BR_NoDisposedResident is violated.` | 81 (depth 6) |

## 6. Shortest counterexamples, as operation sequences

Operations are the names of the TLA+ actions. "Ops" counts actions after the initial state.
Liveness bugs use the matching `shortest-*` safety restatement (1 worker, BFS). The cause is
the sequence; TLC's own liveness lasso for the same flag is longer and ends in a stuttering
or repeating tail. Rows marked "pre-fix" use `SwitchGateLock=FALSE`, the code before the
switch gate.

| Flag | Config used | Violated | Ops | Operation sequence |
|---|---|---|---|---|
| `DisposeMayKillLoop=TRUE` | `shortest-DisposeMayKillLoop` | `C_REC_LoopNeverDies` | 5 | RcDial, Attach, DropClean, RcWait, RcTeardown (dispose throws out of the finally, `rpc = dead`, the loop never dials again) |
| `AutoDetach=FALSE` | `shortest-AutoDetach` | `C_BR_DoneNotResident` | 5 | RcDial, Attach, DropClean, PumpObserve, PumpComplete (pump done; session still registered, no `PeerDetached`) |
| `InstanceCheckedRemove=FALSE` | `buggy-InstanceCheckedRemove` | `C_BR_NoStaleEviction` | 10 | RcDial, Attach, DropClean, RcWait, RcTeardown, RcBackoff, RcDial (new session, same id), PumpObserve (stale pump saw completion), Attach (replaces the Lost one), PumpComplete (stale pump removes **by id** and evicts the new live session) |
| `InstanceCheckedRemove=FALSE` | `buggy-InstanceCheckedRemove-DetachOnce` | `C_BR_DetachOnce` | 12 | The operations above up to Attach, then PumpComplete, StopCancel, StopWait (second `PeerDetached` for the old session) |
| `InstanceCheckedRemove=FALSE` | `buggy-InstanceCheckedRemove-UniqueInstance` | `C_BR_UniqueInstance` | 9 | RcDial, Attach, DropClean, PumpObserve (the stale pump has seen completion), InArrive (inbound, same id), Attach (replaces the Lost session), PumpComplete (the stale pump removes **by id** and evicts the live inbound session), InArrive (another inbound, same id), Attach (registers while the first inbound session is still live: two live sessions for one id) |
| `ReplaceLostOnAttach=FALSE` | `shortest-ReplaceLostOnAttach` | `C_REC_OutboundAttached` | 8 | RcDial, Attach, DropClean, RcWait, RcTeardown, RcBackoff, RcDial (same id), Attach (refused: the old session is Lost but its pump has not completed, so it is still registered; the new outbound session stays live and unattached) |
| `ReachabilityGate=FALSE` | `buggy-ReachabilityGate` | `C_OWN_GateAtDecision` | 1 | SwStart on an id nobody registered |
| `ReturnLocalOnDetach=FALSE` | `shortest-ReturnLocalOnDetach` | `C_OWN_NoOrphanedOwner` | 9 | RcDial, Attach, DropClean, PumpObserve, SwStart, SwWrite, SwRecheck (passes: the Lost session is still registered), PumpComplete, Notify (handler disabled). Ownership stays on a removed id |
| `PostSwitchRecheck=FALSE` (pre-fix) | `shortest-PostSwitchRecheck` | `C_OWN_NoOrphanedOwner` | 9 | RcDial, Attach, DropClean, PumpObserve, **SwStart (a: id registered)**, **PumpComplete (router removes the id)**, **Notify (handler: ownership is still Self, does nothing)**, **SwWrite (b: ownership := dead id)**, SwRecheck (skipped by the flag). Ownership stays on the dead id and nothing is pending to repair it |
| `InboundDisposeOnDetach=FALSE` | `shortest-InboundDisposeOnDetach` | `C_BR_InboundNotLeaked` | 6 | InArrive, Attach, DropClean, PumpObserve, PumpComplete, Notify (the session is never disposed) |
| `AtomicCursorEffect=FALSE` (pre-fix) | `buggy-AtomicCursorEffect` | `C_OWN_CursorMatchesOwner` | 11 | RcDial, Attach, DropClean, PumpObserve, SwStart, PumpComplete, SwWrite (own := dead id, Hide still pending), Notify (handler: own := Self, Show queued), HShow (Show at depth 0: clamped no-op), SwHide (depth 0 to 1), SwRecheck (ownership is already Self: no-op). Result: ownership is Self and the cursor stays hidden |
| `HandlerChecksRegistry=FALSE` | `buggy-HandlerChecksRegistry` | `C_OWN_NoSpuriousReturn` | 11 | RcDial, Attach, DropClean, PumpObserve, PumpComplete (the old session's detach is now pending), InArrive, Attach (an inbound session registers under the same id), SwStart, SwWrite, SwRecheck (the user switches to the healthy new session; the re-check passes), Notify (the old handler returns control from a healthy live owner) |

Findings (designed variant):

| Finding | Config | Ops | Operation sequence |
|---|---|---|---|
| F4 collision | `shortest-finding-inbound-outbound-collision` (`C_REC_OutboundAttached`) | 4 | RcDial (id i1), InArrive (id i1), Attach (the inbound one wins the id), Attach (the outbound one is refused and stays live and unattached) |
| F5 strict resident | `finding-strict-NoDisposedResident` | 5 | RcDial, Attach, DropClean, RcWait, RcTeardown (disposes a session that is still registered) |

### 6.1 Which switcher defence is sufficient on its own (model-only)

Three defences cover the post-commit race and the cursor race: the gate (`SwitchGateLock`),
the post-commit re-check (`PostSwitchRecheck`) and the ownership-derived cursor effect
(`AtomicCursorEffect`). TLC found each one individually removable while the other two stay on
(rows 2 to 4), and the two non-gate defences needed only when the gate is off (rows 5 and 6).
Gate-only and re-check-only combinations were not run:

| `SwitchGateLock` | `PostSwitchRecheck` | `AtomicCursorEffect` | TLC | Config |
|---|---|---|---|---|
| TRUE | TRUE | TRUE | pass | `fixed`, `fixed-cursor-atomic` |
| FALSE | TRUE | TRUE | pass | `redundant-SwitchGateLock`, `-cursor` |
| TRUE | FALSE | TRUE | pass | `redundant-PostSwitchRecheck` |
| TRUE | TRUE | FALSE | pass | `redundant-AtomicCursorEffect` |
| FALSE | FALSE | TRUE | liveness violated | `buggy-PostSwitchRecheck` |
| FALSE | TRUE | FALSE | `C_OWN_CursorMatchesOwner` violated | `buggy-AtomicCursorEffect` |

Why, in the model: with the gate on, the handler runs only after a switch has finished.
A removal that races with the switch leaves a pending notice, and that notice sees the
written owner and repairs it, so the re-check is not needed. The F6 cursor race needs the
handler to run between `SwWrite` and `SwHide`, which the gate forbids. Without the gate
the handler can interleave and both defences are needed. The handler itself stays
load-bearing in every row (`buggy-ReturnLocalOnDetach` fails with the gate on): the
re-check passes for a session that is Lost but still registered.

What this does **not** show:

- The gate's own purpose. The model passes without it, so the argument for the gate rests
  on the code-level check-then-act split (G2) and on the unit tests, not on TLC.
- G2 itself. The model's handler reads the owner and returns control in one atomic step by
  assumption, so a handler that checks and acts in separate steps is not represented.
- That the code needs the re-check or the atomic cursor effect. They are redundant in the
  model only because every removal in the model raises `PeerDetached` exactly once after the
  router removal. The code has a removal path that raises no notice (`DisposeAsync`,
  `BridgeService.cs:224-259`, shutdown only) and I did not model it. Keeping the re-check is
  a code-review decision; the model neither requires nor forbids it.
- Deadlock-freedom of the lock (G8).

## 7. Non-vacuity witnesses

Each `W_*` invariant is **expected to be violated**. A violation proves the scenario is
reachable in the model, so the properties above are not passing on an empty state space.
All 18 are violated (1 worker, `Ghosts = TRUE`, budget 4; `witness-SpuriousReturn` has
`HandlerChecksRegistry=FALSE`, every other witness has the designed flags).

Evidence that the registry-checking handler is not vacuous (revision 2 change):

- `W_HandlerReturn` (designed flags): the guarded handler still returns control from a dead,
  unregistered owner (9 operations).
- `W_DeadOwner`: the precondition of `C_OWN_EventuallyReturnsLocal` is reachable (7 operations),
  and `buggy-ReturnLocalOnDetach` shows the property fails when the handler is removed.
- `W_LateDetachKept` (designed flags) and `W_SpuriousReturn` (flag FALSE) have the **same**
  11-operation trace. Only the flag differs: the guard suppresses exactly the old spurious
  return. The first records that the guard fired and kept control.
- `buggy-HandlerChecksRegistry` and its `-action` variant show both checks fire when the flag
  is FALSE.

| Witness | Scenario reached | Trace states | Operation sequence |
|---|---|---|---|
| `W_OutAttached` | Outbound session attached and live | 3 | RcDial, Attach |
| `W_Refused` | Gate refuses an unregistered id | 2 | SwRefuse |
| `W_OwnerRemote` | A remote owns input | 5 | RcDial, Attach, SwStart, SwWrite |
| `W_OutRefused` | Outbound attach refused by a live inbound session | 5 | RcDial, InArrive, Attach, Attach |
| `W_InRefused` | Inbound attach refused by a live outbound session | 5 | RcDial, Attach, InArrive, Attach |
| `W_DisposeThrow` | A throwing dispose is swallowed by the guarded catch | 6 | RcDial, Attach, DropClean, RcWait, RcTeardown |
| `W_Replace` | Replace-if-Lost on attach | 6 | RcDial, Attach, DropClean, InArrive, Attach |
| `W_Notified` | `PeerDetached` delivered | 7 | RcDial, Attach, DropClean, PumpObserve, PumpComplete, Notify |
| `W_EdgeReturn` | Remote-edge push with neighbour Self | 7 | RcDial, Attach, SwStart, SwWrite, SwRecheck, EdgeReturn |
| `W_InboundDisposed` | Bridge disposes a detached inbound session | 8 | InArrive, Attach, DropClean, PumpObserve, PumpComplete, Notify, DisposeOwned |
| `W_Redial` | Reconnector dials a second time | 8 | RcDial, Attach, DropClean, RcWait, RcTeardown, RcBackoff, RcDial |
| `W_StaleDrop` | A stale pump completion is dropped by the instance check | 8 | RcDial, Attach, DropClean, PumpObserve, InArrive, Attach, PumpComplete |
| `W_DeadOwner` | Ownership sits on an id with no registered session | 8 | RcDial, Attach, DropClean, PumpObserve, SwStart, PumpComplete, SwWrite |
| `W_RecheckReturn` | Post-commit re-check returns control | 9 | RcDial, Attach, DropClean, PumpObserve, SwStart, PumpComplete, SwWrite, SwRecheck |
| `W_RemoteToRemote` | Switch from one remote to another (remote-edge `MoveOn`) | 9 | RcDial, Attach, SwStart, InArrive, Attach, SwWrite, SwRecheck, SwStart |
| `W_HandlerReturn` | Handler returns control from a dead owner | 10 | RcDial, Attach, DropClean, PumpObserve, SwStart, SwWrite, SwRecheck, PumpComplete, Notify |
| `W_SpuriousReturn` (flag FALSE) | Old handler returns control although a healthy session now owns the id (F3) | 12 | same 11 operations as `buggy-HandlerChecksRegistry` (section 6) |
| `W_LateDetachKept` | The registry guard kept control for a healthy owner (F3 fixed) | 12 | identical to `W_SpuriousReturn` |

Trace states include the initial state. Note `W_HandlerReturn` no longer has the handler
running in the middle of a switch: with the gate on, the shortest path completes the switch
first.

## 8. Model to implementation mapping

Working tree of 2026-10-07 (re-grepped for revision 2); lines move because background edits
are in progress.

| Model action or variable | Implementation | Fidelity note |
|---|---|---|
| `RcDial`, `RcDialFail`, id pool | `LegacyReconnector.cs:248-276` (`RunLoopAsync`; `TryConnectRoundAsync` def `:196`, call `:265`); failure path `:294-315`; per-handshake id: doc comment `KvmWorker.cs:845-851` | Dial atomic. Id choice nondeterministic. |
| `Attach` (outbound) | `KvmWorker.cs:471-485` (`AttachPeer` `:477`, `EnsurePeerInMatrix` `:478`, exception swallowed `:480-483`); `LegacyReconnector.cs:278` | Reconnector continues to wait whether or not attach succeeded. |
| `Attach` (inbound) | `KvmWorker.cs:817-843` (`PumpAcceptedAsync`; `AttachPeer(..., disposeOnDetach: true)` `:832`; dispose on failure `:838`) | |
| `Attach` body: duplicate throws, replace-if-Lost | `BridgeService.cs:84-123` (membership lock `:91-107`, rule `:93-103`: check `:95`, `TryRemove` `:100`, `RemovePeer` `:101`; `AddPeer` `:105`; `_pumps[...]` `:106`; pump start `:109`; stop replaced `:121`) | Replace is one step in the model; two router operations in code (`:101` then `:105`), see G3. |
| `reg` (id to session) | `BridgeService._pumps` `:40` plus router `_peers` (`PacketRouter.cs:27`): `AddPeer` `:82-92`, `RemovePeer(IPeer)` `:110-120` (instance-checked), `RemovePeer(MachineId)` `:94-103` (by id, the `InstanceCheckedRemove=FALSE` mutation), `HasPeer` `:123` (lock-free `ContainsKey`) | Two maps merged into one. The router file has no locks. |
| `InstanceCheckedRemove` | `BridgeService.cs:162` (`TryRemove(KeyValuePair)`), `:165` | |
| `DropClean`, `DropSilent`, `Observe` | `LegacyPeer.cs:123-148` (state property; Lost completes `Incoming`); read-pump finally `:452-456`; write-pump failure `:509`; `IsTcpConnected` `:162`; heartbeat `:68`, `:314-337` | `Observe` fairness is an assumption (section 3). |
| `RcWait` | `LegacyReconnector.cs:285`, `WaitForPeerDropAsync` `:378-401` (1 s poll) | Untimed in the model. |
| `RcTeardown` | `LegacyReconnector.cs:316-335` (guarded dispose `:326`); `LegacyPeer.cs:519-559` (`DisposeAsync` `:519`, `DisposeCoreAsync` `:532`, bounded waits `:542-545`, `PumpShutdownTimeout` `:61`) | `DisposeMayKillLoop=TRUE` is the guard removed: the historical bug named in the comment at `:318-321`. |
| `RcBackoff` | `LegacyReconnector.cs:342-375`; `BackoffFor` `:166` | `NotifyNetworkResume` (`:148`) not modelled. |
| `PumpObserve`, `PumpComplete` | `BridgeService.cs:298-336` (`RunAsync`, `_onCompleted` `:335`); `OnPumpCompleted` `:157-181` (membership lock `:160-167`) | `AutoDetach=FALSE` means this body does not run. The router removal is under the membership lock, **not** `_switchGate`. |
| `StopCancel`, `StopWait` | `BridgeService.cs:121`, `:183-188`, `:338-358` | |
| `Notify` (handler runs here) | `BridgeService.cs:183-209` (`PeerDetached?.Invoke` `:196`, outside the membership lock; handler failure swallowed `:198-203`); `SessionLossHandler.cs:56-77` (`OnPeerDetached` `:56`, `_returnLocalIfUnreachable(peer.Id)` `:60`, siblings `:68-76`); wiring `KvmWorker.cs:535-540` (lambda `:536`) | The model's handler is one atomic step. In the code the atomic unit is `ReturnLocalIfUnreachable` (below). |
| `Notify` guard and act | `MachineSwitcher.cs:311-322` (`ReturnLocalIfUnreachable`: lock `:313`, condition `:315`: owner is not `id`, or `id` is not remote, or `IsReachable(id)`; act `SwitchTo(Self)` `:320`); `IsReachable` `:344` is `router.HasPeer` (`KvmWorker.cs:530`) | `HandlerChecksRegistry=TRUE`. `FALSE` is the old id-only handler. Hit by the model: owner equals id (own = id) and `reg[id] = NoSess`. |
| `SwitchGateLock` | `MachineSwitcher.cs:46` (`_switchGate`, reentrant Monitor); `lock` at `:222` (`OnRemoteEdgeHit`), `:313` (`ReturnLocalIfUnreachable`), `:331` (`ToggleAllPcMode`), `:348` (`SwitchTo`) | Every entry that writes ownership takes it. The model makes `Notify` wait for an idle switcher. |
| `DisposeOwned` | `BridgeService.cs:205-208`, `:211-222` | |
| `SwStart` (a) | `MachineSwitcher.cs:354-360` (`SwitchToLocked`, check `:356`, `Refuse` `:358`); `isReachable: router.HasPeer` `KvmWorker.cs:530` | |
| `SwWrite` (b) | `MachineSwitcher.cs:362` (`_ownership.SwitchTo`, the only caller); `CursorOwnership.cs:46-64` (lock `:50`, `Switched` raised after the lock `:64`) | |
| `SwHide` | `MachineSwitcher.cs:395` and `:419` (`ApplyCursorVisibility`, def `:435-445`, `hide = HideCursorWhenRemote && owner != Self`; `_cursorHidden` `:48-49` guarded by the gate); `CursorParker.HideCursor` `:597` | Mirrors the managed counter, not the OS counter. `AtomicCursorEffect=TRUE` is this derivation. |
| `SwRecheck` (c) | `MachineSwitcher.cs:407-415` (`ReturnLocal(Revert)` `:413`) | Nested call re-enters the gate and hits the `previous == target` no-op (`:363-373`) when the handler already returned. |
| `SwShow` | `MachineSwitcher.cs:419` (via `ApplyCursorVisibility`, only on change); `CursorParker.ShowCursor` `:605` | Clamp at 0 (`:612-614`) matches the model. |
| `EdgeReturn` | `MachineSwitcher.cs:218-258` (remote edge, neighbour Self: `SwitchTo(Self)` `:251`, `PlaceLocalCursorAtEntry` `:257`); self-slot hotkey `:283`; `InputEngine.cs:297-314` | |
| Remote to remote | `MachineSwitcher.cs:261` (remote edge `MoveOn` log `:266`), `:203` (local edge), `:290` (hotkey; `KvmWorker.cs:560-566`) | Matrix abstracted to a complete graph. |
| Callbacks under the gate (not modelled) | `_sendRemote` `:390` (wired `KvmWorker.cs:526`); `_parkLocalCursor` `:394` (`KvmWorker.cs:527`); `RemoteEntered` `:399` (`InputEngine.cs:81`, `:86`); `Switched` handler `InputEngine.cs:102`, `:105` | See G8. |

## 9. Findings and gap analysis

### 9.1 Findings

"[model]" is a TLC result. "[code]" is observed by reading, not by running anything.
Status words: "fixed in code" means the working tree contains the change and the named unit
test; it does not mean I ran that test or that the code matches the model.

- **F1 [model, code]. The post-commit race exists without the gate and without the
  re-check.** `buggy-PostSwitchRecheck` (gate off, re-check off) reproduces the race exactly
  as briefed (section 6). Code: router removal (`BridgeService.cs:165`) precedes
  `PeerDetached` (`:196`); gate `MachineSwitcher.cs:356`; write `:362`; re-check `:407-415`.
  In the current code the gate and the re-check are both present; the model finds either
  one sufficient alone (section 6.1). The model assumes the router lookup and the removal
  are sequentially consistent, which `ConcurrentDictionary` should provide; not verified.
- **F2 [model]. Without the gate, the re-check alone and the handler alone are each
  insufficient.** `ReturnLocalOnDetach=FALSE` fails (the re-check passes for a session that
  is Lost but still registered). `PostSwitchRecheck=FALSE` with the gate off fails (the
  handler ran before the write). With the gate on the handler is sufficient and the re-check
  is defence in depth in the model; the handler stays load-bearing in both cases.
- **F3 [model, code]. Fixed in code. The id-keyed handler could bounce control home from a
  healthy session.**
  - Before: the handler compared ids only; a late `PeerDetached` for a replaced session
    returned control although a healthy session with the same id owned input
    (`W_SpuriousReturn`, 12 trace states).
  - Code now: `SessionLossHandler.OnPeerDetached` calls `ReturnLocalIfUnreachable(id)`
    (`SessionLossHandler.cs:60`, `MachineSwitcher.cs:311-322`), which returns control only if
    `id` still owns input and has no registered session.
  - Unit tests: `SessionLossHandlerTests.LateDetachOfReplacedSession_KeepsHealthyOwner`,
    `MachineSwitcherAtomicityTests.ReturnLocalIfUnreachable_SameIdStillLive_KeepsOwner`.
  - Model: `HandlerChecksRegistry=TRUE` in all `fixed*` configs. Regression witnesses:
    `buggy-HandlerChecksRegistry` and `-action` (flag FALSE, 11 operations),
    `witness-SpuriousReturn` (flag FALSE) and `witness-LateDetachKept` (flag TRUE, same trace).
  - Residual: reachability is registration, not liveness (section 3, assumption 9), and G3
    (the lock-free `HasPeer` can see an id momentarily unregistered during a replace) is not
    modelled.
- **F4 [model, code]. A live inbound and a live outbound session with the same remote id
  collide.** The later attach is refused. An outbound loser stays connected but unrouted and the
  reconnector waits on it until its TCP drops (`KvmWorker.cs:480-483` swallows the exception;
  `LegacyReconnector.cs:285`). Consequently `C_REC_EventuallyReconnects` (as stated: a
  registered outbound session) is **false in the designed variant when inbound sessions are
  enabled** and holds only in the outbound-only configs. Whether `OutUp` should hold in that
  case is a specification question (the peer is reachable through the inbound session). **Still
  open; I did not choose an answer.**
  - Code since then: a refused session is closed (#7, 1007), so an outbound loser no longer
    stays unrouted. Since #46 the bridge keeps a second live session with the same id as the
    **standby** of the first instead of refusing it, and promotes it when the primary is lost
    (`BridgeService.AttachPeer` / `OnPumpCompleted` → `PacketRouter.ReplacePeer`); only a third
    live session is refused. **The model is not updated**: it still allows one session per id,
    so it neither represents the standby nor checks the promotion (see G9). The F4 counterexample
    describes the old code.
- **F5 [model, code]. "Never a Disposed session in the router" is false.** `RcTeardown`
  disposes the peer (`LegacyReconnector.cs:326`) while the bridge still holds it, because the
  bridge only unregisters when the pump completes. A Lost or Disposed session can be resident
  transiently. The gate and the handler tolerate it (F2); enforcing the strict reading would be a
  specification change. Unchanged.
- **F6 [model, code]. Fixed in code. Cursor hide/show was not atomic with ownership.**
  - Before: the handler's Show could run between the ownership write and the Hide.
    `ShowCursor` at depth 0 is a clamped no-op, Hide then raised the depth to 1 with ownership
    already Self, and the nested `ReturnLocal` from the re-check was a `previous == target`
    no-op that issued no Show. The cursor stayed hidden while local.
  - Code now: visibility is derived from ownership by `ApplyCursorVisibility`
    (`MachineSwitcher.cs:435-445`, called at `:395` and `:419`), `_cursorHidden` is guarded by
    the gate (`:48-49`), and the only caller of `CursorParker.HideCursor`/`ShowCursor` in
    `src/` is the switcher's default `setCursorHidden` (`:125-134`).
  - Unit tests: `MachineSwitcherAtomicityTests.ReturnRacingTheHide_LeavesCursorVisibleWhileLocal`,
    `CursorVisibility_FollowsOwnership`, `SwitchRevertedByRecheck_LeavesCursorVisible`.
  - Model: `AtomicCursorEffect=TRUE` is the designed default (`fixed-cursor-atomic`,
    `fixed-larger-safety`). `buggy-AtomicCursorEffect` (with `SwitchGateLock=FALSE`) is the
    regression witness and reproduces the race in 11 operations. With the gate on the race is
    unreachable even with `AtomicCursorEffect=FALSE` (`redundant-AtomicCursorEffect`), so the
    model cannot say which of the two code changes matters.

### 9.2 Gaps between the model and the code

Atomicity:

- **G1. `RcTeardown` is atomic in the model.** Real dispose runs in steps with up to two
  2 s bounded waits and a socket close (`LegacyPeer.cs:532-559`). `Lost` is set by the read
  pump's finally (`:452-456`) or the write-pump failure (`:509`), not by dispose. The model
  does not represent dispose finishing before `Lost` is set.
- **G2. Closed in code: the handler is atomic under the switch gate.** `ReturnLocalIfUnreachable`
  reads the owner and the reachability and performs the return under one `lock (_switchGate)`
  (`MachineSwitcher.cs:311-322`); unit test
  `MachineSwitcherAtomicityTests.SwitchRacingTheLossCheck_IsNotUndoneByIt`. **TLC does not
  independently show this**: the model's handler is one atomic step by assumption
  (section 6.1), and `redundant-SwitchGateLock` passes without the gate. The old split
  check-then-act handler (`ActiveMachine` read, then `ReturnLocal`) is not representable.
- **G3. Replace is atomic in the model.** Since #46 the bridge replaces a Lost session and
  promotes a standby with `PacketRouter.ReplacePeer`, one compare-and-swap of the instance, so
  `HasPeer` never sees the id unregistered on those paths (`PacketRouterTests.ReplacePeer_*`). The
  text below describes the code before #46. In that code `RemovePeer` (`BridgeService.cs:101`)
  and `AddPeer` (`:105`) were separate router operations inside the membership lock, and
  `HasPeer` takes no lock (`PacketRouter.cs:123`). A concurrent gate, re-check or handler check
  can see the id momentarily unregistered and refuse, revert or return a switch spuriously.
  Safe direction, a UX bounce. Not modelled. This is the remaining route to a spurious return
  after the F3 fix.
- **G4. Largely closed in code: the `Switched` event.** It is still raised after the ownership
  lock is released (`CursorOwnership.cs:64`), but the only caller of
  `_ownership.SwitchTo` is `MachineSwitcher.cs:362`, which runs under `_switchGate`, so the
  event is serialised with every switch. `InputEngine.OnOwnershipSwitched` (`:105`) is not
  modelled.
- **G5. Largely closed in code: stale reads in the edge handlers.** `OnRemoteEdgeHit` now
  reads the owner under the gate (`MachineSwitcher.cs:222-228`). `OnEdgeHit` (`:195`) and
  `SwitchToIndex` (`:276`) still read the matrix outside the gate, so a matrix edit in between
  can pick a stale neighbour; the reachability check still runs under the gate. The matrix is
  a complete graph in the model.

Concurrency:

- **G6. Largely closed in code: one serialised switcher.** All four ownership-writing entry
  points take the gate (section 8). The model has one switcher program counter plus the
  handler, which matches that only if no other path writes ownership; the grep found none
  (`MachineSwitcher.cs:362` is the only call). I did not trace other threads that could call
  the public methods concurrently; the gate makes that safe by construction.
- **G7. Cursor depth is one counter.** The model copies `CursorParker._hideDepth`. The Win32
  display counter behind `ShowCursor` may be per-thread; not verified.
- **G8. New: the gate now spans callbacks, and holding it across them is not modelled.**
  `SwitchToLocked` holds `_switchGate` while it calls out:
  - `_sendRemote` (`MachineSwitcher.cs:390`, wired to `router.DispatchLocalAsync` fire-and-forget at
    `KvmWorker.cs:526`; `PacketRouter.cs:129`, no locks in the router file);
  - `_parkLocalCursor` (`:394`, `SetCursorPosPx`, `KvmWorker.cs:527`);
  - `RemoteEntered` (`:399`; `InputEngine.OnRemoteEntered` `:86` resets the remote pointer under
    `RemotePointerAccumulator._gate`);
  - the `Switched` event raised from `CursorOwnership.SwitchTo` (`CursorOwnership.cs:64`;
    `InputEngine.OnOwnershipSwitched` `:105`);
  - `_setCursorHidden` (`CursorParker`).

  **Deadlock-freedom rests on code review, not on TLC.** What I read: `PeerDetached` is raised
  outside the bridge's membership lock (`BridgeService.cs:196`, after the lock block `:160-167`),
  so the handler takes `_switchGate` without holding the membership lock; the router has no
  locks; the callbacks above take only leaf locks (`RemotePointerAccumulator._gate`,
  `CursorOwnership._gate`) whose critical sections call nothing back. I did not enumerate every
  subscriber of every event or every lock in the process.

  One latency observation, not a deadlock: the remote-edge path reads the matrix while holding
  the gate (`MachineSwitcher.cs:242`) and `MatrixStore.Current` takes `MatrixStore._gate`, whose
  commit path writes the matrix file synchronously (`MatrixStore.cs:205`, under that lock). A
  peer attach that edits the matrix can therefore delay a hook-thread switch for the length of a
  file write. Not modelled.

Missing transitions and components:

- **G9. Standby sessions (#46).** The bridge holds up to two live sessions per id: a primary in
  the router and a standby whose events it delivers as the primary's, dropping the second copy of
  an event once both have carried events (`RecentEventKeys`), and serialising one machine's
  deliveries (`DispatchGate`). Losing the primary promotes the standby; `PeerDetached` for the old
  primary is raised after the delivery in progress, and losing the standby raises none. None of
  this is in the model: `Attach` admits one session per id. Covered by `BridgeServiceTests` and
  `BridgeDiagnosticsTests` only.

- Explicit `DetachPeerAsync` (`BridgeService.cs:130-150`) and `DisposeAsync` (`:224-259`).
  `DisposeAsync` removes peers from the router without raising `PeerDetached`.
- ALL PC mode (`MachineId.None`, `ToggleAllPcMode` `MachineSwitcher.cs:329-340`): not gated by
  reachability and not handled by the loss handler.
- Native (QUIC) peers through the same bridge: `PeerState` semantics may differ.
- Handler failure: `FinishDetachAsync` swallows handler exceptions (`BridgeService.cs:198-203`).
  If `ReturnLocalIfUnreachable` threw, ownership would stay on the dead id; the model assumes
  it cannot.
- `EnsurePeerInMatrix` after attach (`KvmWorker.cs:478`, `:833`), sibling re-placement
  (`SessionLossHandler.cs:68-76`), EasyMouse, `ReleaseResources`, and `NotifyNetworkResume`.
- Time: backoff ladder, 1 s drop poll, 100 ms remote-edge throttle (`InputEngine.cs:295-297`).
  The model is untimed, so weak fairness stands in for "eventually".

Evidence limits:

- Results hold within the bounds in section 3 only; larger bounds were checked for the designed
  variants (section 5.1), not for the buggy ones (each already fails at the small bounds).
- `C_REC_SingleLive` has no mutation that violates it (section 5.2).
  `C_BR_UniqueInstance` has one, and only with inbound sessions on.
- `C_OWN_NoSpuriousReturn` is near-tautological with the fixed flag (section 4).
- Liveness depends on the weak-fairness set in section 3. Dropping the `Observe` fairness would
  let a `DropSilent` session stay dead forever and fail `C_REC_EventuallyReconnects`; this is the
  heartbeat assumption, not a verified property.
