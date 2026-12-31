# Cases that a contract text must answer

This list is for each new or changed text in `docs/pipeline-contract.md`, `docs/capture-contract.md` and `docs/vault-contract.md`. Answer each case before the review.

The description of the change has the list. For each case, give the place in the text that answers it, or "does not apply" with a reason of a few words. A worker puts the list in the proof file.

| # | Case | Question | Real example |
|---|---|---|---|
| 1 | Failure half way | A step fails half way, or its answer is lost. What is stored, what does the user see, and who tries again? | #1023: the hash of a note was stored before the upload, so a failed upload was never tried again. |
| 2 | End of each state | What ends each state? What starts the work again after a failure, a limit, a poisoned job or a roll-back? No state may wait for ever. | #1023: a write that Squirrel did not finish queued a job every 5 minutes without end. |
| 3 | Twice or at once | The same thing runs twice, or two things run at once. What happens on a delete, a disconnect or a merge during a run? | #1023: the text did not say if a run goes on after the user disconnects. |
| 4 | Data from before | What happens to data that the previous release made, or that has only the old kind of result? | #1098: an older post had only a `repos` result, so a failed rerun lost its confirmed addresses. |
| 5 | Changes by the user | The user renames, moves, deletes or writes in it, has a thing with the same name, or comes back to the first account. What happens? | #1023: a sign-in to another account and back wrote the whole vault a second time. |
| 6 | Two rules | Two rules are about one case. Which one wins? Search all contracts and the decision for the words of each changed rule. | #1098: the rule for a `named` kind was against its decision D1072. |
| 7 | Limits of others | Which names, sizes, numbers of requests and characters does another program or service refuse or read in a different way? | #1023: Obsidian reads a link that ends in `.md` as a file name. |
| 8 | Each value | Who gives each value, and who reads it? Does the reader get all that it needs, also after an error? | #1098: a candidate of a finder had no `details`, so a thing could get the details of another book. |
| 9 | Values that are not sure | Can a guess or an old value be stored for good? What corrects it? | #1098: the item of a guess kept the text of a book that could be the wrong one. |
| 10 | What still points to it | A thing is merged, removed or replaced. What still points to it (a setting, a login, an id, an address), and where does that go? | #1041: after a merge, the setting for the instance owner could name another user. |

## Where the list comes from

These are the findings of medium severity or higher on the changes #1023 (contract of the vault) and #1098 (contract of the things), with their case.

| Change | Finding | Case |
|---|---|---|
| #1023 | The hash is stored before the upload | 1 |
| #1023 | No step finds a note that the user renamed | 5 |
| #1023 | A pending write is never cleared | 2 |
| #1023 | A write can delete the text of the user | 5 |
| #1023 | The check for a file of the user covers one folder only | 5 |
| #1023 | A second account and back writes each note again | 5 |
| #1023 | A name that ends in `.md` gives a link to the wrong note | 7 |
| #1023 | A disconnect during a run | 3 |
| #1023 | A refusal for one note stops the whole connection, also when the user moved the note | 1, 5 |
| #1098 | A `candidates` answer has no place for the search address | 8 |
| #1098 | A reader does not say which source it reads | 8 |
| #1098 | The rule for a `named` kind is against D1072 | 6 |
| #1098 | `details` and `text` are not of one candidate | 8 |
| #1098 | An item with a search address reads the search page | 8 |
| #1098 | A failed rerun removes the earlier things | 1 |
| #1098 | An older post has only a `repos` result | 4 |
| #1098 | The item of a guess keeps the text of the guess | 9 |
| #1098 | The `screen` reader gets no pictures | 8 |
