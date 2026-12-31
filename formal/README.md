# Models of the rules

This folder holds TLA+ models of rules of the contracts. You do not have to know TLA+ to read this page.

A test checks the cases that somebody thought of. A model is a short description of one design: its state and the steps that can change that state. The model checker (TLC) tries each order of those steps and checks the rules in each situation that it reaches. When a rule breaks, TLC gives the steps that lead there.

A model is not the code. It describes the design that the contract describes. Read [What is proven, and what is not](#what-is-proven-and-what-is-not) before you rely on a result.

## The models

| Model | What it is about | Contract |
|---|---|---|
| `VaultWrite.tla` | The text of the user in one note, while Squirrel writes that note. It is the smallest model: read it first. | [vault contract](../docs/vault-contract.md) |
| `VaultSync.tla` | One link and its note: writes, renames, deletes, two accounts, two runs, a merge of two users. | [pipeline contract](../docs/pipeline-contract.md) "Vault sync", [vault contract](../docs/vault-contract.md) |
| `Jobs.tla` | One saved link, the queue, the lease, two workers and the sweep. | [pipeline contract](../docs/pipeline-contract.md) |
| `Answers.tla` | The yes of a user on a guess until the item is there: two answers at once, the answer job, the limit of the day and the sweep. | [pipeline contract](../docs/pipeline-contract.md) "Answers on a guess", [capture contract](../docs/capture-contract.md) |
| `Logins.tla` | Users, logins and roles of two persons with three accounts. | [capture contract](../docs/capture-contract.md), [pipeline contract](../docs/pipeline-contract.md) |

The comment at the top of each model names the sections of the contract and says what the model leaves out.

## Run a model

```sh
formal/check.sh             # all models
formal/check.sh VaultWrite  # each setting of one model
```

You need Java 17 or later, or else Docker. The first run downloads TLC (a fixed version with a fixed SHA-256) to `~/.cache/squirrel-tla`. The large models take minutes.

### Memory

Each run of TLC has a Java heap of 1 GB. With Docker, its container has a limit of 1.5 GB. The script starts one run for each 1.5 GB of memory that is free at the start: at least 1 and at most 4, and no more than the processors. It reads the free memory from `/proc/meminfo`. Without that file, it starts one run at a time. To set the number yourself:

```sh
TLA_JOBS=2 formal/check.sh
```

Each run has its own temp folder and its own state folder. TLC unpacks its standard modules to the temp folder, so two runs that share it can fail by chance. A run that does not have enough memory gives `FAULT: TLC ran out of memory`. That says nothing about the rules. When a new setting needs more memory, make its numbers smaller, or change `heap` and `limit` in the script.

In CI (`CI=true`), a setting that takes more than 240 s fails. A slow runner takes up to 1.6 times as long as a fast one, so keep a new setting under 120 s on a normal run. When a setting reaches the limit, make its numbers smaller, and say what is then no longer checked.

The script prints one line for each setting:

```
VaultWrite.today: 3430 situations, 4 s, ok
```

- `ok`: TLC reached each situation of this setting and found no broken rule.
- `found as expected`: a planted fault broke its rule. The lines below it are the steps that break the rule.
- `FAULT: ...`: the check failed. A rule broke, a planted fault did not break its rule, or TLC stopped.

A list of steps looks like this. It is the order that breaks the rule in the model, for example:

```
    1. The user writes in the note
    2. The graph changes, so the part of Squirrel is old
    3. Squirrel starts a write with the stored ETag and does not read the file, so it does not know the text of the user
```

The script prints the names of the steps only. To see the values of the variables in each step, run TLC yourself from this folder, with Java:

```sh
java -cp ~/.cache/squirrel-tla/tla2tools-1.7.4.jar tlc2.TLC -metadir /tmp/tlc -config VaultWrite.planted-NoWordIsLost-write-without-read.cfg VaultWrite.tla
```

CI runs `formal/check.sh` for a pull request only when `formal/`, `docs/*-contract.md` or `.github/workflows/ci.yml` changes. A change of the code alone does not run it.

## Files

- `<name>.tla`: the model. A comment `\* step: ...` above an action gives the words that the script prints for that step. A comment `\* rule: ...` quotes the sentence of a contract.
- `<name>.<case>.cfg`: a setting that must pass. It gives the values of the constants and names the rules to check.
- `<name>.planted-<Rule>[-<what>].cfg`: a setting with a planted fault. It must break the rule `<Rule>`, else the check fails. A planted fault shows that the check can still find that kind of mistake.

## Read a model

Read a model in this order:

1. The comment at the top: the parts of the design and what is left out.
2. `VARIABLES`: the state.
3. `Init`: the state at the start.
4. The actions: each one is a step that can happen.
5. `Next`: the list of all actions. TLC picks any action that can happen, again and again.
6. The rules, at the end of the file.

An action says when a step can happen and what the state is after it. This one is from `VaultWrite.tla`:

```
\* step: Squirrel reads the file and its ETag
Read == /\ pc = "read" /\ rEtag' = etag /\ rMine' = mine /\ pc' = "write" /\ UNCHANGED <<etag, part, mine, words, graph, known>>
```

It reads: the step `Read` can happen when `pc` is `"read"`. After it, `rEtag` has the value of `etag`, `rMine` has the value of `mine` and `pc` is `"write"`. The other variables do not change.

| Sign | Meaning |
|---|---|
| `==` | is defined as |
| `/\`, `\/`, `~` | and, or, not |
| `x'` | the value of `x` after the step |
| `=`, `#` | is equal to, is not equal to |
| `UNCHANGED <<x, y>>` | `x` and `y` do not change |
| `\E x \in S : P` | `P` is true for at least one `x` of the set `S` |
| `\A x \in S : P` | `P` is true for each `x` of the set `S` |
| `[x \in S \|-> e]` | a table with the value `e` for each `x` |
| `[t EXCEPT !.a = 1]` | a copy of `t` in which the field `a` is 1. `@` is the old value. |
| `CHOOSE x \in S : P` | one fixed `x` of `S` for which `P` is true |
| `\union` or `\cup`, `\cap`, `\` | union, intersection, difference of sets |
| `WF_vars(A)` | a step `A` that stays possible happens in the end |
| `<>[]P` | from some moment on, `P` stays true |

A rule in `INVARIANT` or `INVARIANTS` must be true in each situation. A rule in `PROPERTY` is about what must happen in the end (for example `EveryLinkEnds`).

## Change a model

The rule is in [CLAUDE.md](../CLAUDE.md): change the model together with the contract.

1. Change the contract.
2. Change the model in the same pull request. Change or add the actions and the rules. Keep the `step:` and `rule:` comments true.
3. Run `formal/check.sh <name>`. When a rule breaks, read the steps. Either the design has a fault (change the contract) or the model says something that the contract does not say (change the model).
4. For each new rule, add a planted fault: a value of the constant `Fault` that removes the part of the design that keeps the rule, and a setting `<name>.planted-<Rule>-<what>.cfg`. A planted setting that checks a property names one property on one line: `PROPERTY <Rule>`.
5. Keep the check short. Each larger number in a setting makes TLC try many more orders. When you make a number smaller, say what is then no longer checked.
6. Change the code and its tests.

For a new model, add `<name>.tla`, at least one setting that must pass and at least one planted setting. The script and CI find them. Add the model to the table above.

A design needs a model when it has states that more than one process or person changes.

## What is proven, and what is not

**Proven:** for each setting that passes, the rules that the setting names hold in each order of the steps of the model, within the numbers of that setting.

**Not proven:**

- **That the code does what the model says.** TLC never reads the code. The tests `*OrderTests` run random orders of events against the real code, on the in-memory and the Postgres adapters. They try a sample of the orders and check only some of the events and rules. A pass is not a proof.
- **More than the numbers of the settings.** For example, `Jobs` has one link and two workers, and `Logins` has two persons and a limit of `MaxChanges` changes. `VaultSync` splits its cases over settings: no setting has two accounts, two runs, a merge and a new format version at the same time.
- **A rule that a setting does not name.** A setting with `PROPERTY EndsQuiet` checks only that rule, and `EndsQuiet` is checked in fewer cases than the invariants.
- **What a model leaves out.** Read the comment at its top. For example, `VaultSync` assumes that no request of a stopped worker arrives after the next run started.
- **What OneDrive, the database and the queue do.** A model assumes it, for example that OneDrive refuses a write with an old ETag.
- **That something happens in the end, without the fairness of the model.** `EveryLinkEnds` and `EndsQuiet` assume that a step which stays possible happens (`WF_vars`), and that failures stop after the limit of the setting.
- **Each part of the contracts that has no model.** Most of the contracts have none.

So the models do not say that Squirrel has no faults.

## The order tests

The classes `*OrderTests` take their events from `Jobs`, `VaultSync` (with `VaultWrite`) and `Logins`, and check rules of the model after each event. The comment at the top of each class says what it runs.

In the `Logins` test, a request is whole, or it stops before or after a store call until a later event lets it go on. One request stops at a time. A merge, a delete or a request for access can wait for it. The test sees that wait in private fields of the web host, so the product has no code for the test.

The tables name each event of a model that is no event of its own in the random orders.

`Jobs`:

| Event of the model | Why it is not in the orders |
|---|---|
| The steps of a worker between its claim and its end: check, start, store, finish, follow, complete, abandon, release, give up, poison, notice of a lost lease | They run inside "a worker takes a job" and "the call gets an answer". A worker stops only in the call of Claude, so no event comes between them. |
| The handler writes into its own store | The handlers of the test have no store of their own. |
| The lease of a job ends, and time passes | One event does both: "time passes and each lease ends". |

`VaultSync` and `VaultWrite`:

| Event of the model | Why it is not in the orders |
|---|---|
| A linked note gets a new name | The world of the test has links and no knowledge graph, so no note names another note. |
| Squirrel finds that the link is a book or a tool | It needs the stored result of the step `things`, and the world of the test has none. |
| A merge of two users with a note of the same node | Two users cannot have the same link, and the world of the test has no topic or entity. The merged user has another link with the same name. |

`Logins`:

| Event of the model | Why it is not in the orders |
|---|---|
| A request checks that a login stays, and removes it in a second step | The model has these two steps only for a planted fault. |
| A browser starts a request, and the host lets it in | It is the first part of each request that stops. |
| A user adds the account `a` (Microsoft) | The test signs in for a new login only at the stand-in of GitHub. |
| The host finds that the user is now the instance owner, and does not delete | It needs items with no owner, and the world of the test has none. So the instance owner is an ordinary user. |
| The events of the account `d` | The test has no second account for `p2`. A user who can be deleted adds a login also without it: the user of `a`. |

Next to the random orders, each of `LoginOrderTests` and `VaultOrderTests` has a list `FixedOrders`: the steps that TLC prints for a planted fault that the random orders do not find, as events of the test. A failing random order can be added to the list. Each event of a fixed order must happen, else the test fails.

| Planted fault | Where to plant it in the code |
|---|---|
| `Logins.planted-NothingWithoutUser-add-for-a-gone-user` | `LoginRules.Add` accepts a login for a user that is gone. |
| `VaultSync.planted-NotDueIsCurrent-format-not-due` | `VaultSyncJob.IsDue` compares the content hash, not the part hash. |

For the first one, the test checks the rule at the write: each login that the store takes has a user. A later look finds nothing, because the store deletes a login without a user at its next read.

For the second one, the fixed order has its own event, "a release with a new format version starts that keeps the content hashes": a release that changes only how a note names another note. The event of the random orders changes both hashes, so the fault stays hidden there.

An order comes from its number. The `Logins` test runs four orders side by side, each with stores of its own. `SQUIRREL_ORDERS` sets how many numbers run (default 200; the nightly workflow `orders` runs 5000). A failure prints its number and the shortest order that still fails. `SQUIRREL_ORDER=<number>` runs that one again. The runner is [EventOrders.cs](../tests/Squirrel.Adapters.Tests/EventOrders.cs).
