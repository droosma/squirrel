---- MODULE VaultSync ----
\* About docs/pipeline-contract.md, "Vault sync", and docs/vault-contract.md, "The line" and "States".
\* One node and its note, in the OneDrive of at most two accounts of one user. A comment "rule:" names the
\* sentence of a contract. A comment "step:" above an action gives the words that formal/check.sh prints.
\*
\* What the model leaves out, or makes simpler:
\* - A hash is <<content, ext, gone mark>>. content is the content hash. ext is all that changes the part above
\*   the line and not the content: the new name of a linked note.
\* - A request that is on its way arrives, is refused or is lost before its run gives up the lock. So no request
\*   of a stopped worker arrives after the next run started.
\* - The troubles (signed-out, full, busy and so on) are a lost request or a disconnect.
\* - A run writes this note and at most one other note (to count the writes after a disconnect).
\* - A merge of two users, with the rename of a file by Squirrel, and a new format version are not modelled (#1109).
\* - A request that Squirrel asks again is one step. That the asking fails is the same as a stop of the run.
\* - Each file of this model has the properties of the node, so each one fits a pending new note. The limit of 50
\*   unknown files is not modelled.
\*
\* One case is left out, and the pipeline contract names it (#1099): a new note that no run has found, because the
\* worker stopped or the request for it found nothing, and that the user then deletes or moves out, is written
\* again. `excused` marks such a file, a file that the user takes away while a delete of Squirrel waits, and a file
\* that the user moved back, which is not taken away any more.
EXTENDS Naturals, FiniteSets
CONSTANTS Accounts, Runs, MaxUser, MaxGraph, MaxConn, MaxFail, Fault

Names == 1..3
Slots == 1..4
None == <<0, 0, 0>>
NoId == <<"", 0>>
Off == "off"

VARIABLES conn, since, node, files, rows, run, lock, used, late, wrong
vars == <<conn, since, node, files, rows, run, lock, used, late, wrong>>

NoFile == [live |-> "none", name |-> 1, part |-> None, line |-> FALSE, mine |-> 0, wrote |-> 0, etag |-> 0,
           took |-> 0, touched |-> FALSE, excused |-> FALSE]
NoRow == [row |-> FALSE, id |-> NoId, name |-> 1, written |-> None, sending |-> None, state |-> "synced",
          notThere |-> FALSE, looked |-> FALSE, deleting |-> FALSE, unseen |-> FALSE]
NoReq == [type |-> "none", id |-> NoId, etag |-> 0, part |-> None, mine |-> 0, name |-> 1, state |-> "synced"]
Idle == [pc |-> "idle", acc |-> Off, at |-> 0, req |-> NoReq, more |-> FALSE]

\* rule: "A sign-in to another account hides the list of the first one and does not delete it."
Lists == IF Fault = "listPerUser" THEN {"user"} ELSE Accounts
L(a) == IF Fault = "listPerUser" THEN "user" ELSE a

Hash == <<node.content, node.ext, 0>>
\* rule: "It changes the list of written notes only while the connection with that account id and that time of the
\* sign-in is there"
Current(r) == conn = run[r].acc /\ since = run[r].at
Same(r) == Current(r) \/ Fault = "noCheck"

Init == /\ conn = CHOOSE a \in Accounts : TRUE
        /\ since = 0
        /\ node = [there |-> TRUE, content |-> 1, ext |-> 0]
        /\ files = [a \in Accounts |-> [k \in Slots |-> NoFile]]
        /\ rows = [l \in Lists |-> NoRow]
        /\ run = [r \in Runs |-> Idle]
        /\ lock = {}
        /\ used = [user |-> 0, graph |-> 0, conn |-> 0, fail |-> 0]
        /\ late = [a \in Accounts |-> 0]
        /\ wrong = {}

\* rule: "A note is due when its part above the line differs from that of its last confirmed write, when it has a
\* pending write", "a note with a delete that waits is due too" and "a stored note whose node is gone is due too,
\* until a run finds it `gone`, `yours` or not there."
Due(row) == IF ~row.row THEN node.there
            ELSE IF row.sending # None \/ row.deleting THEN TRUE
            ELSE IF node.there THEN row.written # Hash
            ELSE ~(row.notThere \/ row.state = "gone" \/ (row.state = "yours" /\ row.looked))

\* rule: "A `yours` note whose node goes is looked at once more"
Settleable(row) == row.row /\ ~Due(row) /\ row.looked /\ node.there
Settle(row) == IF Settleable(row) THEN [row EXCEPT !.looked = FALSE] ELSE row

Present(a, id) == id[1] = a /\ files[a][id[2]].live \in {"in", "out"}
InFolder(a, name) == {k \in Slots : files[a][k].live = "in" /\ files[a][k].name = name}
Free(a) == CHOOSE n \in Names : InFolder(a, n) = {} /\ \A m \in Names : m < n => InFolder(a, m) # {}

Put(r, row) == rows' = [rows EXCEPT ![L(run[r].acc)] = row]
Go(r, pc) == run' = [run EXCEPT ![r].pc = pc, ![r].req = NoReq]
Send(r, req) == run' = [run EXCEPT ![r].pc = "send", ![r].req = req]
End(r) == /\ run' = [run EXCEPT ![r] = Idle] /\ lock' = lock \ {r}
Row(r) == rows[L(run[r].acc)]

Confirmed(row, id, hash, state) ==
    IF Fault = "neverConfirmed" THEN [row EXCEPT !.id = id]
    ELSE [row EXCEPT !.id = id, !.written = hash, !.sending = None, !.state = state, !.looked = FALSE,
                     !.deleting = FALSE, !.unseen = FALSE]
\* rule: "Before an upload it stores the hashes as pending. When OneDrive confirms the write, they become the
\* confirmed ones"
Pending(row, hash) == IF Fault = "hashEarly" THEN [row EXCEPT !.written = hash, !.sending = None]
                      ELSE [row EXCEPT !.sending = hash, !.deleting = FALSE]

\* rule: "a pending replace of it is settled as deleted by the user: the pending hashes become the confirmed ones"
\* and "When a run finds that a note is not there and its node is gone, the row stays, marked as not there"
Deleted(row) == IF Fault = "replaceNotThere" \/ row.sending = None THEN [row EXCEPT !.notThere = TRUE, !.deleting = FALSE]
                ELSE [row EXCEPT !.notThere = TRUE, !.deleting = FALSE, !.written = row.sending, !.sending = None]
Lost(row) == IF row.deleting \/ Fault = "forgetsDeleted" THEN NoRow ELSE Deleted(row)
\* A new note that the run leaves without having found it.
Unfound(row) == row.row /\ row.id = NoId /\ row.sending # None
Abandon(r) == IF Unfound(Row(r)) THEN Put(r, [Row(r) EXCEPT !.unseen = TRUE]) ELSE UNCHANGED rows

\* rule: "A run takes an advisory lock for its user with "try" (`IVaultStore.TryLockRun`) and holds it until it ends"
\* step: A run starts and takes the lock of the user
StartRun(r) == /\ run[r].pc = "idle" /\ conn # Off /\ (lock = {} \/ Fault = "noLock")
               /\ Due(rows[L(conn)]) \/ Settleable(rows[L(conn)])
               /\ run' = [run EXCEPT ![r] = [pc |-> "names", acc |-> conn, at |-> since, req |-> NoReq, more |-> TRUE]]
               /\ lock' = lock \cup {r}
               /\ UNCHANGED <<conn, since, node, files, rows, used, late, wrong>>

\* rule: "The run lists the folder of Squirrel and every folder under it, and asks by OneDrive id for each stored note
\* that it did not see there." and "The next run that sees it in the folder again takes it as due once"
Named(a, row) ==
    IF row.id = NoId THEN row
    ELSE IF ~Present(a, row.id) \/ files[a][row.id[2]].live = "out" THEN [row EXCEPT !.notThere = TRUE]
    ELSE LET seen == [row EXCEPT !.name = files[a][row.id[2]].name]
         IN IF ~row.notThere THEN seen
            ELSE [seen EXCEPT !.notThere = FALSE, !.sending = IF row.sending # None THEN row.sending ELSE row.written]

\* rule: "A file is this note when its properties `squirrel` and `squirrel_id` are those of the note" and "When the
\* part hash is the pending one, the write is confirmed [...] Else the write stays pending"
Adopt(a, row, k) == IF files[a][k].line /\ files[a][k].part = row.sending
                    THEN Confirmed(row, <<a, k>>, row.sending, "synced")
                    ELSE [row EXCEPT !.id = <<a, k>>, !.unseen = FALSE]
InSquirrel(a) == {k \in Slots : files[a][k].live = "in"}
Found(a, row) ==
    IF ~Unfound(row) THEN row
    ELSE IF Fault = "pathOnly"
    THEN IF InFolder(a, row.name) = {} THEN row
         ELSE LET k == CHOOSE k \in InFolder(a, row.name) : TRUE
              IN IF files[a][k].line /\ files[a][k].part = row.sending THEN Adopt(a, row, k) ELSE NoRow
    ELSE IF InSquirrel(a) = {}
    THEN IF Fault = "neverAgain" THEN [row EXCEPT !.written = row.sending, !.sending = None] ELSE row
    ELSE LET exact == {k \in InSquirrel(a) : files[a][k].line /\ files[a][k].part = row.sending}
         IN Adopt(a, row, CHOOSE k \in (IF exact = {} THEN InSquirrel(a) ELSE exact) : TRUE)

\* step: Squirrel lists the folder and reads the present names, only when a note is due
ReadNames(r) == /\ run[r].pc = "names"
                /\ LET a == run[r].acc IN
                   IF ~Same(r) THEN End(r) /\ UNCHANGED rows
                   ELSE IF ~Due(Row(r)) THEN Go(r, "end") /\ UNCHANGED <<rows, lock>>
                   ELSE Put(r, Found(a, Named(a, Row(r)))) /\ Go(r, "note") /\ UNCHANGED lock
                /\ UNCHANGED <<conn, since, node, files, used, late, wrong>>

\* rule: "When an existing note is not there and its node is there, it has no pending write after this run, unless the
\* run writes it again." and "With the same format version, write it again, as a new note, only
\* when its content hash differs from the confirmed one"
Unchanged(row) == /\ row.written # None
                  /\ IF Fault = "renameRewrites" THEN row.written = Hash ELSE row.written[1] = node.content

\* rule: "A new note never replaces a file" and "Before each note, and again directly before its upload, rename or delete,
\* the run reads that the connection is still there and has the same account id and time of the sign-in"
Create(r, row) ==
    LET a == run[r].acc
        name == IF row.row THEN row.name ELSE Free(a)
        pending == Pending([row EXCEPT !.row = TRUE, !.name = name, !.state = "synced", !.notThere = FALSE,
                                       !.unseen = FALSE], Hash)
    IN /\ Put(r, pending)
       /\ Send(r, [NoReq EXCEPT !.type = "create", !.part = Hash, !.name = name])

\* rule: "When it is not there, the delete is done: the row leaves the list, and a node that is back gets its note as
\* a new one."
\* step: Squirrel looks what the note needs
Note(r) == /\ run[r].pc = "note"
           /\ LET a == run[r].acc
                  row == Row(r)
              IN IF ~Same(r) THEN End(r) /\ UNCHANGED rows
                 ELSE IF ~Due(row) THEN Go(r, "next") /\ UNCHANGED <<rows, lock>>
                 ELSE /\ UNCHANGED lock
                      /\ IF node.there
                         THEN IF row.row /\ row.notThere
                              THEN IF row.deleting
                                   THEN Create(r, [row EXCEPT !.id = NoId, !.written = None, !.sending = None,
                                                              !.deleting = FALSE])
                                   ELSE LET gone == Deleted(row)
                                        IN IF Unchanged(gone)
                                           THEN /\ Put(r, [gone EXCEPT !.written = Hash, !.sending = None,
                                                                       !.looked = FALSE])
                                                /\ Go(r, "next")
                                           ELSE Create(r, [gone EXCEPT !.id = NoId])
                              ELSE IF ~row.row \/ row.id = NoId THEN Create(r, row)
                              ELSE Go(r, "read") /\ UNCHANGED rows
                         ELSE IF row.id = NoId THEN Put(r, NoRow) /\ Go(r, "next")
                              ELSE IF row.notThere THEN Put(r, Lost(row)) /\ Go(r, "next")
                              ELSE Go(r, "read") /\ UNCHANGED rows
           /\ UNCHANGED <<conn, since, node, files, used, late, wrong>>

\* rule: "Every write and delete of an existing note has the steps of "Each write of an existing note"" and "Without
\* the line, the note is `yours`: stop."
\* rule: "For a node that is gone, a note with the line is deleted when the user did not write in it, else written as
\* `gone`." and "It adds the line of "States" only when that part does not hold it yet."
\* step: Squirrel reads the file and its ETag
Read(r) ==
    /\ run[r].pc = "read"
    /\ LET a == run[r].acc
           row == Row(r)
           f == files[a][row.id[2]]
           replace(hash, state) ==
               [NoReq EXCEPT !.type = "replace", !.id = row.id, !.etag = f.etag, !.part = hash, !.mine = f.mine,
                             !.state = state]
       IN IF ~Same(r) THEN End(r) /\ UNCHANGED rows
          ELSE /\ UNCHANGED lock
               /\ IF ~Present(a, row.id) \/ (f.live = "out" /\ Fault # "readsOutside")
                  THEN IF node.there
                       THEN Put(r, [row EXCEPT !.notThere = TRUE]) /\ Go(r, "note")
                       ELSE Put(r, Lost(row)) /\ Go(r, "next")
                  ELSE IF ~f.line /\ Fault # "noLineCheck"
                  THEN /\ Put(r, IF node.there
                                 THEN [row EXCEPT !.state = "yours", !.written = Hash, !.sending = None,
                                                  !.looked = FALSE, !.deleting = FALSE]
                                 ELSE [row EXCEPT !.state = "yours", !.sending = None, !.looked = TRUE,
                                                  !.written = IF row.sending = None THEN row.written ELSE row.sending,
                                                  !.deleting = FALSE])
                       /\ Go(r, "next")
                  ELSE IF node.there
                  THEN IF f.line /\ f.part = Hash
                       THEN Put(r, Confirmed(row, row.id, Hash, "synced")) /\ Go(r, "next")
                       ELSE Put(r, Pending(row, Hash)) /\ Send(r, replace(Hash, "synced"))
                  ELSE IF f.mine = 0
                  THEN /\ Put(r, [row EXCEPT !.deleting = Fault # "deleteNotPending"])
                       /\ Send(r, [NoReq EXCEPT !.type = "delete", !.id = row.id, !.etag = f.etag])
                  ELSE LET gone == <<f.part[1], f.part[2], 1>>
                       IN IF f.part = gone
                          THEN Put(r, Confirmed(row, row.id, gone, "gone")) /\ Go(r, "next")
                          ELSE Put(r, Pending(row, gone)) /\ Send(r, replace(gone, "gone"))
    /\ UNCHANGED <<conn, since, node, files, used, late, wrong>>

\* What OneDrive does with the request that is on its way.
Taken(a, req) == CASE req.type = "create" -> InFolder(a, req.name) = {}
                   [] req.type = "other" -> TRUE
                   [] OTHER -> /\ Present(a, req.id)
                               /\ files[a][req.id[2]].etag = req.etag \/ Fault = "noIfMatch"

Slot(a) == CHOOSE k \in Slots : files[a][k].live = "none" /\ \A m \in Slots : m < k => files[a][m].live # "none"

Apply(a, req) ==
    /\ late' = [late EXCEPT ![a] = IF conn = a \/ @ > 1 THEN @ ELSE @ + 1]
    /\ CASE req.type = "other" -> UNCHANGED <<files, wrong>>
         [] req.type = "create" ->
              /\ files' = [files EXCEPT ![a][Slot(a)] =
                             [NoFile EXCEPT !.live = "in", !.name = req.name, !.part = req.part, !.line = TRUE,
                                            !.etag = 1]]
              /\ wrong' = IF \E k \in Slots : files[a][k].took = req.part[1] /\ ~files[a][k].excused
                          THEN wrong \cup {"deletedWrittenAgain"} ELSE wrong
         [] OTHER ->
              LET f == files[a][req.id[2]]
              IN /\ files' = [files EXCEPT ![a][req.id[2]] =
                               IF req.type = "delete" THEN [f EXCEPT !.live = "removed", !.mine = 0]
                               ELSE [f EXCEPT !.part = req.part, !.mine = req.mine, !.line = TRUE, !.etag = @ + 1,
                                              !.touched = f.live = "out"]]
                 /\ wrong' = wrong \cup (IF f.line THEN {} ELSE {"wroteYours"})
                                   \cup (IF f.live = "out" THEN {"wroteOutside"} ELSE {})

\* rule: "When OneDrive confirms the write, they become the confirmed ones, with the OneDrive id"
\* step: OneDrive takes the request and its answer arrives
Arrives(r) ==
    /\ run[r].pc = "send"
    /\ LET a == run[r].acc
           req == run[r].req
           id == IF req.type = "create" THEN <<a, Slot(a)>> ELSE req.id
       IN /\ Taken(a, req) /\ Apply(a, req)
          /\ IF ~Same(r) THEN End(r) /\ Abandon(r)
             ELSE /\ UNCHANGED lock
                  /\ CASE req.type = "other" -> Go(r, "end") /\ UNCHANGED rows
                       [] req.type = "delete" -> Put(r, NoRow) /\ Go(r, "next")
                       [] OTHER -> Put(r, Confirmed(Row(r), id, req.part, req.state)) /\ Go(r, "next")
    /\ UNCHANGED <<conn, since, node, used>>

\* rule: "When OneDrive refuses step 4 because the file changed, start again at step 1" and "When the upload or delete
\* answers `missing`, the note is not there."
\* step: OneDrive refuses the request
Refused(r) ==
    /\ run[r].pc = "send" /\ ~Taken(run[r].acc, run[r].req)
    /\ LET a == run[r].acc
           req == run[r].req
       IN IF ~Same(r) THEN End(r) /\ UNCHANGED rows
          ELSE /\ UNCHANGED lock
               /\ IF req.type = "create" THEN Go(r, "next") /\ UNCHANGED rows
                  ELSE IF Present(a, req.id)
                  THEN /\ Go(r, "read")
                       /\ IF req.type = "delete" THEN Put(r, [Row(r) EXCEPT !.deleting = FALSE]) ELSE UNCHANGED rows
                  ELSE IF req.type = "delete"
                  THEN Put(r, Lost([Row(r) EXCEPT !.deleting = FALSE])) /\ Go(r, "next")
                  ELSE Put(r, [Row(r) EXCEPT !.notThere = TRUE]) /\ Go(r, "note")
    /\ UNCHANGED <<conn, since, node, files, used, late, wrong>>

\* rule: "A write that failed, or a worker that stopped, leaves them pending"
Fail == used.fail < MaxFail /\ used' = [used EXCEPT !.fail = @ + 1]
\* rule: "Ask at once. When the answer of an upload or a delete is lost (`out-of-reach`), the same run asks for the
\* file before it goes on"
\* step: The answer of the request is lost, and OneDrive took the request or never got it
AnswerLost(r) == /\ run[r].pc = "send" /\ run[r].req.type # "other" /\ Fail
                 /\ \/ Taken(run[r].acc, run[r].req) /\ Apply(run[r].acc, run[r].req)
                    \/ UNCHANGED <<files, late, wrong>>
                 /\ IF Fault = "noAsk" THEN End(r) ELSE run' = [run EXCEPT ![r].pc = "ask"] /\ UNCHANGED lock
                 /\ UNCHANGED <<conn, since, node, rows>>
\* step: OneDrive takes the request, and the run stops before its answer
StopsTaken(r) == /\ run[r].pc = "send" /\ run[r].req.type # "other" /\ Fail
                 /\ Taken(run[r].acc, run[r].req) /\ Apply(run[r].acc, run[r].req)
                 /\ End(r) /\ Abandon(r) /\ UNCHANGED <<conn, since, node>>
\* step: Squirrel asks for the file
Ask(r) ==
    /\ run[r].pc = "ask"
    /\ LET a == run[r].acc
           req == run[r].req
           row == Row(r)
           k == req.id[2]
       IN IF ~Same(r) THEN End(r) /\ Abandon(r)
          ELSE /\ UNCHANGED lock /\ Go(r, "next")
               /\ CASE req.type = "create" ->
                         IF InFolder(a, req.name) = {} THEN Abandon(r)
                         ELSE Put(r, Adopt(a, row, CHOOSE j \in InFolder(a, req.name) : TRUE))
                    [] req.type = "replace" ->
                         IF files[a][k].live = "in" /\ files[a][k].line /\ files[a][k].part = req.part
                         THEN Put(r, Confirmed(row, req.id, req.part, req.state)) ELSE UNCHANGED rows
                    [] OTHER -> IF files[a][k].live = "in" THEN UNCHANGED rows ELSE Put(r, NoRow)
    /\ UNCHANGED <<conn, since, node, files, used, late, wrong>>
\* step: The run stops, and a request on its way never arrives
Stops(r) == /\ run[r].pc # "idle" /\ Fail /\ End(r)
            /\ IF run[r].pc = "ask" THEN Abandon(r) ELSE UNCHANGED rows
            /\ UNCHANGED <<conn, since, node, files, late, wrong>>

\* step: Squirrel goes on to the next note of the run
Next_(r) ==
    /\ run[r].pc = "next"
    /\ IF run[r].more /\ Same(r)
       THEN \/ run' = [run EXCEPT ![r].pc = "send", ![r].req = [NoReq EXCEPT !.type = "other"], ![r].more = FALSE]
            \/ Go(r, "end")
       ELSE Go(r, "end")
    /\ UNCHANGED <<conn, since, node, files, rows, lock, used, late, wrong>>

\* step: The run ends and stores what is settled
Finish(r) == /\ run[r].pc = "end"
             /\ IF Current(r) THEN Put(r, Settle(Row(r))) ELSE UNCHANGED rows
             /\ End(r) /\ UNCHANGED <<conn, since, node, files, used, late, wrong>>

User == used.user < MaxUser /\ used' = [used EXCEPT !.user = @ + 1]
Change(a, k, f) == /\ User /\ files' = [files EXCEPT ![a][k] = [f EXCEPT !.etag = @ + 1]]
                   /\ UNCHANGED <<conn, since, node, rows, run, lock, late, wrong>>
Here(a, k) == files[a][k].live \in {"in", "out"}

\* step: The user writes in the note
UserWrites(a, k) == /\ Here(a, k)
                    /\ Change(a, k, [files[a][k] EXCEPT !.mine = files[a][k].wrote + 1, !.wrote = @ + 1])
\* step: The user removes the line
RemovesLine(a, k) == /\ Here(a, k) /\ files[a][k].line
                     /\ Change(a, k, [files[a][k] EXCEPT !.line = FALSE, !.touched = TRUE])
\* step: The user puts the line back
PutsLineBack(a, k) == /\ Here(a, k) /\ ~files[a][k].line
                      /\ Change(a, k, [files[a][k] EXCEPT !.line = TRUE])
Excused(a, k) == LET row == rows[L(a)]
                 IN \/ row.deleting /\ row.id = <<a, k>>
                    \/ Unfound(row) /\ (row.unseen \/ \E r \in Runs : run[r].pc = "ask" /\ run[r].acc = a)
                    \/ files[a][k].excused /\ row.id # <<a, k>>
\* step: The user deletes the note
Deletes(a, k) == /\ Here(a, k)
                 /\ Change(a, k, [files[a][k] EXCEPT !.live = "deleted", !.touched = TRUE,
                                             !.took = IF files[a][k].live = "out" THEN @ ELSE files[a][k].part[1],
                                             !.excused = IF files[a][k].live = "out" THEN @ ELSE Excused(a, k)])
\* step: The user renames the note
Renames(a, k) == /\ files[a][k].live = "in"
                 /\ \E n \in Names : /\ InFolder(a, n) = {}
                                     /\ Change(a, k, [files[a][k] EXCEPT !.name = n])
\* step: The user moves the note out of the folder of Squirrel
MovesOut(a, k) == /\ files[a][k].live = "in"
                  /\ Change(a, k, [files[a][k] EXCEPT !.live = "out", !.took = files[a][k].part[1], !.touched = TRUE,
                                                      !.excused = Excused(a, k)])
\* step: The user moves the note back
MovesBack(a, k) == /\ files[a][k].live = "out" /\ InFolder(a, files[a][k].name) = {}
                   /\ Change(a, k, [files[a][k] EXCEPT !.live = "in", !.excused = TRUE])

Graph == used.graph < MaxGraph /\ used' = [used EXCEPT !.graph = @ + 1] /\ UNCHANGED <<conn, since, files, rows, run, lock, late, wrong>>
\* step: The link changes
LinkChanges == Graph /\ node.there /\ node' = [node EXCEPT !.content = @ + 1]
\* step: A linked note gets a new name, so the part above the line changes and the content does not
LinkedRename == Graph /\ node.there /\ node' = [node EXCEPT !.ext = @ + 1]
\* step: The link is deleted
LinkDeleted == Graph /\ node.there /\ node' = [node EXCEPT !.there = FALSE]
\* step: The node comes back, with the same content or a new one
NodeReturns == /\ Graph /\ ~node.there
               /\ \E c \in {node.content, node.content + 1} : node' = [node EXCEPT !.there = TRUE, !.content = c]

Connection == used.conn < MaxConn /\ used' = [used EXCEPT !.conn = @ + 1] /\ UNCHANGED <<node, files, rows, run, lock, wrong>>
\* rule: "`DELETE /api/settings/onedrive` and a new sign-in" (vault contract, "Accounts")
\* step: The user disconnects
Disconnects == Connection /\ conn # Off /\ conn' = Off /\ UNCHANGED <<since, late>>
\* step: The user signs in to an account, the same one or another one
SignsIn(a) == Connection /\ conn # a /\ conn' = a /\ since' = used'.conn /\ late' = [late EXCEPT ![a] = 0]

Work(r) == ReadNames(r) \/ Note(r) \/ Read(r) \/ Arrives(r) \/ Refused(r) \/ Ask(r) \/ Next_(r) \/ Finish(r)
Events == \/ \E a \in Accounts, k \in Slots :
                 \/ UserWrites(a, k) \/ RemovesLine(a, k) \/ PutsLineBack(a, k) \/ Deletes(a, k)
                 \/ Renames(a, k) \/ MovesOut(a, k) \/ MovesBack(a, k)
          \/ LinkChanges \/ LinkedRename \/ LinkDeleted \/ NodeReturns
          \/ Disconnects \/ \E a \in Accounts : SignsIn(a)
Next == \/ \E r \in Runs : StartRun(r) \/ Work(r) \/ AnswerLost(r) \/ StopsTaken(r) \/ Stops(r)
        \/ Events
Spec == Init /\ [][Next]_vars /\ \A r \in Runs : WF_vars(StartRun(r)) /\ WF_vars(Work(r))

\* rule: "A write keeps everything from the start of the line to the end of the file, byte for byte" and "When the
\* node is gone, the note has the line and the user did not write in it, Squirrel deletes the note"
NoWordIsLost == \A a \in Accounts, k \in Slots :
                    files[a][k].live = "deleted" \/ files[a][k].mine = files[a][k].wrote
\* rule: "No note is made twice." In each account; a file that the user deleted or moved out is the user's from then on.
OneFilePerNode == \A a \in Accounts :
                      Cardinality({k \in Slots : files[a][k].live = "in" /\ files[a][k].took = 0}) <= 1
\* rule: "When the user deletes a note, Squirrel writes it again only after its own content changes"
\* The content must differ from the content that the user took away.
DeletedStaysDeleted == "deletedWrittenAgain" \notin wrong
\* rule: "A note that was moved out of the folder of Squirrel is not there [...] so a note that moved between the list
\* and the read is left alone too."
OutsideAlone == "wroteOutside" \notin wrong
\* rule: "at most the one upload that is on its way still arrives"
OneWriteAfterDisconnect == \A a \in Accounts : late[a] <= 1
\* rule: "It writes nothing and does not delete the note."
YoursNeverWritten == "wroteYours" \notin wrong
\* rule: "It keeps the part above the line up to date". So a note that no run will look at again is up to date,
\* unless the user took it away or removed the line.
NotDueIsCurrent ==
    (conn # Off /\ lock = {} /\ node.there /\ rows[L(conn)].row /\ ~Due(rows[L(conn)])) =>
        LET id == rows[L(conn)].id
        IN /\ id # NoId /\ id[1] = conn
           /\ files[conn][id[2]].touched \/ (files[conn][id[2]].live # "removed" /\ files[conn][id[2]].part = Hash)
\* The model has room for each file.
Room == \A a \in Accounts : \E k \in Slots : files[a][k].live = "none"

\* rule: "A run with no due note makes no request to Microsoft." When nothing changes any more, every note is up to
\* date and no run has work.
EndsQuiet == <>[](lock = {} /\ (conn # Off => ~Due(rows[L(conn)]) /\ ~Settleable(rows[L(conn)])))
====
