------------------------------ MODULE Answers ------------------------------
\* The yes of a user on a guess, until the item is there (docs/pipeline-contract.md "Answers on a guess";
\* docs/capture-contract.md "Answer a guess").
\* One post with two things. Each answer has a web process of its own. One worker, its queue, the limit of the day and the sweep.
\* A run of the post that started before an answer can end after it.
\* Left out: a no, a delete, the hour and the day between two sweeps of one post, and the lease (Jobs.tla).
EXTENDS Naturals

CONSTANTS
    MaxFail,      \* how often a run of the step `found` can fail
    MaxAttempts,  \* attempts of one job
    PerDay,       \* items of one day
    Fault         \* "none", or the part of the design that is removed

Things == {"a", "b"}

VARIABLES
    pc,       \* where the web process of each answer is
    snap,     \* the answers that it read
    ver,      \* the version that it read
    stored,   \* the answers in the latest result
    version,  \* the number of results
    queued,   \* a job waits
    delayed,  \* the job waits for the next day
    running,  \* the worker runs the job
    read,     \* the answers that this run read
    attempts, \* attempts of the job
    made,     \* the things with an item
    seen,     \* the answers that a finished run has read
    free,     \* items left today
    old,      \* the other run of the post: "start", "running", "done"
    oldRead,  \* the answers that the other run read
    failed,   \* runs that failed
    poisoned  \* jobs that were poisoned

vars == <<pc, snap, ver, stored, version, queued, delayed, running, read, attempts, made, seen, free, old, oldRead, failed, poisoned>>

Init ==
    /\ pc = [t \in Things |-> "read"]
    /\ snap = [t \in Things |-> {}]
    /\ ver = [t \in Things |-> 0]
    /\ stored = {} /\ version = 0
    /\ queued = FALSE /\ delayed = FALSE /\ running = FALSE /\ read = {}
    /\ attempts = 0 /\ made = {} /\ seen = {} /\ free = PerDay
    /\ old = "start" /\ oldRead = {} /\ failed = 0 /\ poisoned = 0

answer == <<pc, snap, ver, stored, version>>

\* A yes waits while it has no item and no run has settled it.
Pending == {t \in stored : t \notin made /\ t \notin seen}

\* step: The web host reads the answers of the post
Read(t) ==
    /\ pc[t] = "read"
    /\ snap' = [snap EXCEPT ![t] = stored]
    /\ ver' = [ver EXCEPT ![t] = version]
    /\ pc' = [pc EXCEPT ![t] = "write"]
    /\ UNCHANGED <<stored, version, queued, delayed, running, read, attempts, made, seen, free, old, oldRead, failed, poisoned>>

\* rule: "Answers on a guess": the store takes the result only when the post still has the results that the web host read.
\* step: The web host stores the answers, only when no other answer came since it read
Write(t) ==
    /\ pc[t] = "write"
    /\ IF ver[t] = version \/ Fault = "no-compare"
       THEN /\ stored' = snap[t] \cup {t}
            /\ version' = version + 1
            /\ pc' = [pc EXCEPT ![t] = "queue"]
       ELSE /\ pc' = [pc EXCEPT ![t] = "read"]
            /\ UNCHANGED <<stored, version>>
    /\ UNCHANGED <<snap, ver, queued, delayed, running, read, attempts, made, seen, free, old, oldRead, failed, poisoned>>

\* step: The web host queues the job
Queue(t) ==
    /\ pc[t] = "queue"
    /\ pc' = [pc EXCEPT ![t] = "done"]
    /\ queued' = TRUE /\ delayed' = FALSE
    /\ UNCHANGED <<snap, ver, stored, version, running, read, attempts, made, seen, free, old, oldRead, failed, poisoned>>

\* step: The web host stops before it queues the job
Lose(t) ==
    /\ pc[t] = "queue"
    /\ pc' = [pc EXCEPT ![t] = "done"]
    /\ UNCHANGED <<snap, ver, stored, version, queued, delayed, running, read, attempts, made, seen, free, old, oldRead, failed, poisoned>>

\* step: The worker starts the job
Start ==
    /\ queued /\ ~delayed /\ ~running
    /\ queued' = FALSE /\ running' = TRUE /\ read' = stored
    /\ UNCHANGED <<pc, snap, ver, stored, version, delayed, attempts, made, seen, free, old, oldRead, failed, poisoned>>

\* rule: "Answers on a guess": the job is released until the next UTC day, and the release does not count as an attempt.
\* step: The run makes the items; at the limit of the day the job waits for the next day
Finish(t) ==
    /\ running
    /\ LET want == read \ made
           new == IF want = {} \/ free = 0 THEN {} ELSE IF t \in want THEN {t} ELSE {}
           left == want \ new
           room == free - (IF new = {} THEN 0 ELSE 1)
           counted == attempts + 1
       IN /\ want = {} \/ free = 0 \/ t \in want
          /\ made' = made \cup new
          /\ free' = room
          /\ seen' = seen \cup (read \ left)
          /\ IF left = {}
             THEN /\ attempts' = 0 /\ running' = FALSE
                  /\ UNCHANGED <<queued, delayed, poisoned, read>>
             ELSE IF room > 0
             THEN UNCHANGED <<queued, delayed, running, read, attempts, poisoned>>
             ELSE IF Fault = "limit-counts" /\ counted >= MaxAttempts
             THEN /\ attempts' = 0 /\ running' = FALSE /\ poisoned' = poisoned + 1
                  /\ UNCHANGED <<queued, delayed, read>>
             ELSE /\ queued' = TRUE /\ delayed' = TRUE /\ running' = FALSE
                  /\ attempts' = IF Fault = "limit-counts" THEN counted ELSE attempts
                  /\ UNCHANGED <<poisoned, read>>
    /\ UNCHANGED <<pc, snap, ver, stored, version, old, oldRead, failed>>

\* step: The run fails; after the last attempt the job is poisoned
Fail ==
    /\ running /\ failed < MaxFail
    /\ failed' = failed + 1 /\ running' = FALSE
    /\ IF attempts + 1 >= MaxAttempts
       THEN /\ attempts' = 0 /\ poisoned' = poisoned + 1 /\ UNCHANGED <<queued, delayed>>
       ELSE /\ attempts' = attempts + 1 /\ queued' = TRUE /\ delayed' = FALSE /\ UNCHANGED poisoned
    /\ UNCHANGED <<pc, snap, ver, stored, version, read, made, seen, free, old, oldRead>>

\* step: The next day starts
NextDay ==
    /\ delayed
    /\ delayed' = FALSE /\ free' = PerDay
    /\ UNCHANGED <<pc, snap, ver, stored, version, queued, running, read, attempts, made, seen, old, oldRead, failed, poisoned>>

\* step: Another run of the post starts and reads the answers
OldStart ==
    /\ old = "start"
    /\ old' = "running" /\ oldRead' = stored
    /\ UNCHANGED <<pc, snap, ver, stored, version, queued, delayed, running, read, attempts, made, seen, free, failed, poisoned>>

\* rule: "Answers on a guess": a run settles only the answers that it read.
\* step: The other run of the post ends
OldEnd ==
    /\ old = "running"
    /\ old' = "done"
    /\ seen' = seen \cup (IF Fault = "old-run-settles" THEN stored ELSE oldRead \cap made)
    /\ UNCHANGED <<pc, snap, ver, stored, version, queued, delayed, running, read, attempts, made, free, oldRead, failed, poisoned>>

\* rule: "Answers on a guess": the sweep queues the job of a post with a yes that still waits.
\* step: The sweep queues the job of a yes that still waits
Sweep ==
    /\ Fault # "no-sweep"
    /\ ~queued /\ ~running /\ Pending # {}
    /\ queued' = TRUE /\ delayed' = FALSE /\ attempts' = 0
    /\ UNCHANGED <<pc, snap, ver, stored, version, running, read, made, seen, free, old, oldRead, failed, poisoned>>

Next ==
    \/ \E t \in Things : Read(t) \/ Write(t) \/ Queue(t) \/ Lose(t) \/ Finish(t)
    \/ Start \/ Fail \/ NextDay \/ OldStart \/ OldEnd \/ Sweep

Spec ==
    /\ Init /\ [][Next]_vars
    /\ \A t \in Things : WF_vars(Read(t)) /\ WF_vars(Write(t)) /\ WF_vars(Queue(t) \/ Lose(t)) /\ WF_vars(Finish(t))
    /\ WF_vars(Start) /\ WF_vars(NextDay) /\ WF_vars(Sweep)

NoAnswerIsLost == \A t \in Things : pc[t] \in {"queue", "done"} => t \in stored

PoisonOnlyAfterFailures == poisoned * MaxAttempts <= failed

EveryYesEnds == <>[](made = Things)
=============================================================================
