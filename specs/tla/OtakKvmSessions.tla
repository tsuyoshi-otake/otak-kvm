---------------------------- MODULE OtakKvmSessions ----------------------------
(***************************************************************************)
(* Model of otak-kvm runtime session / ownership logic.                    *)
(*                                                                         *)
(*   LegacyReconnector  Dial -> Attach -> Wait -> Teardown -> Backoff      *)
(*   LegacyPeer         live -> (dead) -> lost -> disposed                 *)
(*   BridgeService      pump, auto-detach, replace-if-Lost, PeerDetached   *)
(*   PacketRouter       id -> session map (same lock as the bridge map)    *)
(*   MachineSwitcher    check (a) / write (b) / cursor effect / recheck (c)*)
(*                      all under _switchGate (SwitchGateLock)             *)
(*   SessionLossHandler PeerDetached -> ReturnLocalIfUnreachable(id):      *)
(*                      owner == id and id not registered => ReturnLocal,  *)
(*                      one atomic step under the same gate                *)
(*                                                                         *)
(* One specification, many behaviours: every "design flag" below is TRUE   *)
(* in the designed (fixed) variant, except DisposeMayKillLoop, where TRUE  *)
(* is the historical bug.  A buggy cfg flips exactly one flag.             *)
(*                                                                         *)
(* This is a MODEL.  Nothing here proves the C# implementation conforms;   *)
(* see README.md for the model-to-code mapping and the gap analysis.       *)
(***************************************************************************)
EXTENDS Naturals, FiniteSets

CONSTANTS
    SESS,                    \* session slots (recycled; see Recycle)
    IDS,                     \* machine ids a remote may present (never Self)
    Self,                    \* ownership value meaning "this machine"
    NoSess, NoId,            \* "none" markers
    EnvBudget,               \* bound on environment events (net down, drop, arrival, user switch)
    OutboundEnabled,         \* the reconnector exists
    InboundEnabled,          \* inbound sessions may arrive (LegacyTcpServer)
    ModelCursor,             \* model CursorParker hide/show
    Ghosts,                  \* record ghost events for non-vacuity witnesses
    \* ---- design flags (TRUE = designed behaviour) ----
    DisposeMayKillLoop,      \* BUG when TRUE: a throwing DisposeAsync escapes the finally and ends the loop
    AutoDetach,              \* pump completion removes the session and raises PeerDetached
    InstanceCheckedRemove,   \* removal is TryRemove(KeyValuePair(id, instance)), not by id
    ReplaceLostOnAttach,     \* AttachPeer replaces a registered session that is already Lost
    InboundDisposeOnDetach,  \* bridge disposes inbound sessions (disposeOnDetach: true)
    ReachabilityGate,        \* SwitchTo(remote) refuses ids that are not registered
    ReturnLocalOnDetach,     \* PeerDetached handler: owner == id => ReturnLocal
    PostSwitchRecheck,       \* SwitchTo re-validates reachability after the ownership write
    AtomicCursorEffect,      \* cursor visibility derived from ownership, applied together with it
    SwitchGateLock,          \* MachineSwitcher._switchGate: a whole switch (a..c) and the handler's
                             \* check+return exclude each other (FALSE = code before the gate)
    HandlerChecksRegistry    \* handler returns control only if no session with that id is registered
                             \* (FALSE = old id-only handler: returns whenever owner == id)

ASSUME /\ IsFiniteSet(SESS) /\ IsFiniteSet(IDS) /\ EnvBudget \in Nat
       /\ Self \notin IDS /\ NoId \notin IDS /\ NoSess \notin SESS
       /\ {OutboundEnabled, InboundEnabled, ModelCursor, Ghosts, DisposeMayKillLoop,
           AutoDetach, InstanceCheckedRemove, ReplaceLostOnAttach, InboundDisposeOnDetach,
           ReachabilityGate, ReturnLocalOnDetach, PostSwitchRecheck, AtomicCursorEffect,
           SwitchGateLock, HandlerChecksRegistry}
          \subseteq BOOLEAN

VARIABLES
    net, eb,                 \* network, remaining environment budget
    sst, sid, skd, sat,      \* per slot: state, presented id, kind, attach phase
    pst, stp, pn, nt, dq,    \* per slot: pump, replace-stop phase, pending/delivered PeerDetached, pending dispose
    reg,                     \* router/bridge map: id -> session
    rpc, rsess,              \* reconnector program counter and its current session
    own, swpc, swt, swgate,  \* ownership, switcher thread pc/target/gate-at-check
    hd, hfx,                 \* cursor hide depth, pending handler Show effects
    gh                       \* ghost events (witnesses only)

vars == <<net, eb, sst, sid, skd, sat, pst, stp, pn, nt, dq, reg,
          rpc, rsess, own, swpc, swt, swgate, hd, hfx, gh>>

sessV == <<sst, sid, skd, sat>>
brV   == <<pst, stp, pn, nt, dq, reg>>
rcV   == <<rpc, rsess>>
swV   == <<own, swpc, swt, swgate>>
curV  == <<hd, hfx>>

(***************************************************************************)
(* Helpers                                                                 *)
(***************************************************************************)
GhostEvents == {"dial1", "redial", "replace", "staleDrop", "evict", "outRefused", "inRefused",
                "refused", "recheckReturn", "handlerReturn", "spuriousReturn", "lateDetachKept",
                "edgeReturn", "remoteToRemote", "disposeThrowCaught", "inboundDisposed"}

GH(e) == gh' = IF Ghosts THEN gh \cup {e} ELSE gh

\* Unconditional history entry: used only for "spuriousReturn", which C_OWN_NoSpuriousReturn
\* checks even when Ghosts = FALSE (it stays empty in every designed run, so no state growth).
GHF(e) == gh' = gh \cup {e}

Spend == /\ eb > 0
         /\ eb' = eb - 1

\* IsLive: PeerState != Lost.  "dead" = TCP dead but the read pump has not noticed yet.
IsLive(s) == sst[s] \in {"live", "dead"}
\* IsLost: PeerState.Lost, Incoming completed.  Disposed peers are Lost (there is no Disposed state).
IsLost(s) == sst[s] \in {"lost", "disposed"}
Registered(s) == /\ sst[s] # "free"
                 /\ sid[s] # NoId
                 /\ reg[sid[s]] = s

FreeSlots == {s \in SESS : sst[s] = "free"}
\* Free slots are indistinguishable, so allocate deterministically (sound slot-symmetry breaking).
Alloc == CHOOSE s \in SESS : sst[s] = "free"

(***************************************************************************)
(* Environment                                                             *)
(***************************************************************************)
NetDown == /\ net = "up"
           /\ Spend
           /\ net' = "down"
           /\ UNCHANGED <<sessV, brV, rcV, swV, curV, gh>>

NetUp == /\ net = "down"
         /\ net' = "up"
         /\ UNCHANGED <<eb, sessV, brV, rcV, swV, curV, gh>>

DropClean(s) == /\ sst[s] = "live"
                /\ Spend
                /\ sst' = [sst EXCEPT ![s] = "lost"]
                /\ UNCHANGED <<net, sid, skd, sat, brV, rcV, swV, curV, gh>>

DropSilent(s) == /\ sst[s] = "live"
                 /\ Spend
                 /\ sst' = [sst EXCEPT ![s] = "dead"]
                 /\ UNCHANGED <<net, sid, skd, sat, brV, rcV, swV, curV, gh>>

\* The read pump eventually notices a dead connection (assumes keepalive / RST).
Observe(s) == /\ sst[s] = "dead"
              /\ sst' = [sst EXCEPT ![s] = "lost"]
              /\ UNCHANGED <<net, eb, sid, skd, sat, brV, rcV, swV, curV, gh>>

InArrive(id) == /\ InboundEnabled
                /\ net = "up"
                /\ FreeSlots # {}
                /\ Spend
                /\ sst' = [sst EXCEPT ![Alloc] = "live"]
                /\ sid' = [sid EXCEPT ![Alloc] = id]
                /\ skd' = [skd EXCEPT ![Alloc] = "in"]
                /\ sat' = [sat EXCEPT ![Alloc] = "new"]
                /\ UNCHANGED <<net, brV, rcV, swV, curV, gh>>

(***************************************************************************)
(* LegacyReconnector.RunLoopAsync                                          *)
(***************************************************************************)
RcDial == /\ rpc = "dial"
          /\ net = "up"
          /\ FreeSlots # {}
          /\ \E id \in IDS :
                /\ sst' = [sst EXCEPT ![Alloc] = "live"]
                /\ sid' = [sid EXCEPT ![Alloc] = id]
          /\ skd' = [skd EXCEPT ![Alloc] = "out"]
          /\ sat' = [sat EXCEPT ![Alloc] = "new"]
          /\ rsess' = Alloc
          /\ rpc' = "attach"
          /\ IF "dial1" \in gh THEN GH("redial") ELSE GH("dial1")
          /\ UNCHANGED <<net, eb, brV, swV, curV>>

RcDialFail == /\ rpc = "dial"
              /\ net = "down"
              /\ rpc' = "backoff"
              /\ UNCHANGED <<net, eb, sessV, brV, rsess, swV, curV, gh>>

\* KvmWorker's _onConnected lambda calls AttachPeer and swallows any exception,
\* so the reconnector moves on to WaitForPeerDropAsync either way.
\* (The Attach action below flips rpc "attach" -> "wait".)

RcWait == /\ rpc = "wait"
          /\ sst[rsess] # "live"          \* Incoming completed OR IsTcpConnected == false
          /\ rpc' = "teardown"
          /\ UNCHANGED <<net, eb, sessV, brV, rsess, swV, curV, gh>>

RcTeardown == /\ rpc = "teardown"
              /\ sst' = [sst EXCEPT ![rsess] = "disposed"]
              /\ rsess' = NoSess
              /\ \/ /\ rpc' = "backoff"
                    /\ UNCHANGED gh
                 \/ /\ DisposeMayKillLoop          \* DisposeAsync threw out of the finally: loop task dies
                    /\ rpc' = "dead"
                    /\ UNCHANGED gh
                 \/ /\ ~DisposeMayKillLoop         \* DisposeAsync threw, guarded catch swallows it
                    /\ rpc' = "backoff"
                    /\ GH("disposeThrowCaught")
              /\ UNCHANGED <<net, eb, sid, skd, sat, brV, swV, curV>>

RcBackoff == /\ rpc = "backoff"
             /\ rpc' = "dial"
             /\ UNCHANGED <<net, eb, sessV, brV, rsess, swV, curV, gh>>

(***************************************************************************)
(* BridgeService                                                           *)
(***************************************************************************)
\* AttachPeer(peer): inbound sessions attach on their own; outbound ones when the
\* reconnector invokes _onConnected.
Attach(s) ==
    /\ sst[s] # "free"
    /\ sat[s] = "new"
    /\ \/ skd[s] = "in"
       \/ (skd[s] = "out" /\ rpc = "attach" /\ rsess = s)
    /\ LET id == sid[s]
           ex == reg[id]
           replaceable == ex # NoSess /\ ReplaceLostOnAttach /\ IsLost(ex)
       IN \/ /\ ex = NoSess
             /\ reg' = [reg EXCEPT ![id] = s]
             /\ pst' = [pst EXCEPT ![s] = "run"]
             /\ UNCHANGED <<stp, sst, gh>>
          \/ /\ replaceable
             /\ reg' = [reg EXCEPT ![id] = s]
             /\ pst' = [pst EXCEPT ![s] = "run"]
             /\ stp' = [stp EXCEPT ![ex] = "cancel"]
             /\ GH("replace")
             /\ UNCHANGED sst
          \/ /\ ex # NoSess
             /\ ~replaceable
             /\ UNCHANGED <<reg, pst, stp>>
             /\ sst' = IF skd[s] = "in" THEN [sst EXCEPT ![s] = "disposed"] ELSE sst
             /\ GH(IF skd[s] = "out" THEN "outRefused" ELSE "inRefused")
    /\ sat' = [sat EXCEPT ![s] = "post"]
    /\ rpc' = IF skd[s] = "out" THEN "wait" ELSE rpc
    /\ UNCHANGED <<net, eb, sid, skd, pn, nt, dq, rsess, swV, curV>>

\* PeerPump.RunAsync: Incoming completion observed, lock not yet taken.
PumpObserve(s) == /\ pst[s] = "run"
                  /\ IsLost(s)
                  /\ pst' = [pst EXCEPT ![s] = "obs"]
                  /\ UNCHANGED <<net, eb, sessV, stp, pn, nt, dq, reg, rcV, swV, curV, gh>>

\* OnPumpCompleted: lock, TryRemove, router removal, then FinishDetachAsync(stopPump:false).
PumpComplete(s) ==
    /\ pst[s] = "obs"
    /\ pst' = [pst EXCEPT ![s] = "done"]
    /\ LET id == sid[s]
       IN IF ~AutoDetach
          THEN /\ UNCHANGED <<reg, pn, gh>>
          ELSE IF InstanceCheckedRemove
               THEN IF reg[id] = s
                    THEN /\ reg' = [reg EXCEPT ![id] = NoSess]
                         /\ pn' = [pn EXCEPT ![s] = @ + 1]
                         /\ UNCHANGED gh
                    ELSE /\ UNCHANGED <<reg, pn>>
                         /\ GH("staleDrop")
               ELSE IF reg[id] # NoSess
                    THEN /\ reg' = [reg EXCEPT ![id] = NoSess]
                         /\ pn' = [pn EXCEPT ![s] = @ + 1]
                         /\ IF reg[id] # s THEN GH("evict") ELSE UNCHANGED gh
                    ELSE /\ UNCHANGED <<reg, pn, gh>>
    /\ UNCHANGED <<net, eb, sessV, stp, nt, dq, rcV, swV, curV>>

\* FinishDetachAsync(replaced, stopPump:true): cancel, await the pump task, then notify.
StopCancel(s) == /\ stp[s] = "cancel"
                 /\ stp' = [stp EXCEPT ![s] = "wait"]
                 /\ pst' = [pst EXCEPT ![s] = IF pst[s] = "run" THEN "done" ELSE pst[s]]
                 /\ UNCHANGED <<net, eb, sessV, pn, nt, dq, reg, rcV, swV, curV, gh>>

StopWait(s) == /\ stp[s] = "wait"
               /\ pst[s] \in {"none", "done"}
               /\ stp' = [stp EXCEPT ![s] = "none"]
               /\ pn' = [pn EXCEPT ![s] = @ + 1]
               /\ UNCHANGED <<net, eb, sessV, pst, nt, dq, reg, rcV, swV, curV, gh>>

\* PeerDetached?.Invoke: SessionLossHandler.OnPeerDetached -> switcher.ReturnLocalIfUnreachable(id).
\* One atomic step, some time after the router removal.  With SwitchGateLock the handler waits
\* for the switcher's critical section (swpc = "idle"); without it (pre-gate code) it may run
\* between (a) and (b).  The decision (owner == id and, with HandlerChecksRegistry, no session
\* registered for id) and the return are one step.  Afterwards the bridge disposes owned peers.
\* "spuriousReturn" = control returned although a LIVE session is registered for the id
\* (F3: a late detach of a replaced session pulling control away from a healthy owner).
Notify(s) ==
    /\ pn[s] > 0
    /\ (SwitchGateLock => swpc = "idle")
    /\ pn' = [pn EXCEPT ![s] = @ - 1]
    /\ nt' = [nt EXCEPT ![s] = IF @ < 2 THEN @ + 1 ELSE @]
    /\ dq' = [dq EXCEPT ![s] = @ \/ (skd[s] = "in" /\ InboundDisposeOnDetach)]
    /\ LET id == sid[s]
           mine == ReturnLocalOnDetach /\ own = id
           unregistered == reg[id] = NoSess
           fire == mine /\ (HandlerChecksRegistry => unregistered)
           healthy == reg[id] # NoSess /\ IsLive(reg[id])
       IN IF fire
          THEN /\ own' = Self
               /\ IF ModelCursor
                  THEN IF AtomicCursorEffect
                       THEN /\ hd' = 0
                            /\ UNCHANGED hfx
                       ELSE /\ hfx' = hfx + 1
                            /\ UNCHANGED hd
                  ELSE UNCHANGED <<hd, hfx>>
               /\ IF healthy THEN GHF("spuriousReturn") ELSE GH("handlerReturn")
          ELSE /\ UNCHANGED <<own, hd, hfx>>
               /\ IF mine /\ ~unregistered THEN GH("lateDetachKept") ELSE UNCHANGED gh
    /\ UNCHANGED <<net, eb, sessV, pst, stp, reg, rcV, swpc, swt, swgate>>

DisposeOwned(s) == /\ dq[s]
                   /\ sst' = [sst EXCEPT ![s] = "disposed"]
                   /\ dq' = [dq EXCEPT ![s] = FALSE]
                   /\ GH("inboundDisposed")
                   /\ UNCHANGED <<net, eb, sid, skd, sat, pst, stp, pn, nt, reg, rcV, swV, curV>>

\* Slot reuse; only when nothing can still refer to the session.
Recycle(s) ==
    /\ sst[s] = "disposed"
    /\ sat[s] = "post"
    /\ pst[s] \in {"none", "done"}
    /\ stp[s] = "none"
    /\ pn[s] = 0
    /\ ~dq[s]
    /\ \A id \in IDS : reg[id] # s
    /\ rsess # s
    /\ sst' = [sst EXCEPT ![s] = "free"]
    /\ sid' = [sid EXCEPT ![s] = NoId]
    /\ skd' = [skd EXCEPT ![s] = "none"]
    /\ sat' = [sat EXCEPT ![s] = "na"]
    /\ pst' = [pst EXCEPT ![s] = "none"]
    /\ nt' = [nt EXCEPT ![s] = 0]
    /\ UNCHANGED <<net, eb, stp, pn, dq, reg, rcV, swV, curV, gh>>

(***************************************************************************)
(* MachineSwitcher (hook thread) and ownership                             *)
(***************************************************************************)
\* (a) SwitchTo(remote target): reachability check.  Triggered by hotkey, local edge or
\* remote edge (neighbour == another remote); all share this path.
SwStart(t) == /\ swpc = "idle"
              /\ t # own
              /\ (ReachabilityGate => reg[t] # NoSess)
              /\ Spend
              /\ swt' = t
              /\ swgate' = (reg[t] # NoSess)
              /\ swpc' = "wr"
              /\ IF own # Self THEN GH("remoteToRemote") ELSE UNCHANGED gh
              /\ UNCHANGED <<net, sessV, brV, rcV, own, curV>>

\* The gate refused the switch (ghost-only step, so refusal is observable).
SwRefuse(t) == /\ Ghosts
               /\ ReachabilityGate
               /\ swpc = "idle"
               /\ t # own
               /\ reg[t] = NoSess
               /\ GH("refused")
               /\ UNCHANGED <<net, eb, sessV, brV, rcV, swV, curV>>

\* (b) _ownership.SwitchTo(target), atomic under the ownership lock.
SwWrite == /\ swpc = "wr"
           /\ IF own = swt
              THEN /\ swpc' = "idle"
                   /\ UNCHANGED <<own, hd>>
              ELSE /\ own' = swt
                   /\ IF ModelCursor /\ AtomicCursorEffect
                      THEN hd' = 1
                      ELSE UNCHANGED hd
                   /\ swpc' = IF ModelCursor /\ ~AtomicCursorEffect /\ own = Self
                              THEN "fx" ELSE "chk"
           /\ UNCHANGED <<net, eb, sessV, brV, rcV, swt, swgate, hfx, gh>>

\* CursorParker.HideCursor() outside the ownership lock (previous owner was Self).
SwHide == /\ swpc = "fx"
          /\ hd' = hd + 1
          /\ swpc' = "chk"
          /\ UNCHANGED <<net, eb, sessV, brV, rcV, own, swt, swgate, hfx, gh>>

\* (c) post-commit re-check; unreachable => ReturnLocal() = nested SwitchTo(Self).
SwRecheck ==
    /\ swpc = "chk"
    /\ IF PostSwitchRecheck /\ reg[swt] = NoSess
       THEN /\ own' = Self
            /\ IF own # Self
               THEN /\ GH("recheckReturn")
                    /\ IF ModelCursor
                       THEN IF AtomicCursorEffect
                            THEN /\ hd' = 0
                                 /\ swpc' = "idle"
                            ELSE /\ swpc' = "rfx"
                                 /\ UNCHANGED hd
                       ELSE /\ swpc' = "idle"
                            /\ UNCHANGED hd
               ELSE /\ swpc' = "idle"
                    /\ UNCHANGED <<gh, hd>>
       ELSE /\ swpc' = "idle"
            /\ UNCHANGED <<own, hd, gh>>
    /\ UNCHANGED <<net, eb, sessV, brV, rcV, swt, swgate, hfx>>

\* CursorParker.ShowCursor(): depth clamped at 0.
SwShow == /\ swpc = "rfx"
          /\ hd' = IF hd > 0 THEN hd - 1 ELSE 0
          /\ swpc' = "idle"
          /\ UNCHANGED <<net, eb, sessV, brV, rcV, own, swt, swgate, hfx, gh>>

\* Remote-edge push (or self-slot hotkey) with neighbour == Self: ReturnLocal().
EdgeReturn == /\ swpc = "idle"
              /\ own # Self
              /\ Spend
              /\ own' = Self
              /\ IF ModelCursor
                 THEN IF AtomicCursorEffect
                      THEN /\ hd' = 0
                           /\ swpc' = "idle"
                      ELSE /\ swpc' = "rfx"
                           /\ UNCHANGED hd
                 ELSE /\ swpc' = "idle"
                      /\ UNCHANGED hd
              /\ GH("edgeReturn")
              /\ UNCHANGED <<net, sessV, brV, rcV, swt, swgate, hfx>>

\* Pending Show from the PeerDetached handler (pool thread).
HShow == /\ hfx > 0
         /\ hfx' = hfx - 1
         /\ hd' = IF hd > 0 THEN hd - 1 ELSE 0
         /\ UNCHANGED <<net, eb, sessV, brV, rcV, swV, gh>>

(***************************************************************************)
(* Specification                                                           *)
(***************************************************************************)
Init == /\ net = "up"
        /\ eb = EnvBudget
        /\ sst = [s \in SESS |-> "free"]
        /\ sid = [s \in SESS |-> NoId]
        /\ skd = [s \in SESS |-> "none"]
        /\ sat = [s \in SESS |-> "na"]
        /\ pst = [s \in SESS |-> "none"]
        /\ stp = [s \in SESS |-> "none"]
        /\ pn = [s \in SESS |-> 0]
        /\ nt = [s \in SESS |-> 0]
        /\ dq = [s \in SESS |-> FALSE]
        /\ reg = [id \in IDS |-> NoSess]
        /\ rpc = IF OutboundEnabled THEN "dial" ELSE "off"
        /\ rsess = NoSess
        /\ own = Self
        /\ swpc = "idle"
        /\ swt = NoId
        /\ swgate = TRUE
        /\ hd = 0
        /\ hfx = 0
        /\ gh = {}

Next == \/ NetDown \/ NetUp
        \/ RcDial \/ RcDialFail \/ RcWait \/ RcTeardown \/ RcBackoff
        \/ \E s \in SESS : \/ Attach(s) \/ PumpObserve(s) \/ PumpComplete(s)
                           \/ StopCancel(s) \/ StopWait(s) \/ Notify(s) \/ DisposeOwned(s)
                           \/ DropClean(s) \/ DropSilent(s) \/ Observe(s) \/ Recycle(s)
        \/ \E id \in IDS : \/ InArrive(id) \/ SwStart(id) \/ SwRefuse(id)
        \/ SwWrite \/ SwHide \/ SwRecheck \/ SwShow \/ EdgeReturn \/ HShow

\* Weak fairness for every internal action.  The environment (NetDown, drops,
\* arrivals, user/edge switches) has NO fairness, except that a down network comes
\* back up (NetUp) and a dead connection is eventually noticed (Observe).
Fairness ==
    /\ WF_vars(NetUp)
    /\ WF_vars(RcDial) /\ WF_vars(RcDialFail) /\ WF_vars(RcWait)
    /\ WF_vars(RcTeardown) /\ WF_vars(RcBackoff)
    /\ \A s \in SESS :
         /\ WF_vars(Attach(s)) /\ WF_vars(PumpObserve(s)) /\ WF_vars(PumpComplete(s))
         /\ WF_vars(StopCancel(s)) /\ WF_vars(StopWait(s)) /\ WF_vars(Notify(s))
         /\ WF_vars(DisposeOwned(s)) /\ WF_vars(Observe(s)) /\ WF_vars(Recycle(s))
    /\ WF_vars(SwWrite) /\ WF_vars(SwHide) /\ WF_vars(SwRecheck) /\ WF_vars(SwShow)
    /\ WF_vars(HShow)

Spec == Init /\ [][Next]_vars /\ Fairness

(***************************************************************************)
(* Safety                                                                  *)
(***************************************************************************)
TypeOK ==
    /\ net \in {"up", "down"}
    /\ eb \in 0..EnvBudget
    /\ sst \in [SESS -> {"free", "live", "dead", "lost", "disposed"}]
    /\ sid \in [SESS -> IDS \cup {NoId}]
    /\ skd \in [SESS -> {"none", "out", "in"}]
    /\ sat \in [SESS -> {"na", "new", "post"}]
    /\ pst \in [SESS -> {"none", "run", "obs", "done"}]
    /\ stp \in [SESS -> {"none", "cancel", "wait"}]
    /\ pn \in [SESS -> 0..2]
    /\ nt \in [SESS -> 0..2]
    /\ dq \in [SESS -> BOOLEAN]
    /\ reg \in [IDS -> SESS \cup {NoSess}]
    /\ rpc \in {"off", "dial", "attach", "wait", "teardown", "backoff", "dead"}
    /\ rsess \in SESS \cup {NoSess}
    /\ own \in IDS \cup {Self}
    /\ swpc \in {"idle", "wr", "fx", "chk", "rfx"}
    /\ swt \in IDS \cup {NoId}
    /\ swgate \in BOOLEAN
    /\ hd \in 0..(EnvBudget + 1)
    /\ hfx \in 0..(EnvBudget + 1)
    /\ gh \subseteq GhostEvents

\* C_BR_UniqueInstance: per id, the registry names one coherent session and at most
\* one attached session per id is still live.
C_BR_UniqueInstance ==
    /\ \A id \in IDS : reg[id] # NoSess => (sst[reg[id]] # "free" /\ sid[reg[id]] = id)
    /\ \A id \in IDS :
         Cardinality({s \in SESS : pst[s] = "run" /\ IsLive(s) /\ sid[s] = id}) <= 1

\* C_BR_NoStaleEviction: a stale completion never evicts a newer live session; every
\* attached, live session is the registered one for its id.
C_BR_NoStaleEviction ==
    \A s \in SESS : (pst[s] = "run" /\ IsLive(s)) => reg[sid[s]] = s

\* C_BR_DetachOnce: PeerDetached for one session is raised at most once.
C_BR_DetachOnce == \A s \in SESS : nt[s] + pn[s] <= 1

\* C_REC_SingleLive: the reconnector never holds two live outbound sessions.
C_REC_SingleLive == Cardinality({s \in SESS : skd[s] = "out" /\ IsLive(s)}) <= 1

\* C_OWN_GateAtDecision: whenever the ownership write is pending or done, the id was
\* registered at check time (a).
C_OWN_GateAtDecision == swpc \in {"wr", "fx", "chk"} => swgate

\* C_OWN_NoSpuriousReturn: the PeerDetached handler never returns control while a LIVE session
\* is registered for the detached id (no bounce from a healthy owner after a same-id replacement).
\* Needs HandlerChecksRegistry; the history entry is recorded even with Ghosts = FALSE.
C_OWN_NoSpuriousReturn == "spuriousReturn" \notin gh

\* C_OWN_ReturnOnlyIfUnregistered (action property, every step): control never goes from a
\* remote owner back to Self unless the owner id is unregistered, or the user pushed the remote
\* edge (EdgeReturn).  Unlike the ghost above it is evaluated on the real pre-state of every
\* step, so it also covers the post-commit re-check and any path added later.
C_OWN_ReturnOnlyIfUnregistered ==
    [][(own # Self /\ own' = Self) => (reg[own] = NoSess \/ EdgeReturn)]_vars

\* C_OWN_CursorMatchesOwner: at rest (switcher idle, no handler Show pending) the cursor
\* is hidden exactly while a remote owns input.
C_OWN_CursorMatchesOwner ==
    ModelCursor => ((swpc = "idle" /\ hfx = 0) => ((hd > 0) <=> (own # Self)))

(***************************************************************************)
(* Safety restatements of the liveness properties below.  They hold in the  *)
(* designed configs and fail in the matching buggy ones, so TLC's BFS      *)
(* returns the SHORTEST operation sequence (liveness counterexamples are    *)
(* not shortest).  They are weaker/stronger variants, not replacements.    *)
(***************************************************************************)
\* The reconnector loop task never terminates (DisposeMayKillLoop).
C_REC_LoopNeverDies == rpc # "dead"

\* A live outbound session that finished AttachPeer was actually registered (ReplaceLostOnAttach;
\* also fails when a live inbound session with the same id collides - see the finding cfg).
C_REC_OutboundAttached ==
    \A s \in SESS : (skd[s] = "out" /\ sat[s] = "post" /\ IsLive(s)) => pst[s] # "none"

\* A registered session whose pump already completed was removed (AutoDetach).
C_BR_DoneNotResident ==
    \A s \in SESS : ~(Registered(s) /\ IsLost(s) /\ pst[s] = "done")

\* An inbound session whose PeerDetached was delivered is disposed (InboundDisposeOnDetach).
C_BR_InboundNotLeaked ==
    \A s \in SESS : (skd[s] = "in" /\ nt[s] >= 1 /\ ~dq[s]) => sst[s] = "disposed"

\* With the switcher idle, ownership on an unregistered id implies a PeerDetached that will
\* repair it is still pending (ReturnLocalOnDetach, PostSwitchRecheck).
C_OWN_NoOrphanedOwner ==
    (swpc = "idle" /\ own # Self /\ reg[own] = NoSess)
        => \E s \in SESS : pn[s] > 0 /\ sid[s] = own

\* Strict reading of "never a Disposed session in the router" (finding, expected to fail).
C_BR_NoDisposedResident ==
    \A id \in IDS : reg[id] # NoSess => sst[reg[id]] # "disposed"

(***************************************************************************)
(* Liveness                                                                *)
(***************************************************************************)
OutUp == \E s \in SESS : /\ skd[s] = "out" /\ sst[s] = "live"
                         /\ pst[s] = "run" /\ Registered(s)

\* After environment faults stop (bounded EnvBudget, NetUp fair) the reconnector ends up
\* with a live, attached outbound session and keeps it.
C_REC_EventuallyReconnects == <>[]OutUp

\* A registered session that is Lost is eventually no longer registered.
C_BR_EventuallyDetached ==
    \A s \in SESS : [](/\ Registered(s) /\ IsLost(s) => <>(~Registered(s)))

DeadOwner == /\ own # Self
             /\ reg[own] = NoSess

\* Ownership on an unregistered id is eventually repaired (back to Self, or the id is
\* registered again, or the user moves ownership to a registered peer).
C_OWN_EventuallyReturnsLocal == [](DeadOwner => <>(~DeadOwner))

InboundDetached(s) == /\ sst[s] # "free" /\ skd[s] = "in" /\ nt[s] >= 1

\* Inbound sessions that left the router are eventually disposed (no leak).
C_BR_InboundEventuallyDisposed ==
    \A s \in SESS : [](InboundDetached(s) => <>(sst[s] = "disposed" \/ sst[s] = "free"))

(***************************************************************************)
(* Non-vacuity witnesses: each is EXPECTED to be violated, which proves the *)
(* interesting situation is reachable.  Run with Ghosts = TRUE.            *)
(***************************************************************************)
W_OutAttached      == ~OutUp
W_Notified         == \A s \in SESS : nt[s] = 0
W_OwnerRemote      == own = Self
W_DeadOwner        == ~DeadOwner                      \* antecedent of C_OWN_EventuallyReturnsLocal is reachable
W_Replace          == "replace" \notin gh
W_StaleDrop        == "staleDrop" \notin gh
W_HandlerReturn    == "handlerReturn" \notin gh
W_SpuriousReturn   == "spuriousReturn" \notin gh      \* reachable only with HandlerChecksRegistry = FALSE
W_LateDetachKept   == "lateDetachKept" \notin gh      \* the registry guard actually suppressed a return
W_RecheckReturn    == "recheckReturn" \notin gh
W_Refused          == "refused" \notin gh
W_EdgeReturn       == "edgeReturn" \notin gh
W_RemoteToRemote   == "remoteToRemote" \notin gh
W_Redial           == "redial" \notin gh
W_DisposeThrow     == "disposeThrowCaught" \notin gh
W_InboundDisposed  == "inboundDisposed" \notin gh
W_OutRefused       == "outRefused" \notin gh
W_InRefused        == "inRefused" \notin gh

=============================================================================
