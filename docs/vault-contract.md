# Vault contract

This is the contract for the notes that Squirrel writes to the OneDrive of a user, to open in Obsidian.
Change it first, then the code.
Self-hosted targets only (DESIGN.md D47).
The routes are in `docs/capture-contract.md` ("What is new in v28"), the job is in `docs/pipeline-contract.md` ("Vault sync").

The database is the source.
Squirrel reads a note only to keep the text of the user.
It never reads a note to change its own data: a change in Obsidian above the line is replaced at the next write.

The format version is `2`.
A change of the bytes that the same graph gives raises it, and each note is then written again.

## Accounts

The list of written notes belongs to the pair of a user and a Microsoft account.
The account is known by the immutable id that Microsoft gives, `<tid>:<oid>` from the ID token of the sign-in, never by the email address or the name.
So a user has one list for each account that they signed in to, and each rule about the notes of a user is about the list of the connected account.

A sign-in to another account hides the list of the first one and does not delete it.
A sign-in to the first account again goes on with its list, as after `DELETE /api/settings/onedrive` and a new sign-in.
Only deleting the user deletes the lists.

## Folder and notes

The notes are in the folder of Squirrel in the OneDrive of the user (`Apps/Squirrel`).
Each user gets only their own graph.

| Folder | One note for | `squirrel` | Node |
|---|---|---|---|
| (top) `Squirrel.md` | The start page | `home` | `home` |
| `Links` | Each item of the user, archived ones too | `link` | `link`, the item id |
| `Learnings` | Each learning | `learning` | `learning`, the learning id |
| `Topics` | Each topic with at least one link, in each state | `topic` | `topic`, the topic id |
| `People` | Each creator | `creator` | `entity`, the entity id |
| `Names` | Each other entity that no item was made for | `name` | `entity`, the entity id |

- An entity gets a note only when it joins two links or made one.
- Entities whose names are equal after step 1 of "Names of notes", without regard to case, are one note, with the links of all of them.
  These links count together, also for the rule above.
  The note is a creator when one of the entities made a link.
  Its node is the oldest creator, else the oldest entity (`created_at`, then id).
  An entity that was merged into another one counts as that one.
  So `C#` and `C` are two notes: `C` and `C (2)`.
- When the node of such a note changes (another entity of the name makes a link, or the entity of the node is deleted or merged), the note goes over to the new node.
  It keeps its folder, name, OneDrive id and the text of the user: it is not `gone`, and no second note is made.
  When the new node has a note already, that note stays and the other one is a note whose node is gone.
  When more than one note can go over, the note of the oldest entity does.
- A book or a tool that Squirrel found has no note of its own beside the note of its item ("Books and tools that Squirrel found").
- Notes for research and asks are not written.
- A note never moves: its folder and name are those of its first write (a merge of two users can add a number to a name that both have, also of a `yours` or `gone` note, whose file Squirrel then renames; pipeline contract "Merge two users"), also when an entity of `Names` becomes a creator.
  Its properties and text follow the graph.
  The one case in which Squirrel gives a note another name is "The name" in "Books and tools that Squirrel found".

## Books and tools that Squirrel found

A book or a tool that Squirrel found is one note: the note of its item, in `Links`.

- **The item of an entity.**
  The latest `found` result of a post lists the item that was made for a thing of kind `book` or `tool` (pipeline contract, "Items of things").
  An entity is the entity of that thing when an `item-entity` edge goes to it from the post or from that item, and its name or an alias is the name of the thing or the `entityName` of the latest `things` result.
  Names are compared without case.
  For a book, `&` and `and` are one word and a curly apostrophe is `'`, and `<title> by <author>` and `<title> (<author>)` are names of the title too.
  When the entity names an author in this way and the thing has one, the authors agree by the rule of "Books" 2.
  A thing of another kind, such as an article, gives no item to an entity.
- **The note of the item takes the place.**
  When an entity of a note of "Folder and notes" has an item in the graph of the run, and no entity of that note made a link, the item gives the note and the entity gives none, also when the entity joins one link only.
  A creator keeps its note in `People`.
- **The name.**
  The title of the book or tool is the name of the entity, of more than one the oldest (`created_at`, then id), after steps 1 to 8 of "Names of notes".
  Obsidian finds a bare link `[[title]]` by the file name, not by an alias, so the title is the name of the item note.
  A new item note takes the title when no note and no file of the user has it, else its name is made from its own title as for each link.
  An item note that is there takes the title, and Squirrel renames its file (pipeline contract, "Vault sync"), when all of these hold: the note is `synced` and in the folder, its name is the one that Squirrel made from the present title of the item (with or without a number), and no other note and no file of the user has the title.
  So a note that the user renamed keeps its name, and so does the note of an item whose title changed after its first write.
  A note that the user renamed also keeps its name when that name is the one that Squirrel would make from the present title of the item: once a run has read a name that Squirrel did not give, Squirrel gives that note no new name.
  A link that the user wrote with the earlier, long name of the item note finds no note after this.
  A note of `Names` with a number takes its name without the number in the same way, so a name note that comes back gets its bare name once the item note that had it is gone.
  While the user wrote in the name note of the title, that note keeps the title: it is `gone`, a bare link goes to it, and the item note keeps its long name.
- **Two items or more** (two posts, two editions): the oldest item that is not archived gives the note, else the oldest (`capturedAt`, then id).
  The other items keep their own note, with a link to that note in `**Names:**`.
- **Links.**
  Each other note has a link to the note of the item where it had one to the name, in `**Names:**` and the `names` property.
  `**Names:**` leaves out a note that the same note already has in `## It talks about` or `## Found through`, and the note itself.
- **Aliases.**
  `aliases` of the item note has the present title first (as for each note), then the names and aliases of the entities, ordinal.
  A name that equals the name of the note, or an earlier entry, without regard to case, is left out.
  Obsidian offers the note when the user types a link with such a name, and then writes `[[name of the note|alias]]`.
- **You saw this in.**
  The other posts that name the entity and that are not in `## It talks about` or `## Found through` of the item note are in `## You saw this in` and the property `seen_in`, after `found_through`.
  With none, the note has neither.
- **What was there already.**
  The note of the name is a note whose node is gone ("States"): Squirrel deletes it when the user did not write in it, else it stays as `gone`.
  When the item goes (deleted, or no longer in the latest `found` result), the entity gets its note again by the same rules as each node that comes back.
  An item that waits for its learnings (pipeline contract, "Vault sync") is not in the graph yet, so the entity keeps its note until then.

## Bytes

- UTF-8 without a byte order mark.
  Line ends are LF.
  The file ends with a line end.
- The same graph gives the same bytes, in whatever order the store gives it.
  Each list has a defined order.
  "Ordinal" is `StringComparer.Ordinal`.
- A note has no time of writing and no other value that changes without a change of the graph.

## Names of notes

The name of a note is its file name without `.md`.
A link to it is `[[name]]`, never with a path and never with `|`.
So one name exists once in the whole vault, not once in a folder.

The name is made from the title of a link (`displayTitle`, else `title`, else `url`; when `displayTitle` is `title` cut at the end of a word to 80 characters, the whole `title`), the text of a learning, or the name of a topic or entity, in this order:

1. Unicode form NFC.
   Each run of white space and line ends becomes one space.
   Control characters and lone surrogates are removed.
2. `_vti_`, in any case, becomes `-vti-`.
3. A `:` that a space follows becomes ` -`, so `a: b` gives `a - b` (a space before the `:` is not doubled).
   Each other `:`, each of `" * < > ? / \ |` (OneDrive refuses them), each of `# ^ [ ]` and the backtick (they break a link in Obsidian), and each `%` that is next to another `%` becomes `-`.
4. Spaces and dots at both ends and `~` at the start are removed.
5. A name of more than 100 UTF-16 code units or 200 bytes of UTF-8 is cut at the last white space before the limit (a word that ends at the limit stays).
   The name is cut at the limit instead, never inside a character, only when the word that crosses the limit is itself longer than the limit (more than 100 units or 200 bytes, for example a very long URL, or a language without spaces), or when there is no white space before the limit.
   The characters that are removed at the end (below) do not count for the length of that word.
   When nothing but such characters is left before that space and the next word is not longer than the limit, they are dropped and the name starts at that word, cut in the same way; the spaces, dots and `~` at the new start are removed.
   Then spaces, dots, commas, `-` and open brackets (Unicode category `Ps`, for example `(`) at the end are removed.
   The number of a taken name, such as ` (2)`, comes after the cut.
   `aliases` has the whole text.
6. When the name ends in a dot followed by 1 to 8 letters or digits, at least one of them a letter, that dot becomes `-`: Obsidian reads such a link as the name of a file.
   So `CLAUDE.md` gives `CLAUDE-md` and `Node.js` gives `Node-js`.
7. An empty name is `Untitled`.
8. When the part before the first dot is `CON`, `PRN`, `AUX`, `NUL`, `COM0` to `COM9` or `LPT0` to `LPT9`, in any case, a `-` follows that part.

Two names are equal when they are equal without regard to case (`StringComparer.OrdinalIgnoreCase`).
A name that is taken gets ` (2)`, then ` (3)`, and so on.
`Squirrel` is taken by the start page; the start page is a note too, so it gets `Squirrel (2)` when the name is taken before it has one.
Names that notes have already are taken first.
New notes then get names folder by folder (`Links`, `Learnings`, `Topics`, `People`, `Names`), and in a folder the oldest node first (`capturedAt` of a link, else `created_at`), then by id.
A new note also takes the next number while any folder of the vault (the folder of Squirrel and every folder under it) has a file of this name that Squirrel did not write, without regard to case.

**The first name stays**, but see "The name" in "Books and tools that Squirrel found".
When the title, text or name of a node changes, its note keeps its name, so that links and the text of the user stay in place.
`aliases` holds the present title, text or name (step 1 applied) when it differs from the name of the note without its number, also when only steps 2 to 8 made the difference.
So a text that is cut or changed in the name is whole in the note.
Else `aliases` is `[]`, but see "Books and tools that Squirrel found".

A note that the user renames, or moves inside the folder of Squirrel, is found by its id in OneDrive.
Its new name is stored as it is.
A note that was moved out of that folder counts as deleted by the user: Squirrel leaves that file alone, does not write the note again until its own content changes, and links to its name stay as they are.
When step 3 or step 6 would change that name, Squirrel does not link to the note: where a link would be, it writes the name as plain text, escaped as other text, until the user gives the note a name that can be linked.
For example, when the user renames `CLAUDE-md` to `CLAUDE.md`, the other notes hold `CLAUDE.md` where they held `[[CLAUDE-md]]`.
A rename alone starts no write: Squirrel reads the present names when it next has a note to write, and then also writes each note that links to the renamed one, with the new name (pipeline contract, "Vault sync").

### Examples of names

Tests use each row of this table.
`×n` after a character means that the character is there n times.

| Title | Name |
|---|---|
| `a: b` | `a - b` |
| `a:b` | `a-b` |
| `10:30` | `10-30` |
| `Rethinking Claude Code best practices: setting up the environment for long autonomous coding runs that last all night` | `Rethinking Claude Code best practices - setting up the environment for long autonomous coding runs` |
| `a×90` `, bbbbbbbb ccc` | `a×90` `, bbbbbbbb` |
| `a×95` `, bbbbbbbb` | `a×95` |
| `a×95` ` - bbbbbbbb` | `a×95` |
| `a×95` ` (bbbbbbbb)` | `a×95` |
| `short ` `x×150` | `short ` `x×94` |
| `x×150` | `x×100` |
| `漢×100` | `漢×66` |
| `x×99` `🐿` | `x×99` |

## Properties

- The properties are YAML between two lines `---`, at the start of the file, in the order of the examples.
- Each property of the kind is written.
  A list with no entry is `[]`.
  A single value with nothing (`creator`, `url` of an entity, `original`) is left out.
- A text value, and each link, is a double-quoted YAML scalar on one line: `\` and `"` get a `\` in front, and a character that YAML does not allow is `\uXXXX`.
  Obsidian asks for quotes around a link in a property.
- `squirrel`, `kind`, `saved`, `doing` and numbers have no quotes.
  `saved` is the UTC date of `capturedAt`.
  `doing` is `true` when the user ticked the learning, else `false`; a tick in Obsidian does not reach Squirrel.
- A list of links is sorted by name, ordinal.
- **Tags** are as Obsidian accepts them: letters (with their marks), numbers, `_` and `/` stay; each run of other characters becomes one `-`, none at the start or end; a tag of numbers only gets `_` in front; an empty tag is left out.
  Each tag is written once, sorted ordinal.
  A tag has quotes only when YAML would not read it as text (it starts with a digit, or it is `true`, `false` or `null` in any case).

**Each relation is also a link in the text.**
It is not certain that the graph view draws a link that is only in a property.

## Text

The text follows the properties without an empty line.
Its blocks have one empty line between them.
A block with no entry is left out.

| Kind | Blocks, in order |
|---|---|
| `link` | The note of the user on the item as a quote (`> `); the summary, else `Not read yet.`; `## It talks about` (the items that this one mentions); `## Found through` (the items that mention this one); `## You saw this in` ("Books and tools that Squirrel found"); `## What you can learn` (`- [[learning]]: why`); the extract kinds; `**Creator:**`; `**Topics:**`; `**Names:**` (the entities with a note, without the creator of this item; of more than one creator, `**Creator:**` holds the first by name and the others are here; for a book or a tool, the note of its item) |
| `learning` | `why`; `## How`; `## Who says it` (the original first, then by name; under a link its quote as `  > `, when there is one) |
| `topic` | The digest; `## Links`; `## What they teach` (the learnings with a link in the topic, `- [[learning]] (n)`) |
| `creator`, `name` | `## In your links` (the links that it made or that name it) |
| `home` | `## What you hear most` (at most 10, `- [[learning]] (n)`); `## Newest links` (at most 10, by `capturedAt`, newest first, then by name); `## Topics` |

- Lists of links are sorted by name, ordinal, unless the table says another order.
- Lists of learnings in `## What you hear most` and `## What they teach` have the most heard first: by the number of real sources (`n`, capture contract v23 `sources`), then by the number of links, then by name.
- `**Topics:**` and `**Names:**` hold their links with `, ` between them.

**Extract kinds** (`ExtractKinds`) become a property and a section by their entry in the list.
The property (`NoteProperty`) holds the texts of the entries as quoted values, after `names`; the section is `## <Label>` with `- text` (`- text: detail` with a detail) and the quote as `  > `.
Kinds are in the order of the list, entries in the order of their `position`.
A kind with no entry has no property and no section.

**Text from pages, models and users** (the note, summary, `why`, `how`, quote, digest and extract entries) must break no link, no property and not the line.
CR and CRLF become LF, a tab becomes a space, and other control characters are removed.
Lines are trimmed at the end, and more than one empty line becomes one.
Only the note and the summary keep their line ends; the others are one line, with a space for each line end.
An empty line in a quote is `>`, without a space after it.
A URL is `http://` or `https://`, in any case, and all that follows up to white space, `<` or `>`.
Then, outside a URL, each `\`, backtick, `[`, `]`, `#`, `<`, `$` and `~`, and each `%` that is next to another `%`, gets a `\` in front.
A URL gets no `\`: `#` and `~` stay, each `[`, `]`, backtick, `$` and `\` is written `%5B`, `%5D`, `%60`, `%24` and `%5C`.
Then each `%` of the URL itself that stands next to a `%` in that result is written `%25`, so `%[` gives `%25%5B`.
A line of only `-`, `=`, `*`, `_` and spaces gets a `\` in front.

## The line

```text
%% Squirrel writes everything above this line. What you write below it stays. %%
```

A new note is its own part (properties and text, then one empty line), the line, an empty line, `## My notes` and an empty line.

A write keeps everything from the start of the line to the end of the file, byte for byte, and replaces everything above it.
The line is the first line of the file that equals the line above after spaces, tabs and CR are removed at both ends.
So a text that the user adds above the line is lost, and a second copy of the line is text of the user.

**Each write of an existing note** has these steps, without exception.
This holds for each new part above the line, for a `gone` note and for a delete:

1. Read the file with its ETag.
2. Without the line, the note is `yours`: stop.
3. Take the bytes from the line to the end, and make the note.
4. Upload it, or delete the file, with `If-Match` on the ETag of step 1.

When OneDrive refuses step 4 because the file changed, start again at step 1, at most 3 times; then leave the note for the next run.
No stored value is a reason to skip the read.

**The user wrote in a note** when, after the line, a line is neither empty nor `## My notes`.

## States

| State | When | What Squirrel does |
|---|---|---|
| `synced` | The note has the line | It keeps the part above the line up to date |
| `yours` | The line is gone | It writes nothing and does not delete the note. While the node is there, it looks again when it next has something to write: with the line back, the note is `synced` |
| `gone` | The node is gone (a deleted link or topic, a learning that joined another one, an entity that no longer gets a note) and the user wrote in the note | It adds one line, as the first line of the text, and does not write the note again |

A note without the line is `yours`, also when its node is gone: Squirrel looks for the line first, and leaves such a note alone.
A `yours` note whose node goes is looked at once more: with the line back it is treated as every note whose node is gone, without the line it stays as it is.
After that it is not due again.
When the node is gone, the note has the line and the user did not write in it, Squirrel deletes the note (OneDrive keeps it in its recycle bin).
When the user deletes a note, Squirrel writes it again only after its own content changes; a new name of a linked note is not such a change, and a node that goes and comes back is not one either (pipeline contract, "Vault sync").
A note that Squirrel itself deleted is written again when its node comes back.
There is one exception: a new note whose upload Squirrel could not confirm, and that the user deleted or moved out before a run found it, is written again (pipeline contract, "A pending new note").
A node that comes back makes its `gone` note `synced`.

A delete of Squirrel can wait for its answer.
The list then holds the note as `deleting`, which is not a state of a file.

The added line of a `gone` note has its own empty line after it.
`<word>` is `link`, `learning`, `topic`, `name` (also for a creator) or `start page` (the start page of a user that was merged into another one):

```text
> Squirrel no longer has this <word>. It keeps this note because you wrote in it.
```

## Examples

One graph and each note that it gives.
Tests use these blocks as golden files: a file is the lines in its block, each with LF.

The graph, of one user:

| Node | Values |
|---|---|
| Item `10000000-0000-4000-8000-000000000001` | `instagram`, `https://www.instagram.com/reel/EXAMPLE1/`, title `Aiden Johnston on rules that Claude cannot skip`, `capturedAt` `2026-12-19T10:00:00.000Z`, note of two paragraphs `Try the hook idea: https://example.com/hooks#stop-hook` and `Then remove the rule from the instructions.`, summary of two paragraphs `A reel about an article on hooks in Claude Code.` and `It shows one rule that became a hook.`, tags `ai-coding`, `claude code` |
| Item `10000000-0000-4000-8000-000000000002` | `web`, `https://example.com/rethinking-claude-code`, title `Rethinking Claude Code best practices`, `capturedAt` `2026-12-19T09:00:00.000Z`, no note, summary `The author moves rules from the instructions into hooks.`, tags `ai-coding` |
| Extract `facts` ("Facts and numbers") of item 2 | Text `3 of 10 rules became hooks`, detail `The author counted them in one repository.`, quote of two lines `Three of the ten rules are hooks now.` and `The others stayed text.` |
| Edge `mentions` | Item 1 to item 2 |
| Learning `20000000-0000-4000-8000-000000000001` | `Enforce hard rules with deterministic mechanisms`; why `A written instruction can be forgotten; a hook cannot.`; how `Add a deny rule or a Stop hook that runs the check.`; not ticked; sources: item 2 (original, quote `If a rule must always hold, make it a hook.`) and item 1 (no quote) |
| Topic `30000000-0000-4000-8000-000000000001` | `agentic-os`, digest `How to set up the place that an agent works in.`, items 1 and 2 |
| Entity `40000000-0000-4000-8000-000000000001` | `person`, `Aiden Johnston`, no URL, `created-by` of item 1 |
| Entity `40000000-0000-4000-8000-000000000002` | `project`, `Claude Code`, `https://github.com/anthropics/claude-code`, named by items 1 and 2 |
| Entity `40000000-0000-4000-8000-000000000003` | `concept`, `CLAUDE.md`, no URL, named by items 1 and 2 |
| Entity `40000000-0000-4000-8000-000000000004` | `project`, `Node.js`, no URL, named by items 1 and 2 |

### `Links/Aiden Johnston on rules that Claude cannot skip.md`

```markdown
---
squirrel: link
title: "Aiden Johnston on rules that Claude cannot skip"
url: "https://www.instagram.com/reel/EXAMPLE1/"
kind: instagram
creator: "[[Aiden Johnston]]"
talks_about: ["[[Rethinking Claude Code best practices]]"]
found_through: []
topics: ["[[agentic-os]]"]
learnings: ["[[Enforce hard rules with deterministic mechanisms]]"]
names: ["[[CLAUDE-md]]", "[[Claude Code]]", "[[Node-js]]"]
saved: 2026-12-19
tags: [ai-coding, claude-code]
aliases: []
squirrel_id: "10000000-0000-4000-8000-000000000001"
---
> Try the hook idea: https://example.com/hooks#stop-hook
>
> Then remove the rule from the instructions.

A reel about an article on hooks in Claude Code.

It shows one rule that became a hook.

## It talks about
- [[Rethinking Claude Code best practices]]

## What you can learn
- [[Enforce hard rules with deterministic mechanisms]]: A written instruction can be forgotten; a hook cannot.

**Creator:** [[Aiden Johnston]]

**Topics:** [[agentic-os]]

**Names:** [[CLAUDE-md]], [[Claude Code]], [[Node-js]]

%% Squirrel writes everything above this line. What you write below it stays. %%

## My notes

```

### `Links/Rethinking Claude Code best practices.md`

```markdown
---
squirrel: link
title: "Rethinking Claude Code best practices"
url: "https://example.com/rethinking-claude-code"
kind: web
talks_about: []
found_through: ["[[Aiden Johnston on rules that Claude cannot skip]]"]
topics: ["[[agentic-os]]"]
learnings: ["[[Enforce hard rules with deterministic mechanisms]]"]
names: ["[[CLAUDE-md]]", "[[Claude Code]]", "[[Node-js]]"]
facts: ["3 of 10 rules became hooks"]
saved: 2026-12-19
tags: [ai-coding]
aliases: []
squirrel_id: "10000000-0000-4000-8000-000000000002"
---
The author moves rules from the instructions into hooks.

## Found through
- [[Aiden Johnston on rules that Claude cannot skip]]

## What you can learn
- [[Enforce hard rules with deterministic mechanisms]]: A written instruction can be forgotten; a hook cannot.

## Facts and numbers
- 3 of 10 rules became hooks: The author counted them in one repository.
  > Three of the ten rules are hooks now. The others stayed text.

**Topics:** [[agentic-os]]

**Names:** [[CLAUDE-md]], [[Claude Code]], [[Node-js]]

%% Squirrel writes everything above this line. What you write below it stays. %%

## My notes

```

### `Learnings/Enforce hard rules with deterministic mechanisms.md`

```markdown
---
squirrel: learning
original: "[[Rethinking Claude Code best practices]]"
said_by: ["[[Aiden Johnston on rules that Claude cannot skip]]", "[[Rethinking Claude Code best practices]]"]
links: 2
doing: false
aliases: []
squirrel_id: "20000000-0000-4000-8000-000000000001"
---
A written instruction can be forgotten; a hook cannot.

## How
Add a deny rule or a Stop hook that runs the check.

## Who says it
- [[Rethinking Claude Code best practices]]
  > If a rule must always hold, make it a hook.
- [[Aiden Johnston on rules that Claude cannot skip]]

%% Squirrel writes everything above this line. What you write below it stays. %%

## My notes

```

### `Topics/agentic-os.md`

```markdown
---
squirrel: topic
links: 2
aliases: []
squirrel_id: "30000000-0000-4000-8000-000000000001"
---
How to set up the place that an agent works in.

## Links
- [[Aiden Johnston on rules that Claude cannot skip]]
- [[Rethinking Claude Code best practices]]

## What they teach
- [[Enforce hard rules with deterministic mechanisms]] (1)

%% Squirrel writes everything above this line. What you write below it stays. %%

## My notes

```

### `People/Aiden Johnston.md`

```markdown
---
squirrel: creator
kind: person
in_links: ["[[Aiden Johnston on rules that Claude cannot skip]]"]
aliases: []
squirrel_id: "40000000-0000-4000-8000-000000000001"
---
## In your links
- [[Aiden Johnston on rules that Claude cannot skip]]

%% Squirrel writes everything above this line. What you write below it stays. %%

## My notes

```

### `Names/Claude Code.md`

```markdown
---
squirrel: name
kind: project
in_links: ["[[Aiden Johnston on rules that Claude cannot skip]]", "[[Rethinking Claude Code best practices]]"]
url: "https://github.com/anthropics/claude-code"
aliases: []
squirrel_id: "40000000-0000-4000-8000-000000000002"
---
## In your links
- [[Aiden Johnston on rules that Claude cannot skip]]
- [[Rethinking Claude Code best practices]]

%% Squirrel writes everything above this line. What you write below it stays. %%

## My notes

```

### `Names/CLAUDE-md.md`

```markdown
---
squirrel: name
kind: concept
in_links: ["[[Aiden Johnston on rules that Claude cannot skip]]", "[[Rethinking Claude Code best practices]]"]
aliases: ["CLAUDE.md"]
squirrel_id: "40000000-0000-4000-8000-000000000003"
---
## In your links
- [[Aiden Johnston on rules that Claude cannot skip]]
- [[Rethinking Claude Code best practices]]

%% Squirrel writes everything above this line. What you write below it stays. %%

## My notes

```

### `Names/Node-js.md`

```markdown
---
squirrel: name
kind: project
in_links: ["[[Aiden Johnston on rules that Claude cannot skip]]", "[[Rethinking Claude Code best practices]]"]
aliases: ["Node.js"]
squirrel_id: "40000000-0000-4000-8000-000000000004"
---
## In your links
- [[Aiden Johnston on rules that Claude cannot skip]]
- [[Rethinking Claude Code best practices]]

%% Squirrel writes everything above this line. What you write below it stays. %%

## My notes

```

### `Squirrel.md`

```markdown
---
squirrel: home
links: 2
learnings: 1
---
## What you hear most
- [[Enforce hard rules with deterministic mechanisms]] (1)

## Newest links
- [[Aiden Johnston on rules that Claude cannot skip]]
- [[Rethinking Claude Code best practices]]

## Topics
- [[agentic-os]]

%% Squirrel writes everything above this line. What you write below it stays. %%

## My notes

```

### A `gone` note

The user wrote `This changed how I set up my repository.` in the note of item 2, and then deleted the item in Squirrel.
Only the line after the properties is new:

```markdown
---
squirrel: link
title: "Rethinking Claude Code best practices"
url: "https://example.com/rethinking-claude-code"
kind: web
talks_about: []
found_through: ["[[Aiden Johnston on rules that Claude cannot skip]]"]
topics: ["[[agentic-os]]"]
learnings: ["[[Enforce hard rules with deterministic mechanisms]]"]
names: ["[[CLAUDE-md]]", "[[Claude Code]]", "[[Node-js]]"]
facts: ["3 of 10 rules became hooks"]
saved: 2026-12-19
tags: [ai-coding]
aliases: []
squirrel_id: "10000000-0000-4000-8000-000000000002"
---
> Squirrel no longer has this link. It keeps this note because you wrote in it.

The author moves rules from the instructions into hooks.

## Found through
- [[Aiden Johnston on rules that Claude cannot skip]]

## What you can learn
- [[Enforce hard rules with deterministic mechanisms]]: A written instruction can be forgotten; a hook cannot.

## Facts and numbers
- 3 of 10 rules became hooks: The author counted them in one repository.
  > Three of the ten rules are hooks now. The others stayed text.

**Topics:** [[agentic-os]]

**Names:** [[CLAUDE-md]], [[Claude Code]], [[Node-js]]

%% Squirrel writes everything above this line. What you write below it stays. %%

## My notes

This changed how I set up my repository.
```
