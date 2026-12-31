---- MODULE VaultWrite ----
\* About docs/vault-contract.md, "The line": "Each write of an existing note".
\* The file in OneDrive: etag, the part of Squirrel (part) and the text of the user below the line (mine).
\* words = what the user wrote last. known = the etag that Squirrel stored after its last write.
\* Left out: more than one note or run, a delete, a rename, the removal of the line and a disconnect. VaultSync.tla has them.
\* ReadAlways = FALSE and IfMatch = FALSE are the planted faults: a write without the read, and a write that OneDrive takes
\* with an old ETag.
\* A comment "step:" above an action gives the words that formal/check.sh prints for it.
EXTENDS Naturals
CONSTANTS ReadAlways, IfMatch, MaxGraph, MaxText
VARIABLES etag, part, mine, words, graph, known, pc, rEtag, rMine
vars == <<etag, part, mine, words, graph, known, pc, rEtag, rMine>>

Init == /\ etag = 1 /\ part = 0 /\ mine = 0 /\ words = 0 /\ graph = 0 /\ known = 1 /\ pc = "idle" /\ rEtag = 0 /\ rMine = 0

\* step: The user writes in the note
UserWrites == /\ words < MaxText /\ words' = words + 1 /\ mine' = words + 1 /\ etag' = etag + 1 /\ UNCHANGED <<part, graph, known, pc, rEtag, rMine>>
\* step: The graph changes, so the part of Squirrel is old
GraphChanges == /\ graph < MaxGraph /\ graph' = graph + 1 /\ UNCHANGED <<etag, part, mine, words, known, pc, rEtag, rMine>>
\* step: Squirrel starts a write of the note
StartWrite == /\ ReadAlways /\ pc = "idle" /\ part # graph /\ pc' = "read"
              /\ UNCHANGED <<etag, part, mine, words, graph, known, rEtag, rMine>>
\* step: Squirrel starts a write with the stored ETag and does not read the file, so it does not know the text of the user
StartWithoutRead == /\ ~ReadAlways /\ pc = "idle" /\ part # graph /\ pc' = "write" /\ rEtag' = known /\ rMine' = 0
                    /\ UNCHANGED <<etag, part, mine, words, graph, known>>
Start == StartWrite \/ StartWithoutRead
\* step: Squirrel reads the file and its ETag
Read == /\ pc = "read" /\ rEtag' = etag /\ rMine' = mine /\ pc' = "write" /\ UNCHANGED <<etag, part, mine, words, graph, known>>
\* step: OneDrive takes the write (its answer can be lost)
WriteTaken == /\ pc = "write" /\ (rEtag = etag \/ ~IfMatch)
              /\ part' = graph /\ mine' = rMine /\ etag' = etag + 1 /\ pc' = "idle"
              /\ (known' = etag + 1 \/ known' = known)
              /\ UNCHANGED <<words, graph, rEtag, rMine>>
\* step: OneDrive refuses the write, because the file changed
WriteRefused == /\ pc = "write" /\ rEtag # etag /\ pc' = "read"
                /\ UNCHANGED <<etag, part, mine, words, graph, known, rEtag, rMine>>
Write == WriteTaken \/ WriteRefused
\* step: Squirrel stops in the middle of a write
Stops == /\ pc # "idle" /\ pc' = "idle" /\ UNCHANGED <<etag, part, mine, words, graph, known, rEtag, rMine>>

Next == UserWrites \/ GraphChanges \/ StartWrite \/ StartWithoutRead \/ Read \/ WriteTaken \/ WriteRefused \/ Stops
Spec == Init /\ [][Next]_vars /\ WF_vars(Start) /\ WF_vars(Read) /\ WF_vars(Write)

NoWordIsLost == mine = words
====
