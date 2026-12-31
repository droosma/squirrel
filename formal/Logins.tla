---- MODULE Logins ----
\* About docs/capture-contract.md, "Users and access" and "Logins of a user" (v29), and docs/pipeline-contract.md,
\* "Delete a user" and "Merge two users".
\* Two persons, each with one browser: p1 holds the accounts a and b, p2 holds the account c. A user has the key of an
\* account. At the start a and c are users, the admins are StartAdmins, and b is the second account of p1.
\* A setting can name DeleteAccounts: there b is not an account, and d is the second account of p2. So a user who can be
\* deleted adds a login. With the accounts a, b and c only the instance owner can, and it cannot be deleted.
\* db = the database. seen = the copy that the web host checks access with. data = the persons who wrote what a user has.
\* gone = the logins that a user removed. It is only for the rules and no action reads it.
\* The instance owner ("The instance owner") is the key of the account a, and it can move to another user with that login.
\* It has the rules of an ordinary user for access, role and block. It differs in this: it sees the items with no owner,
\* it cannot be deleted while such items exist, only its user can add its removed login again, and a merge writes no
\* setting. Items with no owner exist in each check, and they are of p1: without them the instance owner is an ordinary
\* user. "Owner backfill" is not an event.
\* POST /api/users (an admin adds a GitHub user) is not an event either.
\* Left out by the bounds of the settings: a case that needs more than 4 started changes. Each planted fault breaks its
\* rule with 4, some only with TwoAdmins and some only with one admin. With 3, delete-during-merge,
\* owner-check-before-turn, merge-without-status-check and request-for-a-login do not break.
\* Fault is "none", or one planted fault. A check covers each order of the steps with at most MaxChanges started changes (Change).
\* A comment "step:" above an action gives the words that formal/check.sh prints for it.
EXTENDS Naturals
CONSTANTS Fault, MaxChanges
VARIABLES db, seen, data, gone, sess, req, asking, rm, ticket, adding, offer, mop, dop, n
vars == <<db, seen, data, gone, sess, req, asking, rm, ticket, adding, offer, mop, dop, n>>

Acc == {"a", "b", "c"}
DeleteAccounts == {"a", "c", "d"}
Person == {"p1", "p2"}
Holder == [x \in Acc |-> IF x \in {"c", "d"} THEN "p2" ELSE "p1"]
Prov == [x \in Acc |-> IF x \in {"a", "d"} THEN "github" ELSE "aad"]
None == [k |-> "none"]
NoRow == [u |-> "-", rem |-> FALSE, ended |-> FALSE]
\* The admins at the start. A setting can name TwoAdmins: it reaches a case with one change less.
StartAdmins == {"a"}
TwoAdmins == {"a", "c"}

\* The lookup of a login ("Sign-in"), as LoginRules does it.
Shadowed(S, x) == S.row[x] # NoRow /\ S.row[x].u # x /\ S.st[x] # "none"
OtherWay(S, x) == LET u == S.row[x].u IN
    \/ \E y \in Acc \ {x} : S.row[y].u = u /\ ~S.row[y].rem /\ ~Shadowed(S, y)
    \/ S.row[u].u # u
Ignored(S, x) == Shadowed(S, x) /\ (S.row[x].rem \/ OtherWay(S, x))
Find(S, x) == IF S.row[x] # NoRow /\ ~Ignored(S, x) THEN S.row[x]
              ELSE IF S.st[x] # "none" THEN [u |-> x, rem |-> FALSE, ended |-> S.row[x].ended]
              ELSE NoRow
Live(S, u) == {x \in Acc : Find(S, x).u = u /\ ~Find(S, x).rem}

Removed(S, s) == LET l == Find(S, s.login)
                 IN l # NoRow /\ ((Fault # "only-old-sessions-end" /\ l.rem) \/ (l.ended /\ s.old))
UserOf(S, s) == IF ~Removed(S, s) /\ Find(S, s.login) # NoRow THEN Find(S, s.login).u ELSE s.login
Access(S, s) == s # None /\ ~Removed(S, s) /\ S.st[UserOf(S, s)] = "active"
IsAdmin(S, s) == Access(S, s) /\ S.adm[UserOf(S, s)]
LastAdmin(S, u) == S.st[u] = "active" /\ S.adm[u] /\ \A v \in Acc \ {u} : ~(S.st[v] = "active" /\ S.adm[v])

\* The setting of the instance owner names the login a, stored or not.
Inst(S) == IF S.row["a"] # NoRow THEN S.row["a"].u ELSE "a"
Held(S, x, u) == x = "a" /\ S.row[x] # NoRow /\ S.row[x].rem /\ S.row[x].u # x /\ S.row[x].u # u
IsOwner(S, u) == Inst(S) = u

\* A merge or a delete refuses new requests of its user ("POST /api/logins/merge", "DELETE /api/users"). They run one at a
\* time: Deleting is a delete that has its turn.
Deleting == dop # None /\ dop.pc \in {"wait", "row", "reload"}
Closed(u) == \/ mop # None /\ mop.from = u
             \/ Fault # "delete-without-wait" /\ Deleting /\ dop.u = u
Drained(u) == (\A p \in Person : IF req[p] = None THEN TRUE ELSE req[p].u # u) /\ (\A r \in rm : r.u # u)
\* The user of the request of this browser, when the host lets it in.
Lets(p) == Access(seen, sess[p]) /\ ~Closed(UserOf(seen, sess[p]))
Me(p) == UserOf(seen, sess[p])

DeleteUser(S, u) == [S EXCEPT !.st[u] = "none", !.adm[u] = FALSE, !.row = [x \in Acc |-> IF S.row[x].u = u THEN NoRow ELSE S.row[x]]]

Init == /\ db = [st |-> [x \in Acc |-> IF x \in {"b", "d"} THEN "none" ELSE "active"],
                 adm |-> [x \in Acc |-> x \in StartAdmins],
                 row |-> [x \in Acc |-> NoRow]]
        /\ seen = db
        /\ data = [x \in Acc |-> IF x = "a" THEN {"p1"} ELSE IF x = "c" THEN {"p2"} ELSE {}]
        /\ gone = {}
        /\ sess = [p \in Person |-> None]
        /\ req = [p \in Person |-> None]
        /\ n = 0 /\ asking = {} /\ rm = {} /\ ticket = None /\ adding = None /\ offer = None /\ mop = None /\ dop = None

\* A change that a user or an admin starts. A check has at most MaxChanges of them.
Change == n < MaxChanges /\ n' = n + 1

\* step: The web host reads the users and their logins
Reload == seen # db /\ seen' = db /\ UNCHANGED <<db, data, gone, sess, req, asking, rm, ticket, adding, offer, mop, dop, n>>

\* step: A browser signs in with an account of its person
SignIn == \E x \in Acc : LET p == Holder[x] IN
    /\ IF sess[p] = None THEN TRUE ELSE sess[p].login # x \/ sess[p].old
    /\ sess' = [sess EXCEPT ![p] = [login |-> x, old |-> FALSE]]
    /\ UNCHANGED <<db, seen, data, gone, req, asking, rm, ticket, adding, offer, mop, dop, n>>

\* step: A browser starts a request, and the host lets it in
Enter == \E p \in Person :
    /\ req[p] = None /\ Lets(p)
    /\ req' = [req EXCEPT ![p] = [u |-> Me(p), admin |-> IsAdmin(seen, sess[p])]]
    /\ UNCHANGED <<db, seen, data, gone, sess, asking, rm, ticket, adding, offer, mop, dop, n>>

\* step: A request saves a link for its user
Save == \E p \in Person :
    /\ req[p] # None
    /\ data' = [data EXCEPT ![req[p].u] = @ \cup {p}]
    /\ req' = [req EXCEPT ![p] = None]
    /\ UNCHANGED <<db, seen, gone, sess, asking, rm, ticket, adding, offer, mop, dop, n>>

Patched(S, v) ==
    {[S EXCEPT !.st[v] = "active"] : i \in IF S.st[v] \in {"requested", "blocked", "declined"} THEN {1} ELSE {}}
    \cup {[S EXCEPT !.st[v] = "blocked"] : i \in IF S.st[v] = "active" /\ ~LastAdmin(S, v) THEN {1} ELSE {}}
    \cup {[S EXCEPT !.st[v] = "declined"] : i \in IF S.st[v] \in {"requested", "blocked", "active"} /\ ~LastAdmin(S, v) THEN {1} ELSE {}}
    \cup {[S EXCEPT !.adm[v] = ~S.adm[v]] : i \in IF S.st[v] = "active" /\ ~LastAdmin(S, v) THEN {1} ELSE {}}
\* step: A request of an admin accepts, declines, blocks, unblocks or changes the role of a user
Patch == \E p \in Person, v \in Acc :
    /\ req[p] # None /\ req[p].admin
    /\ db' \in Patched(db, v)
    /\ req' = [req EXCEPT ![p] = None]
    /\ Change
    /\ UNCHANGED <<seen, data, gone, sess, asking, rm, ticket, adding, offer, mop, dop>>

\* step: A stranger asks for access, and the host checks the request
Ask == \E p \in Person :
    /\ p \notin asking /\ sess[p] # None /\ ~Access(seen, sess[p]) /\ ~Removed(seen, sess[p])
    /\ db.st[sess[p].login] = "none"
    /\ asking' = asking \cup {p}
    /\ Change
    /\ UNCHANGED <<db, seen, data, gone, sess, req, rm, ticket, adding, offer, mop, dop>>

\* step: The request for access is stored
Asked == \E p \in asking :
    /\ sess[p] # None
    /\ LET x == sess[p].login
       IN db' = IF db.st[x] = "none" /\ (Fault = "request-for-a-login" \/ db.row[x].u \in {"-", x})
                 THEN [db EXCEPT !.st[x] = "requested"] ELSE db
    /\ asking' = asking \ {p}
    /\ UNCHANGED <<seen, data, gone, sess, req, rm, ticket, adding, offer, mop, dop, n>>

\* Removing a login. The check and the write are one step.
Removable(S, u, x) == /\ x \in Live(S, u) /\ S.row[x].u \in {"-", u}
                      /\ \E y \in Live(S, u) : Prov[y] # Prov[x]
Remove(u, x) ==
    /\ db' = [db EXCEPT !.row[x] = [u |-> u, rem |-> TRUE, ended |-> TRUE]]
    /\ sess' = [p \in Person |-> IF sess[p] # None /\ sess[p].login = x THEN [sess[p] EXCEPT !.old = TRUE] ELSE sess[p]]
    /\ gone' = gone \cup {<<x, u>>}

\* step: A user removes a login
RemoveLogin == \E p \in Person, x \in Acc :
    /\ Fault # "last-login-in-two-steps"
    /\ Lets(p) /\ Removable(db, Me(p), x)
    /\ Remove(Me(p), x)
    /\ Change
    /\ UNCHANGED <<seen, data, req, asking, rm, ticket, adding, offer, mop, dop>>

\* step: A request to remove a login checks that another login stays
RemoveCheck == \E p \in Person, x \in Acc :
    /\ Fault = "last-login-in-two-steps"
    /\ Lets(p) /\ Removable(db, Me(p), x)
    /\ rm' = rm \cup {[u |-> Me(p), x |-> x]}
    /\ Change
    /\ UNCHANGED <<db, seen, data, gone, sess, req, asking, ticket, adding, offer, mop, dop>>

\* step: That request removes the login in a second step
RemoveWrite == \E r \in rm :
    /\ Remove(r.u, r.x)
    /\ rm' = rm \ {r}
    /\ UNCHANGED <<seen, data, req, asking, ticket, adding, offer, mop, dop, n>>

\* step: A user starts to add a login and gets a ticket
Ticket == \E p \in Person, x \in Acc :
    /\ Lets(p) /\ \A y \in Live(db, Me(p)) : Prov[y] # Prov[x]
    /\ ticket' = [k |-> "ticket", p |-> p, s |-> sess[p], u |-> Me(p), prov |-> Prov[x]]
    /\ offer' = IF offer # None /\ offer.into = Me(p) THEN None ELSE offer
    /\ Change
    /\ UNCHANGED <<db, seen, data, gone, sess, req, asking, rm, adding, mop, dop>>

\* step: A browser comes back from the provider with a ticket and an account of its person
Return == \E x \in Acc : LET q == Holder[x] IN
    /\ adding = None /\ ticket # None /\ ticket.prov = Prov[x] /\ Access(seen, sess[q])
    /\ Fault = "ticket-not-bound" \/ (q = ticket.p /\ sess[q] = ticket.s /\ Me(q) = ticket.u)
    /\ adding' = [k |-> "add", pc |-> "look", p |-> ticket.p, s |-> ticket.s, u |-> ticket.u, x |-> x]
    /\ ticket' = None
    /\ UNCHANGED <<db, seen, data, gone, sess, req, asking, rm, offer, mop, dop, n>>

MakeOffer(other) == offer' = [k |-> "offer", p |-> adding.p, s |-> adding.s, into |-> adding.u, x |-> adding.x, from |-> other]
\* step: The host looks up whose account that is
Look == LET x == adding.x
            u == adding.u
            f == Find(db, x)
            has == \E y \in Live(db, u) : Prov[y] = Prov[x]
            other == f # NoRow /\ f.u # u
        IN
    /\ adding # None /\ adding.pc = "look"
    /\ IF f.u = u /\ ~f.rem THEN adding' = None /\ UNCHANGED offer
       ELSE IF other /\ (has \/ (f.rem /\ (f.u = x \/ Held(db, x, u))) \/ (~f.rem /\ db.st[f.u] \in {"blocked", "declined"})) THEN adding' = None /\ UNCHANGED offer
       ELSE IF other /\ ~f.rem /\ db.st[f.u] # "requested" THEN MakeOffer(f.u) /\ adding' = None
       ELSE IF other /\ ~f.rem /\ data[f.u] # {} THEN MakeOffer(f.u) /\ adding' = None
       ELSE adding' = [adding EXCEPT !.pc = IF other /\ ~f.rem THEN "drop" ELSE "write"] /\ UNCHANGED offer
    /\ UNCHANGED <<db, seen, data, gone, sess, req, asking, rm, ticket, mop, dop, n>>

\* step: The host deletes the access request of that account
Drop == LET v == Find(db, adding.x).u
            goes == v # "-" /\ ~LastAdmin(db, v) /\ (Fault = "drop-an-accepted-user" \/ db.st[v] = "requested")
        IN
    /\ adding # None /\ adding.pc = "drop"
    /\ db' = IF goes THEN DeleteUser(db, v) ELSE db
    /\ adding' = [adding EXCEPT !.pc = IF goes THEN "write" ELSE "look"]
    /\ UNCHANGED <<seen, data, gone, sess, req, asking, rm, ticket, offer, mop, dop, n>>

\* step: The host stores the account as a login of the user
Write == LET x == adding.x
             u == adding.u
             f == Find(db, x)
             refused == \/ Fault # "add-for-a-gone-user" /\ db.st[u] = "none"
                        \/ f # NoRow /\ f.u # u /\ (~f.rem \/ f.u = x \/ Held(db, x, u))
                        \/ \E y \in Live(db, u) \ {x} : Prov[y] = Prov[x]
             other == {y \in Acc \ {x} : db.row[y].u = u /\ Prov[y] = Prov[x]}
         IN
    /\ adding # None /\ adding.pc = "write"
    /\ IF refused THEN UNCHANGED <<db, gone, n>>
       ELSE /\ db' = [db EXCEPT !.row = [y \in Acc |->
                        IF y = x THEN [u |-> u, rem |-> FALSE, ended |-> db.row[x].ended]
                        ELSE IF y \in other THEN [db.row[y] EXCEPT !.rem = TRUE] ELSE db.row[y]]]
            /\ gone' = (gone \ {<<x, u>>}) \cup {<<y, u>> : y \in other}
    /\ adding' = None
    /\ UNCHANGED <<seen, data, sess, req, asking, rm, ticket, offer, mop, dop, n>>

\* The merge of two users.
Offered(s, o) == LET f == Find(db, o.x) IN s = o.s /\ f.u = o.from /\ ~f.rem /\ db.st[o.from] \in {"active", "requested"}

\* step: A user starts a merge, and the host refuses new requests of the other user
MergeStart == \E p \in Person :
    /\ offer # None /\ offer.p = p /\ mop = None /\ (Fault = "delete-during-merge" \/ ~Deleting)
    /\ Access(seen, sess[p]) /\ Me(p) = offer.into /\ Offered(sess[p], offer)
    /\ mop' = [k |-> "merge", pc |-> "wait", s |-> sess[p], into |-> offer.into, x |-> offer.x, from |-> offer.from]
    /\ offer' = None
    /\ UNCHANGED <<db, seen, data, gone, sess, req, asking, rm, ticket, adding, dop, n>>

\* step: The requests of the other user end, and the host checks the offer again
MergeCheck ==
    /\ mop # None /\ mop.pc = "wait" /\ Drained(mop.from)
    /\ LET f == Find(db, mop.x)
           good == f.u = mop.from /\ ~f.rem /\ db.st[mop.from] \in {"active", "requested"}
       IN mop' = IF good THEN [mop EXCEPT !.pc = IF Fault = "access-read-early" THEN "read" ELSE "move"] ELSE None
    /\ UNCHANGED <<db, seen, data, gone, sess, req, asking, rm, ticket, adding, offer, dop, n>>

Merged(S, from, into) ==
    LET base == [x \in Acc |-> IF x \in {from, into} /\ S.row[x] = NoRow /\ S.st[x] # "none"
                                THEN [u |-> x, rem |-> FALSE, ended |-> FALSE] ELSE S.row[x]]
        moving == {x \in Acc : base[x] # NoRow /\ (base[x].u = from \/ x = from)}
        taken == {Prov[y] : y \in {y \in Acc \ {from} : base[y].u = into /\ ~base[y].rem}}
                 \cup {Prov[y] : y \in moving \cap {from}}
        lost == {x \in moving : (x = from /\ \E y \in Acc \ {from} : base[y].u = into /\ ~base[y].rem /\ Prov[y] = Prov[x])
                                \/ (x # from /\ ~base[x].rem /\ Prov[x] \in taken)}
    IN [S EXCEPT !.st[from] = "none", !.adm[from] = FALSE, !.adm[into] = @ \/ (Fault # "merge-drops-role" /\ S.adm[from]),
          !.row = [x \in Acc |-> IF x \notin moving THEN base[x]
                                  ELSE IF x \in lost THEN [u |-> into, rem |-> TRUE, ended |-> TRUE]
                                  ELSE [u |-> into, rem |-> IF x = from THEN FALSE ELSE base[x].rem, ended |-> base[x].ended]]]

\* The check of "Merge two users": it is one step with the move.
Mergeable == \/ Fault = "merge-without-status-check"
             \/ db.st[mop.into] = "active" /\ db.st[mop.from] \in {"active", "requested"}

\* step: The host finds that one of the two users has no access now, and does not merge
MergeRefused == /\ mop # None /\ mop.pc = "move" /\ ~Mergeable /\ mop' = None
                /\ UNCHANGED <<db, seen, data, gone, sess, req, asking, rm, ticket, adding, offer, dop, n>>

\* step: The host moves everything of the other user in one transaction
MergeMove == LET from == mop.from
                 into == mop.into
                 after == Merged(db, from, into)
             IN
    /\ mop # None /\ mop.pc = "move" /\ Mergeable
    /\ db' = after
    /\ data' = [data EXCEPT ![into] = @ \cup data[from], ![from] = {}]
    /\ sess' = [p \in Person |-> IF sess[p] # None /\ after.row[sess[p].login].rem /\ ~db.row[sess[p].login].rem
                                  THEN [sess[p] EXCEPT !.old = TRUE] ELSE sess[p]]
    /\ gone' = {g \in gone : g[2] # from /\ g # <<from, into>>} \cup {<<x, into>> : x \in {y \in Acc : after.row[y].u = into /\ after.row[y].rem}}
    /\ mop' = IF Fault = "access-read-early" THEN None ELSE [mop EXCEPT !.pc = "reload"]
    /\ UNCHANGED <<seen, req, asking, rm, ticket, adding, offer, dop, n>>

\* step: The host reads the users before the merge has moved them
MergeReadEarly == /\ mop # None /\ mop.pc = "read" /\ seen' = db /\ mop' = [mop EXCEPT !.pc = "move"]
                  /\ UNCHANGED <<db, data, gone, sess, req, asking, rm, ticket, adding, offer, dop, n>>

\* step: The host reads the users and lets the requests in again
MergeEnd == /\ mop # None /\ mop.pc = "reload" /\ seen' = db /\ mop' = None
            /\ UNCHANGED <<db, data, gone, sess, req, asking, rm, ticket, adding, offer, dop, n>>

\* The delete of a user.
\* step: An admin deletes a user, and the host first blocks that user
DeleteBlock == \E p \in Person, v \in Acc :
    /\ dop = None
    /\ Lets(p) /\ IsAdmin(seen, sess[p]) /\ db.st[v] # "none" /\ ~LastAdmin(db, v) /\ ~IsOwner(seen, v)
    /\ db' = [db EXCEPT !.st[v] = "blocked"]
    /\ dop' = [k |-> "delete", pc |-> "read", u |-> v]
    /\ Change
    /\ UNCHANGED <<seen, data, gone, sess, req, asking, rm, ticket, adding, offer, mop>>

\* step: The host reads the users, so the blocked user gets no new request
DeleteRead == /\ dop # None /\ dop.pc = "read" /\ seen' = db /\ dop' = [dop EXCEPT !.pc = "all"]
              /\ UNCHANGED <<db, data, gone, sess, req, asking, rm, ticket, adding, offer, mop, n>>

\* step: The delete waits for its turn, and the host refuses new requests of the user
DeleteTurn == /\ dop # None /\ dop.pc = "all" /\ (Fault = "delete-during-merge" \/ mop = None)
              /\ dop' = [dop EXCEPT !.pc = "wait"]
              /\ UNCHANGED <<db, seen, data, gone, sess, req, asking, rm, ticket, adding, offer, mop, n>>

\* step: The host finds that the user is now the instance owner, and does not delete
DeleteRefused == /\ dop # None /\ dop.pc = "wait" /\ Fault # "owner-check-before-turn" /\ IsOwner(seen, dop.u)
                 /\ dop' = None
                 /\ UNCHANGED <<db, seen, data, gone, sess, req, asking, rm, ticket, adding, offer, mop, n>>

\* step: The host deletes everything of the user
DeleteAll == /\ dop # None /\ dop.pc = "wait"
             /\ Fault = "delete-without-wait" \/ Drained(dop.u)
             /\ Fault = "owner-check-before-turn" \/ ~IsOwner(seen, dop.u)
             /\ data' = [data EXCEPT ![dop.u] = {}]
             /\ dop' = [dop EXCEPT !.pc = "row"]
             /\ UNCHANGED <<db, seen, gone, sess, req, asking, rm, ticket, adding, offer, mop, n>>

\* step: The host deletes the user and the logins
DeleteRow == /\ dop # None /\ dop.pc = "row"
             /\ IF LastAdmin(db, dop.u) THEN UNCHANGED <<db, gone, n>>
                ELSE db' = DeleteUser(db, dop.u) /\ gone' = {g \in gone : g[2] # dop.u}
             /\ dop' = [dop EXCEPT !.pc = "reload"]
             /\ UNCHANGED <<seen, data, sess, req, asking, rm, ticket, adding, offer, mop, n>>

\* step: The host reads the users and ends the delete
DeleteEnd == /\ dop # None /\ dop.pc = "reload" /\ seen' = db /\ dop' = None
             /\ UNCHANGED <<db, data, gone, sess, req, asking, rm, ticket, adding, offer, mop, n>>

Next == \/ Reload \/ SignIn \/ Enter \/ Save \/ Patch \/ Ask \/ Asked
        \/ RemoveLogin \/ RemoveCheck \/ RemoveWrite
        \/ Ticket \/ Return \/ Look \/ Drop \/ Write
        \/ MergeStart \/ MergeCheck \/ MergeReadEarly \/ MergeRefused \/ MergeMove \/ MergeEnd
        \/ DeleteBlock \/ DeleteRead \/ DeleteTurn \/ DeleteRefused \/ DeleteAll \/ DeleteRow \/ DeleteEnd
Spec == Init /\ [][Next]_vars

\* A session shows only the data of the user that the login points to, and that is data of its own person.
OwnDataOnly == \A p \in Person : Access(seen, sess[p]) =>
    data[Me(p)] \cup (IF IsOwner(seen, Me(p)) THEN {"p1"} ELSE {}) \subseteq {p}
\* A removed login has no access, from the next read of the users.
RemovedHasNoAccess == seen = db => \A p \in Person : Access(seen, sess[p]) => <<sess[p].login, Me(p)>> \notin gone
\* A user keeps a login.
UserKeepsALogin == \A u \in Acc : db.st[u] \in {"active", "blocked", "declined"} => Live(db, u) # {}
\* There is an admin.
ThereIsAnAdmin == \E u \in Acc : db.st[u] = "active" /\ db.adm[u]
\* Nothing belongs to a user that is gone.
NothingWithoutUser ==
    /\ db.st[Inst(db)] # "none"
    /\ \A x \in Acc : /\ data[x] # {} => db.st[x] # "none"
                      /\ db.row[x] # NoRow => db.st[db.row[x].u] # "none"
====
