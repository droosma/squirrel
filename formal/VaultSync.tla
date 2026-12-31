---- MODULE VaultSync ----
\* About docs/pipeline-contract.md, "Vault sync", and docs/vault-contract.md, "The line" and "States".
\* One node and its note, in the OneDrive of at most two accounts of one user. With Merge, another user with a note
\* of its own in the first account is merged into this one. A comment "rule:" names the
\* sentence of a contract. A comment "step:" above an action gives the words that formal/check.sh prints.
\*
\* What the model leaves out, or makes simpler:
\* - A hash is <<content, ext, gone mark, format, ids>>. The part hash is the first four: ext is all that changes the
\*   part above the line and not the content, the new name of a linked note. The content hash is content, format and
\*   ids: ids are the node ids that a merge joins, which the part above the line does not show.
\* - A request that is on its way arrives, is refused or is lost before its run gives up the lock. So no request
\*   of a stopped worker arrives after the next run started.
\* - The troubles (signed-out, full, busy and so on) are a lost request or a disconnect.
\* - A run writes this note and at most one other note (to count the writes after a disconnect).
\* - A merge of two users: the user that is merged has one confirmed note, `synced` or `gone`, in account "a", and runs
\*   no job of its own. The list of the user that stays holds the node (`rows[l][1]`) and at most one note of a node that
\*   is gone (`rows[l][2]`). Either that list has a confirmed note of the same node at the start, in another folder and
\*   with the same name, or it has none. A run works on one of the two rows.
\* - Not modelled of a merge: the move of the connection, a second merged account, a row that takes a number because
\*   of a file that Squirrel did not write, and that each moved row is looked at again.
\* - With a merge, the settings have at most one step of the user (MaxUser). No planted fault of a merge needs two.
\* - A new format version comes with a release, so no run is active at that moment.
\* - A request that Squirrel asks again is one step. That the asking fails is the same as a stop of the run.
\* - Each file of this model has the properties of the node, so each one fits a pending new note. The limit of 50
\*   unknown files is not modelled.
\*
\* One case is left out, and the pipeline contract names it (#1099): a new note that no run has found, because the
\* worker stopped or the request for it found nothing, and that the user then deletes or moves out, is written
\* again. `excused` marks such a file, a file that the user takes away while a delete of Squirrel waits, and a file
\* that the user moved back, which is not taken away any more.
EXTENDS Naturals, FiniteSets, Sequences
CONSTANTS Accounts, Runs, MaxUser, MaxGraph, MaxConn, MaxFail, MaxFormat, Merge, Fault

Names == 1..3
\* The title of the book or tool that the link is, once Squirrel found it.
Title == 3
Slots == 1..5
Notes == 1..2
None == <<0, 0, 0, 0, 0>>
NoId == <<"", 0>>
Off == "off"

VARIABLES conn, since, node, files, rows, run, lock, used, late, wrong, fmt, theirs
vars == <<conn, since, node, files, rows, run, lock, used, late, wrong, fmt, theirs>>

NoFile == [live |-> "none", name |-> 1, part |-> None, line |-> FALSE, mine |-> 0, wrote |-> 0, etag |-> 0,
           took |-> 0, touched |-> FALSE, excused |-> FALSE,
           dir |-> 1, userNamed |-> FALSE, other |-> FALSE]
NoRow == [row |-> FALSE, id |-> NoId, name |-> 1, written |-> None, sending |-> None, state |-> "synced",
          notThere |-> FALSE, looked |-> FALSE, deleting |-> FALSE, unseen |-> FALSE, format |-> 1, fileName |-> 0, chosen |-> FALSE]
NoReq == [type |-> "none", id |-> NoId, etag |-> 0, part |-> None, mine |-> 0, name |-> 1, state |-> "synced", was |-> 0]
Idle == [pc |-> "idle", acc |-> Off, at |-> 0, req |-> NoReq, more |-> FALSE, n |-> 1, stale |-> FALSE]

\* rule: "A sign-in to another account hides the list of the first one and does not delete it."
Lists == IF Fault = "listPerUser" THEN {"user"} ELSE Accounts
L(a) == IF Fault = "listPerUser" THEN "user" ELSE a

\* rule: "A change of the bytes that the same graph gives raises it" (vault contract, format version)
Hash == <<node.content, node.ext, 0, fmt, node.ids>>
PartEq(x, y) == SubSeq(x, 1, 4) = SubSeq(y, 1, 4)
\* rule: "It changes the list of written notes only while the connection with that account id and that time of the
\* sign-in is there"
Current(r) == conn = run[r].acc /\ since = run[r].at
Same(r) == Current(r) \/ Fault = "noCheck"

\* The note of the user that is merged, `synced`, or `gone` with the words of that user below the line.
TheirPart(gone) == <<1, 0, IF gone THEN 1 ELSE 0, 1, 0>>
TheirFile(gone, dir) == [NoFile EXCEPT !.live = "in", !.part = TheirPart(gone), !.line = TRUE, !.etag = 1, !.dir = dir,
                                       !.mine = IF gone THEN 1 ELSE 0, !.wrote = IF gone THEN 1 ELSE 0, !.other = TRUE]
OwnFile == [NoFile EXCEPT !.live = "in", !.part = <<1, 0, 0, 1, 0>>, !.line = TRUE, !.etag = 1]
RowOf(slot, part, state) == [NoRow EXCEPT !.row = TRUE, !.id = <<"a", slot>>, !.written = part, !.state = state]

MergeStart ==
    \E gone \in BOOLEAN, has \in BOOLEAN :
        /\ theirs = RowOf(1, TheirPart(gone), IF gone THEN "gone" ELSE "synced")
        /\ files = [a \in Accounts |-> [k \in Slots |->
                      IF a # "a" THEN NoFile
                      ELSE IF k = 1 THEN TheirFile(gone, IF has THEN 2 ELSE 1)
                      ELSE IF k = 2 /\ has THEN OwnFile ELSE NoFile]]
        /\ rows = [l \in Lists |-> [n \in Notes |-> IF has /\ l = "a" /\ n = 1 THEN RowOf(2, <<1, 0, 0, 1, 0>>, "synced") ELSE NoRow]]

Init == /\ conn = CHOOSE a \in Accounts : TRUE
        /\ since = 0
        /\ node = [there |-> TRUE, content |-> 1, ext |-> 0, ids |-> 0, titled |-> FALSE]
        /\ IF Merge THEN MergeStart
           ELSE /\ theirs = NoRow
                /\ files = [a \in Accounts |-> [k \in Slots |-> NoFile]]
                /\ rows = [l \in Lists |-> [n \in Notes |-> NoRow]]
        /\ fmt = 1
        /\ run = [r \in Runs |-> Idle]
        /\ lock = {}
        /\ used = [user |-> 0, graph |-> 0, conn |-> 0, fail |-> 0]
        /\ late = [a \in Accounts |-> 0]
        /\ wrong = {}

\* rule: "A note is due when its part above the line differs from that of its last confirmed write, when it has a
\* pending write, or when it is there and its file has to be renamed, in each state", "a note that is not there, whose node is there and that has
\* no present format version, is due too", "a note with a delete that waits is due too" and "a stored note whose node is
\* gone is due too, until a run finds it `gone`, `yours` or not there."
RenameWaits(row) == row.fileName # 0 /\ ~row.notThere /\ Fault # "renameNotDue"
\* rule: "An item note that is there takes the title, and Squirrel renames its file [...] when all of these hold: the
\* note is `synced` and in the folder, its name is the one that Squirrel made [...] and no other note and no file of the
\* user has the title." (vault contract, "The name"). A file of the user with the title keeps the real run due without a
\* write; the model leaves that out.
\* rule: "A run that reads a name of a file that is neither the name nor the stored file name of its row stores the mark
\* 'named by the user' with the row" (`chosen`).
RetitleWaits(row) == /\ node.titled /\ node.there /\ row.row /\ row.state = "synced" /\ row.id # NoId /\ ~row.notThere
                     /\ row.fileName = 0 /\ row.name # Title
                     /\ \A m \in Notes : rows[L(row.id[1])][m].row => rows[L(row.id[1])][m].name # Title
                     /\ \A k \in Slots : files[row.id[1]][k].live = "in" => files[row.id[1]][k].name # Title
                     /\ row.chosen => Fault = "retitlesUsersName"
Differs(row) == IF Fault = "formatNotDue"
                THEN <<row.written[1], row.written[2], row.written[3]>> # <<node.content, node.ext, 0>>
                ELSE ~PartEq(row.written, Hash)
Due(row, there) ==
    IF ~row.row THEN there
    ELSE IF row.sending # None \/ row.deleting THEN TRUE
    ELSE IF there THEN Differs(row) \/ RenameWaits(row) \/ RetitleWaits(row) \/ (row.notThere /\ row.format # fmt)
    ELSE RenameWaits(row) \/ ~(row.notThere \/ row.state = "gone" \/ (row.state = "yours" /\ row.looked))

\* rule: "A run stores the present format version of a note only with a content hash of that version. So a note whose
\* node is gone keeps its format version, also when a run writes it as `gone` or finds it `yours`"
GoneFormat(row) == IF Fault = "goneTakesFormat" THEN fmt ELSE row.format

\* rule: "A `yours` note whose node goes is looked at once more" and "A run stores the present format version for each
\* note that it looks at and whose node is there, also when its part did not change: at once for a note that is not due" and "A note that is not
\* due and had another format version also gets the present content hash as its confirmed one."
Settle(row, there) ==
    IF ~row.row \/ Due(row, there) \/ (row.notThere /\ ~there) THEN row
    ELSE [row EXCEPT !.looked = IF there THEN FALSE ELSE @,
                     !.format = IF there THEN fmt ELSE GoneFormat(row),
                     !.written = IF row.format # fmt /\ there /\ @ # None /\ Fault # "settleKeepsContent"
                                 THEN Hash ELSE @]
Settleable(row, there) == Settle(row, there) # row

Present(a, id) == id[1] = a /\ files[a][id[2]].live \in {"in", "out"}
InFolder(a, name) == {k \in Slots : files[a][k].live = "in" /\ files[a][k].name = name}
InDir(a, name, dir) == {k \in InFolder(a, name) : files[a][k].dir = dir}
Free(a) == CHOOSE n \in Names : InFolder(a, n) = {} /\ \A m \in Names : m < n => InFolder(a, m) # {}

Put(r, row) == rows' = [rows EXCEPT ![L(run[r].acc)][run[r].n] = row]
Go(r, pc) == run' = [run EXCEPT ![r].pc = pc, ![r].req = NoReq, ![r].stale = FALSE]
Send(r, req) == run' = [run EXCEPT ![r].pc = "send", ![r].req = req, ![r].stale = FALSE]
End(r) == /\ run' = [run EXCEPT ![r] = Idle] /\ lock' = lock \ {r}
\* A stale run read the list before a merge gave it the note of the node.
Row(r) == IF run[r].stale THEN NoRow ELSE rows[L(run[r].acc)][run[r].n]
There(n) == n = 1 /\ node.there
NodeThere(r) == There(run[r].n)

Confirmed(row, id, hash, state) ==
    IF Fault = "neverConfirmed" THEN [row EXCEPT !.id = id]
    ELSE [row EXCEPT !.id = id, !.written = hash, !.sending = None, !.state = state, !.looked = FALSE,
                     !.deleting = FALSE, !.unseen = FALSE, !.fileName = 0,
                     !.format = IF state = "synced" THEN hash[4] ELSE GoneFormat(row)]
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
               /\ \E n \in Notes :
                     /\ Due(rows[L(conn)][n], There(n)) \/ Settleable(rows[L(conn)][n], There(n))
                     /\ run' = [run EXCEPT ![r] = [Idle EXCEPT !.pc = "names", !.acc = conn, !.at = since,
                                                              !.more = TRUE, !.n = n]]
               /\ lock' = lock \cup {r}
               /\ UNCHANGED <<conn, since, node, files, rows, used, late, wrong, fmt, theirs>>

\* rule: "A file that still has the stored file name of a rename that waits keeps the name of the list" and "A new name
\* that would give two notes of the list one name (the user gave two files in different folders one name) is not
\* stored, and that note keeps its stored name."
\* rule: "The run lists the folder of Squirrel and every folder under it, and asks by OneDrive id for each stored note
\* that it did not see there." and "The next run that sees it in the folder again takes it as due once"
Named(r, a, row) ==
    IF row.id = NoId THEN row
    ELSE IF ~Present(a, row.id) \/ files[a][row.id[2]].live = "out" THEN [row EXCEPT !.notThere = TRUE]
    ELSE LET name == files[a][row.id[2]].name
             mate == rows[L(a)][3 - run[r].n]
             keep == \/ name = row.fileName /\ Fault # "takesFileName"
                     \/ mate.row /\ mate.name = name /\ Fault # "storesClash"
             chose == [row EXCEPT !.chosen = @ \/ (name # row.name /\ name # row.fileName)]
             seen == IF keep THEN chose
                     ELSE [chose EXCEPT !.name = name, !.fileName = 0]
         IN IF ~row.notThere THEN seen
            ELSE [seen EXCEPT !.notThere = FALSE, !.sending = IF row.sending # None THEN row.sending ELSE row.written]

\* rule: "The run takes the OneDrive id and the name of the file (not a name that another row has)."
\* rule: "A file is this note when its properties `squirrel` and `squirrel_id` are those of the note" and "When the
\* part hash is the pending one, the write is confirmed [...] Else the write stays pending"
Adopt(a, row, k) ==
    LET mate(name) == \E m \in Notes : rows[L(a)][m].row /\ rows[L(a)][m].id # row.id /\ rows[L(a)][m].name = name
        chose == [row EXCEPT !.chosen = @ \/ (files[a][k].name # row.name /\ files[a][k].name # row.fileName)]
        named == IF files[a][k].name = row.fileName \/ files[a][k].name = row.name \/ mate(files[a][k].name) THEN chose
                 ELSE [chose EXCEPT !.name = files[a][k].name, !.fileName = 0]
    IN IF files[a][k].line /\ files[a][k].part = row.sending
       THEN Confirmed(named, <<a, k>>, row.sending, "synced")
       ELSE [named EXCEPT !.id = <<a, k>>, !.unseen = FALSE]
InSquirrel(a) == {k \in Slots : files[a][k].live = "in" /\ ~files[a][k].other}
\* rule: "When a file that the run does not know has its stored name, the pending note takes the next number."
Renumbered(a, row, mate) ==
    IF InFolder(a, row.name) = {} \/ Fault = "keepsTakenName" THEN row
    ELSE [row EXCEPT !.name = CHOOSE n \in Names : InFolder(a, n) = {} /\ ~(mate.row /\ mate.name = n)]
Found(a, row, mate) ==
    IF ~Unfound(row) THEN row
    ELSE IF Fault = "pathOnly"
    THEN IF InFolder(a, row.name) = {} THEN row
         ELSE LET k == CHOOSE k \in InFolder(a, row.name) : TRUE
              IN IF files[a][k].line /\ files[a][k].part = row.sending THEN Adopt(a, row, k) ELSE NoRow
    ELSE IF InSquirrel(a) = {}
    THEN IF Fault = "neverAgain" THEN [row EXCEPT !.written = row.sending, !.sending = None]
         ELSE Renumbered(a, row, mate)
    ELSE LET exact == {k \in InSquirrel(a) : files[a][k].line /\ files[a][k].part = row.sending}
         IN Adopt(a, row, CHOOSE k \in (IF exact = {} THEN InSquirrel(a) ELSE exact) : TRUE)

Taking(a, row, new) ==
    IF new.name # row.name /\ row.id # NoId /\ Present(a, row.id) /\ ~files[a][row.id[2]].userNamed
    THEN wrong' = wrong \cup {"tookOwnName"} ELSE UNCHANGED wrong
\* step: Squirrel lists the folder and reads the present names, only when a note is due
ReadNames(r) == /\ run[r].pc = "names"
                /\ LET a == run[r].acc IN
                   IF ~Same(r) THEN End(r) /\ UNCHANGED <<rows, wrong>>
                   ELSE IF ~Due(Row(r), NodeThere(r)) THEN Go(r, "end") /\ UNCHANGED <<rows, lock, wrong>>
                   ELSE LET new == Found(a, Named(r, a, Row(r)), rows[L(a)][3 - run[r].n])
                            retitle == run[r].n = 1 /\ RetitleWaits(new)
                            \* rule: "A rename that waits is dropped when the file of another note holds its name"
                            mate == rows[L(a)][3 - run[r].n]
                            drop == /\ new.fileName # 0 /\ ~new.notThere /\ ~(mate.row /\ mate.name = new.fileName)
                                    /\ \E k \in InFolder(a, new.name) : <<a, k>> # new.id
                            next == IF retitle THEN [new EXCEPT !.name = Title, !.fileName = new.name]
                                    ELSE IF drop THEN [new EXCEPT !.name = new.fileName, !.fileName = 0]
                                    ELSE new
                        IN /\ Put(r, next)
                           \* A user who gives a file the name that the row holds already leaves nothing that a run can see.
                           /\ IF retitle /\ files[a][new.id[2]].userNamed
                                 /\ (new.chosen \/ files[a][new.id[2]].name # Row(r).name)
                              THEN wrong' = wrong \cup {"renamedUsersName"}
                              ELSE Taking(a, Row(r), new)
                           /\ Go(r, "note") /\ UNCHANGED lock
                /\ UNCHANGED <<conn, since, node, files, used, late, fmt, theirs>>

\* rule: "When an existing note is not there and its node is there, it has no pending write after this run, unless the
\* run writes it again. When its format version differs from the present one, do not write it again in this run, also
\* when its content changed" and "With the same format version, write it again, as a new note, only when its content
\* hash differs from the confirmed one"
Unchanged(row) == /\ row.written # None
                  /\ \/ row.format # fmt /\ Fault # "writtenByFormat"
                     \/ IF Fault = "renameRewrites" THEN PartEq(row.written, Hash)
                        ELSE <<row.written[1], row.written[4], row.written[5]>> = <<node.content, fmt, node.ids>>

\* rule: "A new note never replaces a file" and "Before each note, and again directly before its upload, rename or delete,
\* the run reads that the connection is still there and has the same account id and time of the sign-in"
Create(r, row) ==
    LET a == run[r].acc
        name == IF row.row THEN row.name ELSE Free(a)
        pending == Pending([row EXCEPT !.row = TRUE, !.name = name, !.state = "synced", !.notThere = FALSE,
                                       !.unseen = FALSE, !.format = fmt, !.fileName = 0], Hash)
    IN /\ Put(r, pending)
       /\ Send(r, [NoReq EXCEPT !.type = "create", !.part = Hash, !.name = name])

\* rule: "When it is not there, the delete is done: the row leaves the list, and a node that is back gets its note as
\* a new one."
\* step: Squirrel looks what the note needs
Note(r) == /\ run[r].pc = "note"
           /\ LET a == run[r].acc
                  row == Row(r)
              IN IF ~Same(r) THEN End(r) /\ UNCHANGED rows
                 ELSE IF ~Due(row, NodeThere(r)) THEN Go(r, "next") /\ UNCHANGED <<rows, lock>>
                 ELSE /\ UNCHANGED lock
                      /\ IF NodeThere(r)
                         THEN IF row.row /\ row.notThere
                              THEN IF row.deleting
                                   THEN Create(r, [row EXCEPT !.id = NoId, !.written = None, !.sending = None,
                                                              !.deleting = FALSE])
                                   ELSE LET gone == Deleted(row)
                                        IN IF Unchanged(gone)
                                           THEN /\ Put(r, [gone EXCEPT !.written = IF Fault = "confirmKeepsContent"
                                                                                   THEN @ ELSE Hash,
                                                                       !.sending = None, !.looked = FALSE,
                                                                       !.format = fmt])
                                                /\ Go(r, "next")
                                           ELSE Create(r, [gone EXCEPT !.id = NoId])
                              ELSE IF ~row.row \/ row.id = NoId THEN Create(r, row)
                              ELSE Go(r, "read") /\ UNCHANGED rows
                         ELSE IF row.id = NoId THEN Put(r, NoRow) /\ Go(r, "next")
                              ELSE IF row.notThere THEN Put(r, Lost(row)) /\ Go(r, "next")
                              ELSE Go(r, "read") /\ UNCHANGED rows
           /\ UNCHANGED <<conn, since, node, files, used, late, wrong, fmt, theirs>>

\* rule: "A row with a stored file name ("Merge two users") is renamed with `If-Match` before its part is written or its
\* `gone` line is added. A `yours` note is renamed too, and its bytes stay." and "A file with another name than the
\* stored file name and the name of the note was renamed by the user: Squirrel does not rename it"
ToRename(row, f) == /\ row.fileName # 0 /\ f.name # row.name
                    /\ f.name = row.fileName \/ Fault = "renameAnyName"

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
                  THEN IF NodeThere(r)
                       THEN Put(r, [row EXCEPT !.notThere = TRUE]) /\ Go(r, "note")
                       ELSE Put(r, Lost(row)) /\ Go(r, "next")
                  ELSE IF ToRename(row, f) /\ (NodeThere(r) \/ ~f.line \/ f.mine # 0)
                  THEN /\ Send(r, [NoReq EXCEPT !.type = "rename", !.id = row.id, !.etag = f.etag, !.name = row.name,
                                                !.was = row.fileName])
                       /\ UNCHANGED rows
                  ELSE IF ~f.line /\ Fault # "noLineCheck"
                  THEN /\ Put(r, IF NodeThere(r)
                                 THEN [row EXCEPT !.state = "yours", !.written = Hash, !.sending = None,
                                                  !.looked = FALSE, !.deleting = FALSE, !.format = fmt,
                                                  !.fileName = 0]
                                 ELSE [row EXCEPT !.state = "yours", !.sending = None, !.looked = TRUE,
                                                  !.written = IF row.sending = None THEN row.written ELSE row.sending,
                                                  !.deleting = FALSE, !.format = GoneFormat(row), !.fileName = 0])
                       /\ Go(r, "next")
                  ELSE IF NodeThere(r)
                  THEN IF f.line /\ PartEq(f.part, Hash)
                       THEN Put(r, Confirmed(row, row.id, Hash, "synced")) /\ Go(r, "next")
                       ELSE Put(r, Pending(row, Hash)) /\ Send(r, replace(Hash, "synced"))
                  ELSE IF f.mine = 0 \/ Fault = "deletesWords"
                  THEN /\ Put(r, [row EXCEPT !.deleting = Fault # "deleteNotPending"])
                       /\ Send(r, [NoReq EXCEPT !.type = "delete", !.id = row.id, !.etag = f.etag])
                  ELSE LET gone == [f.part EXCEPT ![3] = 1]
                       IN IF f.part = gone
                          THEN Put(r, Confirmed(row, row.id, gone, "gone")) /\ Go(r, "next")
                          ELSE Put(r, Pending(row, gone)) /\ Send(r, replace(gone, "gone"))
    /\ UNCHANGED <<conn, since, node, files, used, late, wrong, fmt, theirs>>

\* What OneDrive does with the request that is on its way.
Taken(a, req) == CASE req.type = "create" -> InDir(a, req.name, 1) = {}
                   [] req.type = "other" -> TRUE
                   [] req.type = "rename" ->
                        /\ Present(a, req.id)
                        /\ InDir(a, req.name, files[a][req.id[2]].dir) = {}
                        /\ files[a][req.id[2]].etag = req.etag \/ Fault = "renameNoIfMatch"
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
              /\ wrong' = IF \E k \in Slots : files[a][k].took = req.part[1] /\ ~files[a][k].excused /\ ~files[a][k].other
                          THEN wrong \cup {"deletedWrittenAgain"} ELSE wrong
         [] req.type = "rename" ->
              LET f == files[a][req.id[2]]
              IN /\ files' = [files EXCEPT ![a][req.id[2]] =
                               [f EXCEPT !.name = req.name, !.userNamed = FALSE, !.etag = @ + 1,
                                         !.touched = @ \/ f.live = "out"]]
                 /\ wrong' = wrong \cup (IF f.live = "out" THEN {"wroteOutside"} ELSE {})
                                   \cup (IF f.userNamed /\ f.name # req.was THEN {"renamedUsersName"} ELSE {})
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
                       [] req.type = "rename" -> Go(r, "read") /\ UNCHANGED rows
                       [] req.type = "delete" -> Put(r, NoRow) /\ Go(r, "next")
                       [] OTHER -> Put(r, Confirmed(Row(r), id, req.part, req.state)) /\ Go(r, "next")
    /\ UNCHANGED <<conn, since, node, used, fmt, theirs>>

\* rule: "When OneDrive refuses step 4 because the file changed, start again at step 1" and "When the upload or delete
\* answers `missing`, the note is not there."
\* step: OneDrive refuses the request
Refused(r) ==
    /\ run[r].pc = "send" /\ ~Taken(run[r].acc, run[r].req)
    /\ LET a == run[r].acc
           req == run[r].req
       IN IF ~Same(r) THEN End(r) /\ UNCHANGED rows
          ELSE /\ UNCHANGED lock
               \* A rename to a name that another file holds is refused at each try; the run leaves the note after the last one.
               /\ IF req.type = "create" \/ (req.type = "rename" /\ Present(a, req.id) /\ InFolder(a, req.name) # {})
                  THEN Go(r, "next") /\ UNCHANGED rows
                  ELSE IF Present(a, req.id)
                  THEN /\ Go(r, "read")
                       /\ IF req.type = "delete" THEN Put(r, [Row(r) EXCEPT !.deleting = FALSE]) ELSE UNCHANGED rows
                  ELSE IF req.type = "delete"
                  THEN Put(r, Lost([Row(r) EXCEPT !.deleting = FALSE])) /\ Go(r, "next")
                  ELSE Put(r, [Row(r) EXCEPT !.notThere = TRUE]) /\ Go(r, "note")
    /\ UNCHANGED <<conn, since, node, files, used, late, wrong, fmt, theirs>>

\* rule: "A write that failed, or a worker that stopped, leaves them pending"
Fail == used.fail < MaxFail /\ used' = [used EXCEPT !.fail = @ + 1]
\* rule: "Ask at once. When the answer of an upload or a delete is lost (`out-of-reach`), the same run asks for the
\* file before it goes on"
\* step: The answer of the request is lost, and OneDrive took the request or never got it
AnswerLost(r) == /\ run[r].pc = "send" /\ run[r].req.type # "other" /\ Fail
                 /\ \/ Taken(run[r].acc, run[r].req) /\ Apply(run[r].acc, run[r].req)
                    \/ UNCHANGED <<files, late, wrong>>
                 /\ IF Fault = "noAsk" THEN End(r)
                    ELSE /\ run' = [run EXCEPT ![r].pc = IF run[r].req.type = "rename" THEN "next" ELSE "ask"]
                         /\ UNCHANGED lock
                 /\ UNCHANGED <<conn, since, node, rows, fmt, theirs>>
\* step: OneDrive takes the request, and the run stops before its answer
StopsTaken(r) == /\ run[r].pc = "send" /\ run[r].req.type # "other" /\ Fail
                 /\ Taken(run[r].acc, run[r].req) /\ Apply(run[r].acc, run[r].req)
                 /\ End(r) /\ Abandon(r) /\ UNCHANGED <<conn, since, node, fmt, theirs>>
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
                         IF InDir(a, req.name, 1) \cap InSquirrel(a) = {} THEN Abandon(r)
                         ELSE Put(r, Adopt(a, row, CHOOSE j \in InDir(a, req.name, 1) \cap InSquirrel(a) : TRUE))
                    [] req.type = "replace" ->
                         IF files[a][k].live = "in" /\ files[a][k].line /\ files[a][k].part = req.part
                         THEN Put(r, Confirmed(row, req.id, req.part, req.state)) ELSE UNCHANGED rows
                    [] OTHER -> IF files[a][k].live = "in" THEN UNCHANGED rows ELSE Put(r, NoRow)
    /\ UNCHANGED <<conn, since, node, files, used, late, wrong, fmt, theirs>>
\* step: The run stops, and a request on its way never arrives
Stops(r) == /\ run[r].pc # "idle" /\ Fail /\ End(r)
            /\ IF run[r].pc = "ask" THEN Abandon(r) ELSE UNCHANGED rows
            /\ UNCHANGED <<conn, since, node, files, late, wrong, fmt, theirs>>

\* step: Squirrel goes on to the next note of the run
Next_(r) ==
    /\ run[r].pc = "next"
    /\ IF run[r].more /\ Same(r)
       THEN \/ run' = [run EXCEPT ![r].pc = "send", ![r].req = [NoReq EXCEPT !.type = "other"], ![r].more = FALSE]
            \/ Go(r, "end")
       ELSE Go(r, "end")
    /\ UNCHANGED <<conn, since, node, files, rows, lock, used, late, wrong, fmt, theirs>>

\* step: The run ends and stores what is settled
Finish(r) == /\ run[r].pc = "end"
             /\ IF Current(r)
                THEN LET l == L(run[r].acc)
                     IN rows' = [rows EXCEPT ![l] = [n \in Notes |-> Settle(rows[l][n], There(n))]]
                ELSE UNCHANGED rows
             /\ End(r) /\ UNCHANGED <<conn, since, node, files, used, late, wrong, fmt, theirs>>

User == used.user < MaxUser /\ used' = [used EXCEPT !.user = @ + 1]
Change(a, k, f) == /\ User /\ files' = [files EXCEPT ![a][k] = [f EXCEPT !.etag = @ + 1]]
                   /\ UNCHANGED <<conn, since, node, rows, run, lock, late, wrong, fmt, theirs>>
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
Excused(a, k) == LET row == rows[L(a)][1]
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
                 /\ \E n \in Names : /\ InDir(a, n, files[a][k].dir) = {}
                                     /\ Change(a, k, [files[a][k] EXCEPT !.name = n, !.userNamed = TRUE])
\* step: The user moves the note out of the folder of Squirrel
MovesOut(a, k) == /\ files[a][k].live = "in"
                  /\ Change(a, k, [files[a][k] EXCEPT !.live = "out", !.took = files[a][k].part[1], !.touched = TRUE,
                                                      !.excused = Excused(a, k)])
\* step: The user moves the note back
MovesBack(a, k) == /\ files[a][k].live = "out" /\ InDir(a, files[a][k].name, files[a][k].dir) = {}
                   /\ Change(a, k, [files[a][k] EXCEPT !.live = "in", !.excused = TRUE])

Graph == used.graph < MaxGraph /\ used' = [used EXCEPT !.graph = @ + 1]
         /\ UNCHANGED <<conn, since, files, rows, run, lock, late, wrong, fmt, theirs>>
\* step: The link changes
LinkChanges == Graph /\ node.there /\ node' = [node EXCEPT !.content = @ + 1]
\* step: A linked note gets a new name, so the part above the line changes and the content does not
LinkedRename == Graph /\ node.there /\ node' = [node EXCEPT !.ext = @ + 1]
\* step: Squirrel finds that the link is a book or a tool, so its note wants the title as its name
Retitles == Graph /\ node.there /\ ~node.titled /\ node' = [node EXCEPT !.titled = TRUE]
\* step: The link is deleted
LinkDeleted == Graph /\ node.there /\ node' = [node EXCEPT !.there = FALSE]
\* step: The node comes back, with the same content or a new one
NodeReturns == /\ Graph /\ ~node.there
               /\ \E c \in {node.content, node.content + 1} : node' = [node EXCEPT !.there = TRUE, !.content = c]

\* step: A release with a new format version starts
NewFormat == /\ fmt <= MaxFormat /\ lock = {} /\ fmt' = fmt + 1
             /\ UNCHANGED <<conn, since, node, files, rows, run, lock, used, late, wrong, theirs>>

\* rule: "Each row of a list of `from` moves to the list of `into` of the same account, with the same node.", "Nodes that
\* are one after the merge keep one row: that of `into`. The row of `from` then keeps the id that no node has any more,
\* so its file is a note whose node is gone", "A row whose name `into` has already for another note of that account keeps
\* its file: it takes the next free number in the list and stores the name of the file as it is.", "Each moved row gets
\* format version 0" and "When notes moved and `into` keeps its own connection, the time of its sign-in becomes the time
\* of the merge, so a run of `into` that read the old list stops before its next note."
MergeTime == 9
\* step: The other user is merged into this one
Merges ==
    /\ theirs.row
    /\ LET l == "a"
           own == rows[l][1]
           next == [theirs EXCEPT !.looked = FALSE, !.format = IF Fault = "mergeKeepsFormat" THEN @ ELSE 0]
           free == CHOOSE n \in Names : n \notin {own.name, next.name}
           numbered == IF own.name = next.name /\ Fault # "noNumber"
                       THEN [next EXCEPT !.name = free, !.fileName = next.name]
                       ELSE next
           moved == IF Fault = "dropsRows" THEN rows[l]
                    ELSE IF own.row /\ Fault # "theirsWins" THEN [rows[l] EXCEPT ![2] = numbered]
                    ELSE [rows[l] EXCEPT ![1] = next]
           named == {rows[l][1].id, theirs.id} \ {NoId}
       IN /\ rows' = [rows EXCEPT ![l] = moved]
          /\ files' = [files EXCEPT ![l][theirs.id[2]].other = own.row]
          /\ wrong' = wrong \cup (IF named \subseteq {moved[n].id : n \in Notes} THEN {} ELSE {"forgotNote"})
          /\ run' = [r \in Runs |-> IF run[r].pc = "note" /\ run[r].n = 1 /\ ~own.row /\ run[r].acc = l
                                     THEN [run[r] EXCEPT !.stale = TRUE] ELSE run[r]]
    /\ since' = IF Fault = "mergeKeepsSignIn" THEN since ELSE MergeTime
    /\ node' = IF rows["a"][1].row THEN node ELSE [node EXCEPT !.ids = 1]
    /\ theirs' = NoRow
    /\ UNCHANGED <<conn, lock, used, late, fmt>>

Connection == used.conn < MaxConn /\ used' = [used EXCEPT !.conn = @ + 1]
              /\ UNCHANGED <<node, files, rows, run, lock, wrong, fmt, theirs>>
\* rule: "`DELETE /api/settings/onedrive` and a new sign-in" (vault contract, "Accounts")
\* step: The user disconnects
Disconnects == Connection /\ conn # Off /\ conn' = Off /\ UNCHANGED <<since, late>>
\* step: The user signs in to an account, the same one or another one
SignsIn(a) == Connection /\ conn # a /\ conn' = a /\ since' = used'.conn /\ late' = [late EXCEPT ![a] = 0]

Work(r) == ReadNames(r) \/ Note(r) \/ Read(r) \/ Arrives(r) \/ Refused(r) \/ Ask(r) \/ Next_(r) \/ Finish(r)
Events == \/ \E a \in Accounts, k \in Slots :
                 \/ UserWrites(a, k) \/ RemovesLine(a, k) \/ PutsLineBack(a, k) \/ Deletes(a, k)
                 \/ Renames(a, k) \/ MovesOut(a, k) \/ MovesBack(a, k)
          \/ LinkChanges \/ LinkedRename \/ Retitles \/ LinkDeleted \/ NodeReturns
          \/ Disconnects \/ \E a \in Accounts : SignsIn(a)
          \/ NewFormat \/ Merges
Next == \/ \E r \in Runs : StartRun(r) \/ Work(r) \/ AnswerLost(r) \/ StopsTaken(r) \/ Stops(r)
        \/ Events
Spec == Init /\ [][Next]_vars /\ \A r \in Runs : WF_vars(StartRun(r)) /\ WF_vars(Work(r))

\* rule: "A write keeps everything from the start of the line to the end of the file, byte for byte" and "When the
\* node is gone, the note has the line and the user did not write in it, Squirrel deletes the note"
NoWordIsLost == \A a \in Accounts, k \in Slots :
                    files[a][k].live = "deleted" \/ files[a][k].mine = files[a][k].wrote
\* rule: "No note is made twice." In each account; a file that the user deleted or moved out is the user's from then on.
OneFilePerNode == \A a \in Accounts :
                      Cardinality({k \in InSquirrel(a) : files[a][k].took = 0}) <= 1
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
    (conn # Off /\ lock = {}) =>
        \A n \in Notes :
            LET row == rows[L(conn)][n]
            IN (row.row /\ ~Due(row, There(n))) =>
                   /\ row.fileName = 0 \/ row.notThere
                   /\ There(n) =>
                        /\ row.id # NoId /\ row.id[1] = conn
                        /\ \/ files[conn][row.id[2]].touched
                           \/ /\ files[conn][row.id[2]].live # "removed"
                              /\ PartEq(files[conn][row.id[2]].part, Hash)
\* rule: "Each row of a list of `from` moves to the list of `into`": no file of a list is left without a row.
NoNoteForgotten == "forgotNote" \notin wrong
\* rule: "(user, account, node) is unique, and so is (user, account, name)"
NamesAreOne == \A l \in Lists : rows[l][1].row /\ rows[l][2].row => rows[l][1].name # rows[l][2].name
\* rule: "A note that the user renames, or moves inside the folder of Squirrel, is found by its id in OneDrive. Its new
\* name is stored as it is." (vault contract, "Names of notes")
UsersNameStays == "renamedUsersName" \notin wrong
\* rule: "A file that still has the stored file name of a rename that waits keeps the name of the list"
OnlyUsersNameIsTaken == "tookOwnName" \notin wrong
\* The model has room for each file.
Room == \A a \in Accounts : \E k \in Slots : files[a][k].live = "none"

\* rule: "A run with no due note makes no request to Microsoft." When nothing changes any more, every note is up to
\* date and no run has work.
EndsQuiet == <>[](lock = {} /\ (conn # Off => \A n \in Notes : /\ ~Due(rows[L(conn)][n], There(n))
                                                        /\ ~Settleable(rows[L(conn)][n], There(n))))
====
