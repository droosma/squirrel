---- MODULE Jobs ----
\* About docs/pipeline-contract.md: "Capture path: order of writes", "Queue message", "Leases", "Worker rules",
\* "The distil step and lane knowledge", "Item status" and "Backfill".
\* One saved link, its jobs and two workers. A second worker stands for every claim after the end of a lease.
\* item = the link: saved, exists, status, summary (stored) and known (the result of the knowledge steps is stored).
\* jobs = the queue. holder = the worker whose lease token the job has. visible = a claim can take the job.
\* w = the workers. before = the status that the worker read at its claim.
\* One write of the model is one renewal of the lease and one write: a write takes less than a lease.
\* bad, stray and late are only for the rules and no action reads them.
\* The handler of a knowledge step writes into its own store before the runner stores its result (OwnWrite).
\* A check covers each order of the steps with at most MaxEvents events (Event): a deleted link, a reprocess, a failure, a usage
\* limit, a lost follow-up, a worker that stops and a lease that ends while its worker works.
\* Left out: a second link, the job kinds other than the follow-up, the order of the lanes, and that a job of the reason
\* `backfill` does not change the status. The queue has room for 5 jobs, and Room checks that this hides no follow-up.
\* Fault is "none", or one planted fault. LinkLane is the lane of the link.
\* A comment "step:" above an action gives the words that formal/check.sh prints for it.
EXTENDS Naturals
CONSTANTS Fault, LinkLane, MaxAttempts, MaxEvents
VARIABLES item, jobs, w, n, bad, late, stray
vars == <<item, jobs, w, n, bad, late, stray>>
Event == n < MaxEvents /\ n' = n + 1

Workers == {"a", "b"}
Slots == 1..5
Free == [state |-> "free", kind |-> "first", lane |-> "default", attempts |-> 0, visible |-> FALSE, holder |-> "none"]
Idle == [pc |-> "idle", slot |-> 1, attempts |-> 0, before |-> "captured", kind |-> "first"]
Final == {"summarised", "needs-extractor", "failed", "blocked-auth"}
Running == {"start", "call", "own", "store", "finish"}

Init == /\ item = [saved |-> FALSE, exists |-> FALSE, status |-> "captured", summary |-> FALSE, known |-> FALSE]
        /\ jobs = [s \in Slots |-> Free] /\ w = [x \in Workers |-> Idle]
        /\ n = 0 /\ bad = FALSE /\ late = FALSE /\ stray = FALSE

Queued(s) == jobs[s].state = "queued"
QueueEmpty == \A s \in Slots : ~Queued(s)
FreeSlots == {s \in Slots : jobs[s].state = "free"}
NextSlot == CHOOSE s \in FreeSlots : \A t \in FreeSlots : s <= t
LaneFor(kind) == IF kind = "know" THEN "knowledge" ELSE LinkLane
Job(kind, lane) == [Free EXCEPT !.state = "queued", !.kind = kind, !.lane = lane, !.visible = TRUE]
Add(kind, lane) == IF FreeSlots = {} THEN jobs ELSE [jobs EXCEPT ![NextSlot] = Job(kind, lane)]

Holds(x) == Queued(w[x].slot) /\ jobs[w[x].slot].holder = x
To(x, pc) == w' = [w EXCEPT ![x].pc = pc]
Stop(x) == w' = [w EXCEPT ![x] = Idle]

\* step: A user saves the link and the job is queued
Save == /\ ~item.saved /\ item' = [item EXCEPT !.saved = TRUE, !.exists = TRUE]
        /\ jobs' = Add("first", LinkLane) /\ UNCHANGED <<w, n, bad, late, stray>>
\* step: A user saves the link, but the job cannot be queued
SaveNoJob == /\ ~item.saved /\ item' = [item EXCEPT !.saved = TRUE, !.exists = TRUE]
             /\ UNCHANGED <<jobs, w, n, bad, late, stray>>
\* step: The user deletes the link
Delete == /\ item.exists /\ Event /\ item' = [item EXCEPT !.exists = FALSE] /\ UNCHANGED <<jobs, w, bad, late, stray>>
\* step: The user asks for a reprocess, or a renewed token queues one
Reprocess == /\ item.exists /\ FreeSlots # {} /\ Event
             /\ jobs' = Add("redo", LinkLane) /\ UNCHANGED <<item, w, bad, late, stray>>
\* step: The sweep queues the link that stays in captured
Sweep == /\ Fault # "no-sweep" /\ item.exists /\ item.status = "captured" /\ QueueEmpty
         /\ jobs' = Add("first", IF Fault = "sweep-lane" THEN "default" ELSE LinkLane)
         /\ UNCHANGED <<item, w, n, bad, late, stray>>
\* step: The backfill queues the knowledge steps that the link does not have
Backfill == /\ item.exists /\ item.status = "summarised" /\ ~item.known /\ QueueEmpty
            /\ jobs' = Add("know", "knowledge") /\ UNCHANGED <<item, w, n, bad, late, stray>>

\* step: A worker takes a job
Claim(x) == /\ w[x].pc = "idle"
            /\ \E s \in Slots :
                 /\ Queued(s) /\ jobs[s].visible
                 /\ jobs' = [jobs EXCEPT ![s].visible = FALSE, ![s].holder = x, ![s].attempts = @ + 1]
                 /\ w' = [w EXCEPT ![x] = [pc |-> "check", slot |-> s, attempts |-> jobs[s].attempts + 1,
                                          before |-> item.status, kind |-> jobs[s].kind]]
            /\ UNCHANGED <<item, n, bad, late, stray>>
\* step: The worker looks at the link and the attempts
Check(x) == /\ w[x].pc = "check"
            /\ IF ~item.exists \/ (w[x].kind = "first" /\ item.status \in Final)
                  \/ (Fault = "skip-processing" /\ w[x].kind = "first" /\ item.status = "processing") THEN To(x, "complete")
               ELSE IF w[x].attempts > MaxAttempts THEN To(x, "giveup")
               ELSE To(x, "start")
            /\ UNCHANGED <<item, jobs, n, bad, late, stray>>

Write(x, new, then) ==
  IF Fault # "lease-not-checked" /\ ~Holds(x)
  THEN Stop(x) /\ UNCHANGED <<item, jobs, bad, late>>
  ELSE /\ jobs' = IF Holds(x) THEN [jobs EXCEPT ![w[x].slot].visible = FALSE] ELSE jobs
       /\ bad' = (bad \/ ~Holds(x))
       /\ IF item.exists \/ Fault = "write-deleted"
          THEN item' = new /\ late' = (late \/ ~item.exists) /\ then
          ELSE To(x, "complete") /\ UNCHANGED <<item, late>>

\* step: The worker sets the link to processing
Start(x) == /\ w[x].pc = "start"
            /\ Write(x, [item EXCEPT !.status = "processing"], To(x, IF Fault = "follow-first" /\ w[x].kind # "know" THEN "follow" ELSE "call"))
            /\ UNCHANGED <<n, stray>>

\* step: The step calls Claude and gets an answer
Answer(x) == /\ w[x].pc = "call" /\ To(x, IF w[x].kind = "know" THEN "own" ELSE "store") /\ UNCHANGED <<item, jobs, n, bad, late, stray>>
\* step: The step fails for good
FailsForGood(x) == /\ w[x].pc = "call" /\ w[x].kind # "know"
                   /\ Write(x, [item EXCEPT !.status = "needs-extractor"], To(x, "complete")) /\ UNCHANGED <<n, stray>>
\* step: The step cannot log in to Claude
NoLogin(x) == /\ w[x].pc = "call"
              /\ Write(x, [item EXCEPT !.status = "blocked-auth"], To(x, "complete")) /\ UNCHANGED <<n, stray>>
\* step: The step hits the usage limit
Limit(x) == /\ w[x].pc = "call" /\ Event
            /\ Write(x, [item EXCEPT !.status = "blocked-quota"], To(x, "release")) /\ UNCHANGED stray
\* step: The step fails for now
Fails(x) == /\ w[x].pc = "call" /\ Event
            /\ Write(x, item, To(x, IF w[x].attempts >= MaxAttempts THEN "giveup" ELSE "abandon")) /\ UNCHANGED stray
Call(x) == Answer(x) \/ FailsForGood(x) \/ NoLogin(x) \/ Limit(x) \/ Fails(x)

\* rule: a handler renews the lease before it writes into its own store.
\* step: The handler writes into its own store
OwnWrite(x) == /\ w[x].pc = "own"
               /\ IF Fault # "handler-not-checked" /\ ~Holds(x)
                  THEN Stop(x) /\ UNCHANGED <<jobs, stray>>
                  ELSE /\ jobs' = IF Holds(x) THEN [jobs EXCEPT ![w[x].slot].visible = FALSE] ELSE jobs
                       /\ stray' = (stray \/ ~Holds(x))
                       /\ To(x, "store")
               /\ UNCHANGED <<item, n, bad, late>>

\* step: The worker stores the result of the step
Store(x) == /\ w[x].pc = "store"
            /\ Write(x, IF w[x].kind = "know" THEN [item EXCEPT !.known = TRUE] ELSE [item EXCEPT !.summary = TRUE], To(x, "finish"))
            /\ UNCHANGED <<n, stray>>
\* step: The worker sets the link to summarised
Finish(x) == /\ w[x].pc = "finish"
             /\ Write(x, [item EXCEPT !.status = "summarised"],
                      To(x, IF w[x].kind = "know" \/ Fault = "follow-first" THEN "complete" ELSE "follow"))
             /\ UNCHANGED <<n, stray>>
\* step: The worker queues the follow-up job
Follow(x) == /\ w[x].pc = "follow" /\ jobs' = Add("know", "knowledge")
             /\ To(x, IF Fault = "follow-first" THEN "call" ELSE "complete")
             /\ UNCHANGED <<item, n, bad, late, stray>>
\* step: The follow-up job cannot be queued
FollowLost(x) == /\ w[x].pc = "follow" /\ Fault # "follow-first" /\ Event
                 /\ To(x, "complete") /\ UNCHANGED <<item, jobs, bad, late, stray>>

\* step: The worker completes the job
Complete(x) == /\ w[x].pc = "complete" /\ jobs' = IF Holds(x) THEN [jobs EXCEPT ![w[x].slot] = Free] ELSE jobs
               /\ Stop(x) /\ UNCHANGED <<item, n, bad, late, stray>>
Delayed(x, attempts) == [jobs EXCEPT ![w[x].slot].visible = FALSE, ![w[x].slot].holder = "none", ![w[x].slot].attempts = attempts]
\* step: The worker abandons the job, to try again after a time
Abandon(x) == /\ w[x].pc = "abandon" /\ jobs' = IF Holds(x) THEN Delayed(x, jobs[w[x].slot].attempts) ELSE jobs
              /\ Stop(x) /\ UNCHANGED <<item, n, bad, late, stray>>
\* step: The worker releases the job until the usage limit ends
Release(x) == /\ w[x].pc = "release" /\ jobs' = IF Holds(x) THEN Delayed(x, jobs[w[x].slot].attempts - 1) ELSE jobs
              /\ Stop(x) /\ UNCHANGED <<item, n, bad, late, stray>>
\* step: The worker sets the link to failed, because no attempt is left
GiveUp(x) == /\ w[x].pc = "giveup" /\ Write(x, [item EXCEPT !.status = "failed"], To(x, "poison")) /\ UNCHANGED <<n, stray>>
\* step: The worker moves the job to the poison store
Poison(x) == /\ w[x].pc = "poison" /\ jobs' = IF Holds(x) THEN [jobs EXCEPT ![w[x].slot].state = "poisoned", ![w[x].slot].holder = "none"] ELSE jobs
             /\ Stop(x) /\ UNCHANGED <<item, n, bad, late, stray>>

\* step: A renewal finds the lease lost and the worker stops the run
Notice(x) == /\ w[x].pc \in Running /\ ~Holds(x) /\ Stop(x) /\ UNCHANGED <<item, jobs, n, bad, late, stray>>
\* step: The worker stops with no clean-up (it dies)
Dies(x) == /\ w[x].pc # "idle" /\ Event /\ Stop(x) /\ UNCHANGED <<item, jobs, bad, late, stray>>
\* step: An update restarts the worker in a run: it sets the status back and releases the job
Update(x) == /\ w[x].pc \in Running /\ Event /\ Stop(x)
             /\ IF Holds(x)
                THEN /\ jobs' = [jobs EXCEPT ![w[x].slot].visible = TRUE, ![w[x].slot].holder = "none", ![w[x].slot].attempts = @ - 1]
                     /\ item' = IF item.exists /\ item.status = "processing" THEN [item EXCEPT !.status = w[x].before] ELSE item
                ELSE UNCHANGED <<item, jobs>>
             /\ UNCHANGED <<bad, late, stray>>

Works(s) == jobs[s].holder # "none" /\ w[jobs[s].holder].pc # "idle" /\ w[jobs[s].holder].slot = s
\* step: The lease of a job ends while its worker still works
LeaseEnds == /\ Event
             /\ \E s \in Slots : /\ Queued(s) /\ ~jobs[s].visible /\ Works(s)
                                 /\ jobs' = [jobs EXCEPT ![s].visible = TRUE]
             /\ UNCHANGED <<item, w, bad, late, stray>>
\* step: Time passes: a delayed job, or the job of a worker that stopped, can be taken again
Time == /\ \E s \in Slots : /\ Queued(s) /\ ~jobs[s].visible /\ ~Works(s)
                            /\ jobs' = [jobs EXCEPT ![s].visible = TRUE]
        /\ UNCHANGED <<item, w, n, bad, late, stray>>

Steps(x) == Check(x) \/ Start(x) \/ Call(x) \/ OwnWrite(x) \/ Store(x) \/ Finish(x) \/ Follow(x) \/ Complete(x) \/ Abandon(x) \/ Release(x) \/ GiveUp(x) \/ Poison(x)
Next == \/ Save \/ SaveNoJob \/ Delete \/ Reprocess \/ Sweep \/ Backfill \/ LeaseEnds \/ Time
        \/ \E x \in Workers : Claim(x) \/ Steps(x) \/ FollowLost(x) \/ Notice(x) \/ Dies(x) \/ Update(x)
Spec == /\ Init /\ [][Next]_vars
        /\ WF_vars(Save) /\ WF_vars(Sweep) /\ WF_vars(Backfill) /\ WF_vars(Time)
        /\ \A x \in Workers : WF_vars(Claim(x)) /\ WF_vars(Steps(x))

\* The model has room for the follow-up job: Add drops a job when no slot is free.
Room == \A x \in Workers : w[x].pc = "follow" => FreeSlots # {}
LeaseHolderStores == ~bad
LeaseHolderWrites == ~stray
DeletedGetsNothing == ~late
OneLane == \A s \in Slots : jobs[s].state # "free" => jobs[s].lane = LaneFor(jobs[s].kind)
FollowUpHasResult == \A s \in Slots : Queued(s) /\ jobs[s].kind = "know" /\ item.exists => item.summary

Done == item.status = "summarised" /\ item.known
FailedWithReason == item.status \in {"needs-extractor", "failed"}
WaitsForLogin == item.status = "blocked-auth"
Settled == item.saved /\ (~item.exists \/ Done \/ FailedWithReason \/ WaitsForLogin)
EveryLinkEnds == <>[]Settled
====
