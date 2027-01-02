# Changelog

All notable changes to Squirrel are in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).
A tag `v<version>` publishes the section `## [<version>]` as the GitHub Release notes (DESIGN.md D57).
Open work is in the GitHub issues: https://github.com/droosma/squirrel/issues (board: https://github.com/users/droosma/projects/1).

## [Unreleased]

The entries of the next release are one file per change in [changelog.d/](changelog.d/README.md). Add yours there, not here.

## [0.38.0] - 2027-01-02

The speed reader shows the text with the current word marked while you read.

### Changed

- The speed reader shows the text with the current word marked while you read, and a tap on a word goes on from there. (#1302)

## [0.37.0] - 2027-01-02

The controls of the speed reader are now always visible while you read.

### Fixed

- The controls of the speed reader are now always visible while you read. (#1296)
- The speed reader now shows the paragraph at Pause also on a phone on its side; the page scrolls when it does not fit. (#1298)

## [0.36.0] - 2027-01-01

In a topic with more than 50 links, a tap on a tool or a book shows its links too. After a power cut Squirrel cleans up what the stopped work left behind.

### Fixed

- After a power cut or a crash Squirrel removes the temporary files that the stopped work left behind (#1285).
- In a topic with more than 50 links, a tap on a tool or a book shows its links too. (#1288)

## [0.35.0] - 2027-01-01

The page of a topic is short and calm: the answer first, and the sources, tools and books unfold with a tap.

### Changed

- Keeping Obsidian up to date takes less memory when you have thousands of links. (#1276)
- The page of a topic is short and calm: the answer first in normal letters, five findings, and the sources, tools and books unfold with a tap. (#1278)
- In the lists of a topic the number of links stands apart from the name. (#1284)

## [0.34.0] - 2027-01-01

Topics and the page of a link open much faster, also when you have saved thousands of links. A large topic shows its links in parts.

### Changed

- A topic and the list of topics open much faster, also when you have saved thousands of links. (#1266)
- The page of a topic with many links opens fast on a phone and shows them in parts: the newest 50 items first, with "Show more", and "All … books" below a list that holds more than 20. The MCP tool `get_topic` also answers in parts. (#1268)

### Fixed

- The installation tries again when the download of Claude Code breaks off (#1261)
- The page of a link loads faster, and no longer holds up the next page when you have many links. (#1267)

## [0.33.0] - 2026-12-31

Squirrel writes down the general idea of an article and not only its examples, and it keeps learnings apart that are not the same. Your older links get this step by step.

### Changed

- `squirrel-try --cases` can now make more than 200 calls: it asks once and runs them in batches. After a usage limit, `--resume <file>` runs only what is left, a case file can name other names that count as the same, and the command says when there is no GitHub token (#1187)
- Learnings name the general advice of an article more often, next to its cases. After the update, older links get their learnings again, within the daily limit; that uses calls of your Claude plan. (#1245)

### Fixed

- Squirrel joins a general advice and one case of it less often, so a tick on the one does not mark the other as known. After the update, older links get their learnings again, within the daily limit; that uses calls of your Claude plan. (#1246)

## [0.32.0] - 2026-12-31

Listen to a saved article: tap Read aloud beside Start, and the text follows the voice. You choose the voice and the speed.

### Added

- Let Squirrel read an article aloud, and follow along word by word. Pause the speed reader and choose Read aloud. (#1159)
- Read aloud is on the start screen of an article too, beside **Start**. With a kept place it goes on at that place. (#1240)

### Fixed

- After an update Squirrel says in a few short lines what is new. The window of an update is never higher than your screen, so **Go on** stays in view. (#1225)
- The end of the speed reader no longer says that some seconds of reading took a minute.
- On your own server, `--help` and `-h` of each Squirrel command show help and change nothing. Before, `squirrel-rollback --help` rolled back. A command without arguments now stops when it gets one. (#1238)

## [0.31.0] - 2026-12-31

Read a saved article one word at a time: open a link or your queue and tap Speed read. Squirrel remembers where you were.

### Added

- Squirrel can give the app the full text of an article that you saved. (#1154)
- Read a saved article one word at a time, at your own speed. Look for Speed read at a link or in your queue. (#1155)

### Changed

- A book or a tool that Squirrel found is now one note in the vault, the note of its item, which has the title of the book or tool as its name (a note that is there is renamed, unless you renamed it); the separate note in `Names` goes, or stays with a line when you wrote in it. Each note is written again once. (#1185)

### Fixed

- A run that lost its job to another run no longer writes knowledge, learnings, extracts or found items after that. (#1128)
- In the reading version of an article, code that a page writes without a code block element is now a code block, so the speed reader skips it, and a bare label such as "bash" above a code block is gone. Saved articles are made again from their stored page. (#1182)
- The setup and the settings no longer fail with a server error when a network interface of the server goes away at that moment. (#1218)

## [0.30.0] - 2026-12-31

Books and tools stand in the order of the reel, summaries know what is on the screen, and Squirrel keeps a clean version of each article, the base of the speed reader that comes next.

### Added

- `squirrel-try --cases` now scores the facts of a link too: a case can list the facts that must be there, and the table shows which are found, missing and not expected, with no extra call for the extraction (#1063).
- Squirrel now keeps a clean version of each article, without buttons, sign-up blocks and code between the sentences. Articles you saved before get it by themselves. (#1156)

### Fixed

- On your own server, `squirrel-try` no longer waits for jobs that are planned for later, so a try starts while older links wait for a new version. While it waits it says how many jobs are running, and after 10 minutes how to go on with `--no-wait` (#1065).
- The summary of a reel or video now knows what its pictures show, such as the titles of the books, and the summary of a book without a catalogue entry names the post as its source and not Goodreads. To give an older post the new summary, reprocess it (#1165).
- A place in a ranked list, such as "1." or "#3", is no longer shown as the rating of the maker of the post. New posts get this; an older post keeps its rating until you reprocess it. The new things are not given to older posts by themselves (#1184).
- A "Yes, this is it" on a guess now always leads to the item: when the first try fails, Squirrel tries again, and the page says "Making a link of it…" or, when the limit of the day is used up, "Tomorrow: today's limit is reached" (#1196).
- The finds of a post stand in the order of the post in the rows below it too, so a top 10 is no longer upside down and agrees with the names in its box (#1198).

## [0.29.0] - 2026-12-31

A calmer overview of your links, each step of an update on your screen, and updates that no longer depend on a limit of GitHub.

### Added

- The API can give a short overview of the list (`GET /api/captures?view=overview`) that groups the tools and books of a post with that post; `?via=<id>` gives them. (#1157)
- During an update from the app, Settings shows each step, how far the download is, and what is new when it is done. A failed update says at which step it stopped and which version runs. This works from the update after this one. (#1171)

### Changed

- The website tells that a reel or video with books gives you each book. The privacy statement says what happens to the frames of a video and what goes to Open Library. (#1079)
- The overview is calmer: each link is a short row with an icon for its kind, its title, the minutes and what is new to learn. The finds of a post stand in a box that unfolds, days are headings, and summary, address, tags and status are on the page of the link. (#1158)

### Fixed

- An installation and an update no longer use the GitHub API, so its limit of requests for your address cannot stop them. An installation that cannot get the release makes no container, and a failed update tells the reason in the app. (#1176)

## [0.28.0] - 2026-12-30

Squirrel now finds the tools, books and articles in a post and makes each a link of its own, shows how far your notes are, and waits with you while it restarts.

### Added

- Squirrel reads what an Instagram or YouTube post shows on the screen: the text in the frames of a video of at most 3 minutes and in the photos of a post, such as the titles of books on their covers. It is on when audio and video is on, reads at most 60 posts in a day, and Settings turns it off next to audio and video (`Media:Screen=false`). Older links get it too. (#1074)
- Squirrel finds the books that an Instagram or YouTube post presents by name. Each gets its Goodreads page (by ISBN, else a search), with the author, year, rating of readers and series from Open Library, and from Google Books when you set `GoogleBooks:ApiKey`. Squirrel makes no request to Goodreads. A book that a saved web page names gets no catalogue address any more. (#1075)
- Each book and each tool that a shared post presents is now a link of its own, with a link back to the post and the words and rating of that post. A found book gets the tag `book`, and its text comes from the book catalogue, so no page is fetched. The API and MCP show `things`, `thing` and `said` and `rating` in `related`; `tools` stays for now. One post can now make up to 20 items (before: 8), and a day up to 100 (before: 40). (#1076)
- The page of a link lists what the post presents under "In this post", by kind, with what its maker said and his rating. A guess says "Maybe": "Yes, this is it" makes a link of it, "No" keeps that address away. The page of a book or a tool shows "You saw this in" with each post that names it, and for a book the author, year, series, the rating of readers and "Open at Goodreads". This takes the place of the list of tools on the home page. (#1078)
- An Instagram post or video that writes and says almost nothing, but shows something, now gets a summary and its things too: Squirrel reads the screen for it. Older links that showed as not readable for this reason are read once more. It counts in the 60 posts a day, and turning off reading the screen keeps it as before. (#1117)
- While your notes go to OneDrive, Settings shows how far it is, which note is being written and about how long it takes, and at the end how many notes are there, with a link to the folder. (#1133)

### Changed

- The article that a reel or video presents is now one of its things, next to tools and books. It can also be recognised from the text on the screen. Older reels and videos get it through the backfill. (#1077)
- While Squirrel restarts or updates, a pop-up with the squirrel waits with you and closes when it is back. When it does not come back, it says what to do. (#1134)

### Fixed

- When a background job of a link is taken over because its time ran out, the run that lost the job now stores nothing more. It can no longer leave a link half done. (#1084)
- Older links no longer show as blocked when Claude has no room left to read them again. They keep their summary and go on by themselves later, and Settings says until when they wait. Links that were blocked in this way get their status back. (#1124)
- A note that you deleted in Obsidian now stays deleted after an update of Squirrel or after bringing two accounts together, and a name that you give a note is no longer replaced by a rename that Squirrel still had to do. (#1125)
- Sign-in in Settings now says how far you are with an account, and shows at the button what is left to do. (#1135)

### Security

- With Microsoft, adding, merging or removing a login now always needs a sign-in in which Microsoft asked you to sign in again. A normal sign-in is no longer enough, so a person with your unlocked phone cannot log out, sign in without a password and change how you sign in. (#1110)

## [0.27.0] - 2026-12-29

Your links and learnings as notes in Obsidian through your OneDrive, sign in with GitHub or Microsoft, and a short Settings page.

### Added

- On your own server, `squirrel-try` runs one step (summary, distil, articles or learnings) on your saved links and shows the result, without changing anything. You can try a changed prompt file and compare several runs, or a new run with what is stored. (#1006)
- `squirrel-try --cases` scores the extraction on a set of links with known answers and compares the score with the last one, so you can see if a change made it better or worse. (#1007)
- The page of a link now shows the facts and numbers of an article, video, podcast or paper under "Facts and numbers". Older links get them a few a day. (#1008)
- With a connected OneDrive, Squirrel writes your links, learnings, topics, people and names as notes for Obsidian, and keeps them up to date within a few minutes. What you write below the line in a note stays. (#1017)
- Settings has a row **Obsidian** for every user: connect your OneDrive with a code, see how many notes are written, write now, and disconnect. A user without the admin role gets the Settings link when the server has OneDrive. (#1019)
- A release now carries the client id of Squirrel's Microsoft app for OneDrive, so a server needs no setting for it. A server with its own app sets `SQUIRREL_ONEDRIVE_CLIENT_ID`; updates, later runs of the installer, and an export with its import keep that id. (#1020)
- A self-hosted server now has the API to sign in with a second account: add a Microsoft or GitHub login to your user, remove one, or merge the user of another account of yours into your own. (#1034)
- A Microsoft app for personal accounts only now works for sign-in: Squirrel sees it by itself when it is the app of OneDrive; else choose **Only personal accounts** under **Change app** or on the setup page, or set `Auth__Microsoft__Accounts=personal`. A server without the setting signs in as before. (#1035)
- Settings has a row **Sign-in** for each user: add Microsoft or GitHub, bring the links of a second account together with yours, and remove a login. So you can move from one to the other yourself. Each user now has the Settings link, and the page for an account without access tells how to add it. (#1036)
- `squirrel-try extracts.<name>` tries a kind of information with its own prompt file on saved links, and `squirrel-try --cases` scores it when a case lists the expected entries. (#1043)
- Links that you saved before now get new versions of what Squirrel takes from them by themselves, at most 50 a day and after new links. Settings shows how many are left. (#1064)
- Under "Is this the same?" a learning now says what differs between the two, next to "Squirrel is not sure." Questions that were asked before this release have no such sentence. (#989)

### Changed

- Squirrel finds the repository of each tool in a reel or video more often, also when the project has another name than in the post: it now compares what the post says with the README of each candidate. Older reels and videos are read again by themselves. Every older link with knowledge, articles included, is read again once for this, within the daily limit of 50; that uses calls of your Claude plan. On your own server, `squirrel-try things` shows the result for a saved link. A post with several tools makes more requests to GitHub, so it can take a few minutes; a `GitHub:Token` avoids the wait. (#1073)
- Settings is now in the menu of your account, at the top right. The number of open access requests shows on your avatar. (#1104)
- Settings is a short list now: you see the state of everything at a glance, and open only what you need. Save checks a value before it saves it. (#1105)
- Add Microsoft or GitHub as a way to sign in, in three steps in one place: the row Sign-in in Settings. An admin changes or turns off an app with Change app there; the form with the ids and secrets of both providers is gone. (#1106)
- The cards on the page of a link now say who a link is from and when you saved it, and the card of an article that a reel is about says on how many facts Squirrel confirmed it. (#987)
- The list of everything you have learned also says from how many links the learnings come, for example "9 learnings from 4 links". (#988)

### Fixed

- A learning that you ticked stays when Squirrel reads its links again and gets other learnings from them. It then says "No link says this any more". (#1009)
- On your own server, the owner of the server stays the same person after two users are merged or a login is removed, also for the older links without an owner and for the background jobs. An admin who adds a GitHub user that is already there no longer makes a second, empty user. (#1049)
- When you merge two users with one OneDrive, Squirrel keeps their notes. It no longer writes a second note with ` (2)` next to the old files, and your text below the line stays. If only the other user had OneDrive connected, you now have that connection. (#1068)
- Squirrel now holds its account rules when two things happen at the same moment. A user who is blocked or deleted can no longer merge or be merged. An access request that an admin accepts while you add that account as a login stays, and you get an offer to merge. A request for access can no longer make a second user for an account that is already your login. A delete of a user now waits for the running requests of that user and never runs beside a merge, so it can take longer. (#1085)
- Vault sync makes no second note, and does not write a deleted note again, when you rename, move, delete or edit a note that OneDrive did not confirm yet, or when a link that was deleted comes back. One case stays: a new note that you delete before Squirrel saw it in OneDrive is written again. (#1099)

### Security

- **Add Microsoft** and **Add GitHub** now ask the provider to let you choose the account, so that an account that the browser is still signed in to is not added by itself. (#1038)
- Adding a login, bringing two users together and removing a login now ask you to sign in again when your last sign-in is more than 10 minutes old. GitHub can sign you in again without a password. (#1102)

## [0.26.0] - 2026-12-28

Every link now shows what you can learn from it, and links that say the same are behind one learning. The nginx address is set in the browser.

### Added

- The links that you saved before now get their learnings without a tap, newest first and at most 50 a day, so a new link is compared with them too. New links always go first. (#933)
- An item of the API now says what it teaches, which of those ideas you already saved, and who made it, with your other links by the same creator. The list gives the two learning numbers for each item. (#935)
- Each saved link has a page with what there is to learn from it, the new ideas first, with the links that say the same, the article that a reel is about and other links by the same creator. A row of the list opens it with a line such as "4 things to learn, 1 new". (#936)
- A learning has a page with the sentence of each link that says it, the original first. You can take a link out with "Not the same" (and undo that), answer "Same" or "Different" when Squirrel is not sure, and tick off what you do now. (#937)
- "Learnings" next to "Topics" lists everything you have learned: most heard, newest, or not doing yet. The page of a topic shows what that topic taught you. (#938)

### Changed

- The README and the website describe learnings: what they are, what goes to Claude, what they cost of the Claude limit, and how older links get them. (#940)
- You set and change the nginx address in the browser, in setup and in Settings. An install no longer asks for it in the terminal. A wrong address in Settings puts the old one back after 10 minutes, the public check names the address that a request came from, and `squirrel-setup --reopen` works without a question. (#945)
- The website looks like the app: the forest, the squirrel, wooden buttons and paper cards, by day and by night. It loads much less, and the privacy statement and the terms of service are also under "Read more". (#978)
- On the page of a link, a long summary is folded to 4 lines with "Read more", so that what there is to learn comes sooner. (#990)

### Fixed

- The page of a link names its site when it has no creator, the cards of "More from" name the creator, and each sentence of a learning stands between quotation marks. (#941)
- A learning is no longer cut in the middle of a word: a text that is too long ends after a whole word with "…". Your older links are read again by themselves, a few each day, so that a learning that was cut before gets its whole text. Papers from arXiv now have learnings too, also the ones that you saved before. (#980)
- The first screen of the website shows the face of the large squirrel: the title, the phone and the dark layer no longer cover it, and the small squirrel is gone. (#983)

## [0.25.1] - 2026-12-27

Finding the article of a reel and listing what you can learn from it now work every time in our tests.

### Added

- The worker now writes the learnings of each new article, video, podcast episode and Instagram post, and joins the ones that say the same. It also stores who made the video, episode or post. You can redo them with Reprocess from `learnings`. (#932)
- The API can now list your learnings, show each one with the links behind it, tick one off, and split or join two of them. The pages of the app do not show them yet. (#934)

### Changed

- Research now rests on the learnings of each link, so a long article counts as a whole. A reel and the article that it is about no longer count as two sources that agree. (#939)

### Fixed

- The article of a reel is now also found when the right site is one that the model names itself. When no article is found, the result of the step says why. (#959)
- A research with an answer now always has its list of findings. An article that the question names is kept whole, up to 65,000 characters, also in a topic with many items; the other items keep their titles and share the rest, newest first. (#960)
- A research, a chat answer and an ask no longer lose a finding or a citation when the model names its sources but leaves the number out of the text. A question such as "What can I learn from this article?" now gives the full list. (#971)

## [0.25.0] - 2026-12-27

A shared reel now leads to the article that it is about, research lists what you can learn from it, and an update is one tap in Settings.

### Added

- The Settings page shows an admin which version runs, and updates to a newer one with the button "Update now". (#879)
- A shared reel or video that talks about an article now gets that article as its own item, "found via" the post, with a summary and tags. This also works when the post names the site only as it sounds. Reprocess an earlier post to get its article. (#910, #919)
- Proxmox: the console of the container now opens as root without a name or a password, after an install and after `update`. Whoever may open the console in Proxmox (`VM.Console`) is root in the container. (#912)
- The website has a privacy statement and terms of service, linked in the footer of every page. (#942)

### Changed

- Research reads long sources in full when there is room, and gives a question for learnings, steps or tools a list of up to 20 findings, each with its reason and its source. (#911)
- A research that names an article by its title or address reads that article in full when there is room, and links from outside the topic no longer take room from the links in it. (#920)
- An install on Proxmox and an `update` now end with "Everything went well." or a short list of what to do, and name the log. The false yt-dlp and language warnings are gone, and `squirrel-status` shows what is still open. (#913)
- The website shows how Squirrel works with new pictures, how to install and update it on a server, how to add it to an Android phone and how to move it to another server. (#943)
- The installed app looks for a new version when you come back to it (within one minute) and each 15 minutes. It has an icon for themed icons on Android, a home screen icon on iPhone, and Chrome shows screenshots in its install window. (#944)

### Fixed

- Settings: after a phone or laptop slept during an update, the page shows the real result, not a lost server. The keyboard focus stays on the page when the update button goes away. (#906)
- Proxmox: when the app export or import is stopped on the server, it no longer leaves a working folder behind, and the stop no longer hangs while the database is dumped. (#908)
- The article of a reel or video is found on more sites (a percentage written with a space or split by the page, and an article that only the sitemap names), and one small number such as 5% no longer confirms an article. (#916)
- A repository that is found only by the name in one page keyword of a reel is shown as a possible link, not as a found repository, and gives no found item or tag. A possible link is hidden when a tool of the item is confirmed. Reprocess an earlier item to get this result; a found item that exists already stays until you delete it. (#924)
- An update from the app that is stopped, for example with `systemctl stop squirrel-app-update`, now always shows as failed. Before, it could stay shown as running. (#926)

## [0.24.0] - 2026-12-26

Installing is now one line, one menu and one link, and a whole Squirrel moves to another server from the browser.

### Added

- The server has `GET` and `POST /api/update`, with which an admin of a self-hosted server sees a newer release and starts the update without a shell. The app has no button for it yet. (#878)
- An admin of a self-hosted server can export the whole server through `/api/export`, and a new server takes the file in during setup, without a shell. (#882)
- Move to another server in the browser: an admin makes one file in Settings, under "Move or keep a copy", and downloads it, and the setup page of a new server takes it in with "Bring over another Squirrel". (#883)

### Changed

- The install on a Proxmox host now shows a menu with every default: press Enter to install, or change a value first. It finds the container id, the storage, the nginx container and a Proxmox Backup Server by itself. A new container gets 3072 MB of memory, 1024 MB of swap and a 16 GB disk. (#895)
- The install and `squirrel-setup` end with one link that opens the setup page and enters the key by itself. The key alone is still printed. (#896)

## [0.23.0] - 2026-12-26

This release updates Squirrel with one word in its container, and moves a whole Squirrel to another server in one protected file.

### Added

- In the Squirrel container, `update` now updates Squirrel: it waits until no job runs, makes a backup, installs the newest release and switches back when that release is not healthy. `squirrel-update` does the same. (#876)
- In the Squirrel container, `squirrel-export` writes the whole server (database, settings key, logins, Claude token and other config values) into one file that a password protects, to move Squirrel to another server. (#880)
- In a new Squirrel container, `squirrel-import <file>` puts an export of `squirrel-export` in place with the same items, users, sign-in and settings; an export of a newer Squirrel is refused, and a failed import changes nothing. (#881)

### Changed

- The line that you paste on the Proxmox host now only installs Squirrel and no longer updates it or takes a snapshot. `--update <ctid>` changes nothing and exits 1. When a Squirrel exists, the script names it and offers cancel (default) or a second install. To update, run `pct enter <ctid>`, then `update` (the first time on an earlier release: when no job runs, `/usr/local/bin/squirrel-backup`, then `/usr/local/bin/squirrel-update`). (#877)

## [0.22.0] - 2026-12-26

This release lets research look for new sources on the web, at most five a week, and you decide which ones count.

### Added

- The API can keep or skip a new source of a research, look for sources for one open question, and switch the search on the web on or off. A kept source is saved as a link of its own on the topic. New research has the search on unless the request says `"web": false`. (#828)
- The research page shows each new source that Squirrel found as a card with "Keep" and "Skip", has "Look" at each open question and says when it looks again. The start dialog and the research menu switch the search on the web on or off. Only search words go to Hacker News, GitHub and arXiv; research from before this release searches only after you switch it on. (#829)

### Fixed

- When a research already got 5 new sources in the last 7 days, "Look" now says so and names when it works again, instead of "Nothing new found". Such a tap no longer counts for the 10 looks a day. (#870)

## [0.21.0] - 2026-12-26

This release adds research: ask a question about a topic, and Squirrel writes an answer from your own links, with sources, keeps it current when you save more, and lets you chat about it.

### Added

- A research renews its answer by itself when a new link joins its topic. A topic digest run skips topics with running research. (#814)
- The API can chat with a research topic (`/api/research/{id}/messages`) and keep an answer as a finding on the research. `GET /api/live` sends `research-message` when the status of a message changes. (#817)
- You can start research from the Topics page, with "New research" or with "Research this" on a suggested topic. A topic with research comes first and shows its question and state. (#818)
- A topic with research shows its page: the answer so far, what it found with the kind of each finding, the open questions and the sources. Each number opens its source, and you can change the question or stop the research. A new answer that arrives while you read waits until you press "Show it". (#819)
- Ask more about a research topic in a chat, from the field "Ask about this topic" at the bottom of its page. Under an answer, "Keep as finding" puts it on the research page, and "Put it on the open list" keeps a question that your sources do not hold. (#820)
- On the Topics page, an active topic without research now has "Research this" too, so you can research a topic that you already have, with its links. (#851)

### Changed

- The research page follows its design: each finding has a coloured marker (amber when your sources disagree, else green) next to its words, the heading "The answer so far" is inside its sheet, and the line under the answer says "today" or "yesterday" for a recent change. (#852)

### Fixed

- The chat of a research topic with more than 30 items now says that it reads the 30 newest ones. (#822)
- A research run that lost its job, because a process was killed or an update was rolled back, no longer stays pending: the worker queues it again when it has no other work. (#837)
- An app update no longer stays waiting when a picture or font loads at the moment the new version takes over (#842).
- A stopped research stays readable on the page of its topic, with its answer, findings and chat above the digest and the items, and "Start again" renews it. (#850)
- A research chat question or research run that lost its job, for example because a process was killed or the database failed, no longer stays unfinished: the worker queues it again when it has no other work. (#853)
- A new research no longer stays pending when the server stops just after you start it: the worker starts its run when it has no other work. (#860)

## [0.20.1] - 2026-12-24

This release makes app updates take over at once, and shows on the Settings page which values are already set on the server.

### Changed

- The Settings page now says "set on the server" or "not set" for the Claude token, audio and video, and the Azure speech values, when they are not saved in the app. It never shows their values. Without a running worker it says as before that a value on the server counts. (#689)

### Fixed

- An app update no longer waits about 30 seconds now and then because a page request started the old service worker again during the switch (#791).

## [0.20.0] - 2026-12-24

This release completes the new look: the app is a forest that moves, on every page, and stays quick on a slow phone. Updates no longer stop when Ubuntu checks for packages at the same time.

### Changed

- Cards move on the list page (#702): a link that arrives while you watch lands among leaves, a card that finishes shows its tags and unfolds its summary, and an archived card flies into the satchel while the squirrel hops. With reduced motion set, nothing moves.
- The website has the forest colours and new screenshots of the app, and the README tells how the art is made and cached (#704).
- The note, queue, ask, topics and settings pages have the header of the list over a low forest scene, and the note page now has the page links too. A waiting ask and the note page show the squirrel, and a card that leaves the queue fades out (#703).
- The welcome and "ask for access" views are a picture of the forest, by day or by night, with the text on a card: below the picture on a phone, on the right side on a wider screen. Of the header only the Add button and the account menu stay on these views. The setup page shows a strip of the same picture above its steps (#701).

### Fixed

- A long list no longer stalls while the top of the page scrolls away on a slow phone (#780). The page restyled every card on those scroll steps.
- All text of the app and the extension now follows the text size of the browser, not only the titles and status texts (#777). At 200% on a phone no page scrolls sideways; buttons and menus move or shrink so that text fields and menus stay on the screen.
- On the list page, Tab no longer stops on the hidden Search button after the search field, where no focus ring showed (#778). Enter in the field still searches.
- The header of the list looks as designed (#775): the pages are wooden signs at the bottom left, the brand is light text over a dark shade, the squirrel stands at the right edge and the small lights rise and fade. The other pages have the same signs and brand.
- On the list page, the movements of the design that were missing (#774): a card shakes when its link fails, the squirrel hops when a link is finished, the running row fades and closes, and a link added with Add or a share lands like one that arrives live.
- On the list page, the Add dialog that opens before the tag list is loaded now gets the tag suggestions when the list arrives (#768).
- On the list page, the "Remove this share?" question of a rejected share no longer disappears when a sync renders the list again (#762).
- All pipeline steps now read GitHub repository addresses by one rule (#736). Look-alike hosts such as `notgithub.com`, cut URLs and GitHub pages such as `/topics/x` are no longer taken for a repository. A reprocess of an item applies the rule.
- With a dark colour scheme, the browser now uses the dark theme colour on the app pages, not the light one (#771).
- The list of users of an updated server shows a name for a user that the first start copied from `Auth__AllowedUsers`, not only an id: the server stores the GitHub login or the Microsoft user name when that user signs in (#738). A user who is still signed in logs out and in again to get it.
- When a client closes the live updates socket, the server now answers with its own close frame, so the client sees a normal closure (#730).
- On the list page, an edit form that opens before the tag list is loaded now gets the tag suggestions when the list arrives (#745).
- A first visit of the list with a failed link stays below 1 MB of images: a row that already has a problem when the page shows it has a still squirrel, and it moves only when a link fails while you watch (#705).
- A long list scrolls smoothly again on a slow phone: the page background no longer repaints on each scroll step (#705).
- On a phone, Add sits next to the account menu again, and the list no longer scrolls sideways with text at 200% (#705). Titles and status texts of a card follow the text size of the browser.
- As in the design, the forest picture fades into the page, "Saved" and the other headings have the storybook letter, and "Saved" is large on a phone too (#705).
- The server no longer restarts right after the first sign-in of a new server, so the first page stays usable (#737).
- `squirrel-update`, the install and the nightly OS update wait up to 5 minutes when another apt run, such as `apt-daily.service`, holds a lock, and say so (#753). A failed apt step names the command.
- The setup page checks the secret of the GitHub or Microsoft sign-in before it saves it, and says so when the provider refuses it (#748). Before, a wrong secret showed only at the first sign-in.

## [0.19.0] - 2026-12-24

This release sets up a new server in the browser, lets admins manage users and settings in the app, makes updates safer, finds the tools and repositories in the posts you save, and gives the app the first part of its new look.

### Added

- The list of the app opens under a forest scene, by day or by night (#700). The squirrel in it digs while an item is processing and holds its acorn otherwise. On a desktop the scene is a band with the search field in it.
- Buttons, fields, tags, menus and dialogs of the app and the extension look and feel like real things: wooden and paper keys that move down when you press them, a visible focus ring, and menus and dialogs as cards (#698).
- The app shows the tools of a post with their repositories (a guess says "possible match"), a "found via" badge on a found item that opens its source, and on the page of one item the related items (#676). More than four tools fold behind "Show all" in the list.
- The API of a self-hosted server returns the tools that a post presents (`tools`), the item a found item was found via (`foundVia`) and the items that are connected (`related`), and Claude reads them through `search_items` and `get_item` (#675).
- With a knowledge owner set, a post with tools and a saved found video or repository get tags without a tap: the tool names and up to 3 suggested tags, after your own tags (#673). This happens once, so a tag that you remove stays away. The summary now suggests broad subject tags first.
- With a knowledge owner set, a shared Instagram post saves the videos and repositories that it presents, and a shared YouTube video saves its repositories, as items of their own that are connected to it (#672). At most 8 per post and 40 per day (`Found:MaxPerItem`, `Found:MaxPerDay`); `Found:Enabled=false` turns it off. They do not enter the reading queue. You delete a found item like any item, and a new run of its post does not make it again.
- The app and the extension have the colours of the forest: a light theme by day, with dappled light on the page, and a lantern-lit theme by night (#696).
- The app has the files of the new art, in a cache of their own that stays through updates (#695).
- The Proxmox install asks only for the container, the nginx address, the port and the backup job, and ends with the setup address and key (#614). No login, host name or Claude token is typed in the terminal. The `SQUIRREL_*` variables still work: with a complete login and an allowed user no setup opens. Without `SQUIRREL_HOSTNAME` every `Host` header passes until the public address is stored.
- With media on, the text of a YouTube video starts with its description, cut to 5000 characters, so the summary and the links can use the repository or paper it names (#670). Reprocess an older video from the fetch step to add it.
- The page `/setup` of a new self-hosted server leads through the setup: key, public address, sign-in, Claude, media, a check of the public address with the nginx block to copy, and the sign-in that makes you the admin (#612). Claude and media can be skipped. A reload returns to the first step that is not done.
- `POST /setup/claim` of a self-hosted server gives a sign-in address with a ticket that works once for 10 minutes (#611). The person who signs in with it becomes an active admin, and the instance owner when none is set; setup is then closed and the server asks to close the setup port. A sign-in without a valid ticket gives no access. After the instance owner is stored, the web host and the worker restart.
- The setup routes of a self-hosted server save and check the settings one step at a time (#610). A check of the public address through nginx names what is wrong: the proxy address, HTTPS or the host name. `POST /setup/apply` restarts the web host, and the setup session stays valid.
- An admin of a self-hosted server changes the public address, the logins, the Claude token and the media settings on the Settings page (#603). Each section has Check and Save; after Save the page waits for the restart and shows the new state. A secret field is always empty.
- An admin of a self-hosted server can read, check and save the settings with `GET` and `PUT /api/settings` and `POST /api/settings/check` (#602). No answer and no log line holds a secret. The check asks GitHub or Microsoft whether a client id and secret work, and a save that would leave no working login is refused. After a save the web host and the worker restart. There is no screen yet.
- `squirrel-setup` on a self-hosted server makes a new setup key, opens the app port to the IPv4 subnet of the container and prints the address and the key (#613). On a server with an admin it asks first. The port closes at the end of setup, or 24 hours after it was opened; no service restarts.
- A self-hosted server with a setup key and no admin yet opens `/setup` to a browser that connects to its IP address from the local network: `/` goes there, `/api/*` answers 503 `setup-not-finished`, and the key gives a session of 1 hour (#609). Five wrong keys lock the address for 15 minutes. Through nginx, from a public address and after setup, every setup route answers 404.
- An admin of a self-hosted server manages users on the Settings page, linked in the header with the number of open access requests: accept or decline a request, add a GitHub user by name, change the role, block or unblock, and delete a user with their items (#591).
- On a self-hosted server, a stored "media on" setting switches media on without a command (#601). Without Azure Speech the server downloads the speech model by itself (1 GB of free disk space needed); the worker keeps processing pages meanwhile and restarts when the model is there. The detailed `/health` shows the media state: `off`, `downloading`, `ready` or `failed` with the reason. A failed download is tried again each night and after a save. There is no screen for the setting yet.
- On a self-hosted server Claude Code uses a token that is stored in the app, and it wins over `claude.env` (#600). The worker hands it to the Claude user only, through a file in memory, and after a new token it processes the items in `blocked-auth` again.
- On a self-hosted server the web host and the worker use settings that are stored in the database, and a stored value wins over the env files (#599). After a change both restart by themselves; the worker finishes its job first. Without the key file or the settings table they use the env files and log one warning. There is no screen for the settings yet.
- A self-hosted server gets the key file for stored settings, `/etc/squirrel/settings.key`, which only the web host and the worker can read, and the unit `squirrel-requests.path` through which the web host asks for a fixed root action without having root (#598). The app does not use them yet. Include the key file when you copy a server: a database dump does not hold it.
- An admin of a self-hosted server can delete a user with everything they own with `DELETE /api/users/{provider}/{userId}` (#590). This cannot be undone. The last admin, and an instance owner while items without an owner exist, cannot be deleted.
- An admin of a self-hosted server can list users, add a GitHub user by login, and change a role or block a user with `GET`, `POST` and `PATCH /api/users` (#588). The last admin cannot be changed.
- A signed-in user without access to a self-hosted server can press "Ask for access" on the start page and sees the state of the request (#589). An admin accepts or declines it on the Settings page or with `PATCH /api/users`.
- Each release has the Proxmox host script as the file `squirrel-lxc.sh`, with its tag written into it, and its checksum. One address installs the newest release: `bash -c "$(curl -fsSL https://github.com/droosma/squirrel/releases/latest/download/squirrel-lxc.sh)"` (#575).
- `squirrel.sh wait-quiet <seconds>` waits until no job runs, so you can update without cutting off a long transcription (#578).
- The Proxmox host script checks every install answer and variable, shows a summary without secrets and asks `Continue? [y/N]` before it changes anything. It also asks for the container id, storage and network. `--yes` skips the confirmation (#577).
- The Proxmox host script finds an installed Squirrel: on a terminal it offers update, new or cancel, so you need no container id. Without `--version` it installs the newest GitHub Release (#576).

### Changed

- The drawn squirrel is now the furry one, in an animation per state, and a still picture when your device asks for less motion. A link with a problem shows its squirrel again (#697).
- The heading of an item is the title from the summary, also when the post links a repository (#674). The repository name is the heading only when the summary gives no title. Stored headings stay until the next run of the item.
- `squirrel.sh --update <ctid>` on the Proxmox host now protects your data: it waits until no job runs, makes a database backup and takes a container snapshot before it updates. It deletes the snapshot after a good update and keeps it, with instructions, after a failed one. It does nothing when the release is current, and on a terminal it asks `Continue?` first; `--yes` skips that (#579).
- A self-hosted server now decides access from its user table (#587). At the first start it copies `Auth__AllowedUsers` into the empty table, so nobody loses access; the instance owner becomes admin, else the first entry. After that, a change of the setting does nothing; an admin manages users on the Settings page.
- The Proxmox host script refuses a bad variable, a static `var_net` without `var_gateway`, and a client id without its secret on an unattended install (#577).
- Without a terminal, the Proxmox host script installs only with `--yes`. Add `--yes` to an unattended install (#576).

### Fixed

- The nightly OS update of a self-hosted server with Azure AI Speech no longer downloads the whisper model after an earlier failed download (#709).
- The Proxmox script finds a Squirrel that was installed with its own `var_tags` and offers to update it (#661). A new container always gets the tag `squirrel` too.
- Deleting a user while the server extracts knowledge from one of their items no longer leaves topic or entity names behind (#650). The delete waits for that write to finish and removes it.
- A restart of a self-hosted server while a page is open takes a few seconds, not about 30 (#721). The server closes the live connection when it stops, and the page reconnects by itself.
- A setup ticket that was used no longer makes a second admin when the first one is removed or blocked (#686). The end of setup by a sign-in ends every ticket and setup session of the key.
- An Instagram reel saved with a `/p/` link gets its transcript and author comments, like a `/reel/` link (#642). A `/p/` link now waits in the `media` lane, also when it is a photo post. Reprocess an item that was saved before to get them.
- The GitHub link step no longer links an unrelated repository because of a generic page keyword such as `github` or `workspace`, and it searches the keyword that the caption also names (#641). Reprocess an item to correct a wrong link.

## [0.18.0] - 2026-12-23

This release adds recall search, written answers with citations and a reading queue, and gives every saved item and topic to one user.

### Added

- Recall: one ranked search over your items, claims, entities and topics, in the new Ask view of the PWA (`/ask.html`), with `GET /api/recall` and as the MCP tool `recall` (#470, #471, #472).
- Highlighted matches: recall results, the Ask view and the evidence of an answer mark the words that matched (#514, #518).
- Ask: the Ask view answers a question with a written answer that cites your saved items, updates it live, and keeps a **Recent asks** list to reopen or ask again. Also over the `/api/asks` routes and the MCP tools `list_asks` and `get_ask` (#490-#494).
- Reading queue: a new capture enters your queue unless you turn that off. The Queue view (`/queue.html`) shows unread items with summary, tags and time estimate, with **Done**, **Archive** and filters. Also over `GET /api/queue` and the MCP tool `list_queue` (#479-#483).
- The reading queue counts your unread items, and an item that you queue after it was processed gets its time estimate at once (#522).

### Changed

- Every item belongs to the user who captured it: lists, search, MCP tokens, live updates and tag suggestions show only your own items (#460). Items saved before this release go to the instance owner (`Auth:Owner`, else `Knowledge:Owner`, which the Proxmox install sets to the first allowed user). The worker assigns them on the first start after the update. If another user must get them, set `Auth__Owner` in `squirrel.env` and `worker.env` before you update.
- Topics, entities and claims belong to one user: each item adds only to the topics of its own owner (#560). On the first start after the update, your existing topics stay with the instance owner, together with the items saved before. Other users start without topics.

### Fixed

- The worker can move topics to their owner on an installed server: the move no longer needs a database right that the services do not have (#570).
- The Proxmox install works on arm64. `ct/squirrel.sh` makes the Ubuntu template from Canonical's cloud image, checked by SHA-256 (#547).
- `squirrel-media-selftest` reports the peak RAM of `whisper-cli`, not of its `su` wrapper, and checks the no-captions case with a video that has no captions (#548).
- `GET /api/captures/{id}` and the MCP tool `get_item` no longer return the owner fields (#506).
- A `pageSize` above the 32-bit integer range is capped on `GET /api/captures`, `GET /api/captures/counts` and the MCP tool `search_items`, instead of answering 400 (#541).
- Written answers use the summaries of the saved items, not only short excerpts (#545).
- The Ask view searches with the words of your question, so a plain question finds its evidence at once (#530).
- Recall with an excluded term (`-word`) is no longer slow on a large library (#520).
- `GET /api/captures` on the self-hosted store answers 400 `invalid-continuation-token`, never a 500 or a wrong page, for a token that it cannot use (#447, #450).
- The errors of `GET /api/topics` and of the MCP tools `list_topics` and `get_topic` carry the reason (#497).

## [0.17.0] - 2026-12-15

This release adds a browser fallback for pages that the plain fetch cannot read. Owner action: none. The update installs the browser (about 1.6 GiB peak RSS, summed over its processes, in the CI container). Run `squirrel-browser-selftest` once after the update.

### Added

- Browser fallback in step `fetch`. A page that the plain fetch cannot read (`needs-extractor`) is rendered in a headless browser, and its HTML is stored. Config: `Browser:Enabled` and `Browser:TimeoutSeconds` (default 60) (#386).
- Instagram reels keep the reel author's own comment replies after the caption, so `follow` chases their links. yt-dlp gives only the first comments of a reel (12 of 226 in the live check) and no pinned flag (#387).
- The installer and `squirrel-update` install agent-browser v0.45.1 and Chrome for Testing 159.0.8154.59 (pinned by SHA-256, x64 only), the child user `squirrel-browser`, its doas rule and egress rules, and turn the browser fallback on in `worker.env` (`SQUIRREL_BROWSER_USER`, `Browser__Path`, `Browser__Enabled`). `squirrel-browser-selftest` renders one page and reports the versions and the peak RSS (#442).

## [0.16.3] - 2026-12-12

This release makes every update convert the database to UTF8. Owner action: update with `squirrel-update` as usual. The update takes a backup first and stops the services for the one-time database conversion (seconds for a small collection).

### Fixed

- The v0.16.2 update from v0.16.1 or older did not convert the database to UTF8, because the old `squirrel-update` calls only `tools` and `runtime` of the new script. `runtime` now converts it too, and `squirrel.sh utf8` runs the conversion by hand. Every guest gets the UTF8 database on its first update (#433).

## [0.16.2] - 2026-12-12

This release makes the PostgreSQL database UTF8 and fixes the queue label in the PWA. Owner action: update with `squirrel-update` as usual. The update takes a backup first and stops the services for a one-time database conversion (seconds for a small collection).

### Fixed

- The PostgreSQL database is UTF8 with locale C.UTF-8. It was SQL_ASCII, so JSON queries on captions with curly quotes failed. New installs create it as UTF8. The first update converts an existing SQL_ASCII database once and keeps the old one as `squirrel_sqlascii_<date>`. If the conversion fails, the guest keeps the old database and the update stops with an error (#429).
- Search now folds the case of non-ASCII letters (#429).
- Queued items no longer all say "next in line" (#420).

## [0.16.1] - 2026-12-12

This release fixes reels that got no transcript and downloads that ran too long. Owner action: update with `squirrel-update` as usual, then use Retry (reprocess) on reels that have no transcript.

### Fixed

- Reels got no transcript. Instagram gives no duration, and the yt-dlp length filter rejected every reel. The filter now lets a missing duration pass (#422).
- A reel with a very short caption now gets its transcript instead of stopping at "Thin caption" (#422).
- A download that ran too long failed outside its step, because the worker could not stop a child of another user. It now ends as a normal timeout (#423).

## [0.16.0] - 2026-12-12

This release adds link following and book and skill names to distil, topic pages in the PWA and two MCP tools for topics. Owner action: update with `squirrel-update` as usual. Media stays as configured. A rollback to v0.12.1 or older is no longer possible.

### Added

- Step `follow` reads up to 3 links found in a reel's caption, transcript or text, through the same network fence as the first fetch. Distil names books and skills (D90, #382).
- The Topics page lists topics with item counts and a digest preview, and has a Build digest button. A topic page shows its digest, items, books, skills and repos with their confirm status (#385).
- MCP tools `list_topics` and `get_topic` (#412).
- Installer variable `SQUIRREL_MEDIA=on` turns media on with the pinned whisper model and paths, and a config re-run keeps it (#415). The media self-test warns, not stops, when its no-caption video gains captions.

### Changed

- Internal: the old `captures.steps` column is dropped (#23 step 4b). A rollback to v0.12.1 or older is no longer possible.

### Fixed

- The landing page names Ubuntu 24.04 (#357).

## [0.15.0] - 2026-12-12

This release fixes the first install on a new Ubuntu guest and adds reel transcripts, the `confirm` step and topic digests. Owner action: v0.14.0 cannot install on a new guest, so use this release. An Alpine guest still cannot update: install a new Ubuntu guest with the one-liner in `deploy/proxmox/README.md`.

### Added

- Instagram reels get an audio transcript when `Media:Enabled` is on (D95, #351).
- Step `confirm` checks books against Open Library and Google Books, and repos against GitHub (#383). New optional setting `GoogleBooks__ApiKey`.
- `POST /api/topics/digest` builds topic digests and backfills distil for saved items (#384). The PWA button follows in a later release.

### Fixed

- The first install on a new Ubuntu guest failed with "cosign: command not found", and the scheduled update had the same problem under cron (v0.14.0). `pct exec` and cron start with a short PATH, so the install scripts now add `/usr/local/bin` to it (#404).

## [0.14.0] - 2026-12-11

This release moves the install base from Alpine to Ubuntu 24.04 LTS (D87) and adds podcast shares and Azure AI Speech. Owner action: an Alpine guest cannot update to this release. Install a new Ubuntu guest with the one-liner in `deploy/proxmox/README.md`.

### Changed

- Install base is Ubuntu 24.04 LTS, not Alpine (D87, #373-#380). The installer and the update CLI use `apt` and `systemd`. The release tarballs are glibc (`linux-x64`, `linux-arm64`). `ct/squirrel.sh` creates the Ubuntu LXC. The install docs and the landing page say so (#374, #375, #376, #379).
- .NET stays on 10 LTS (D70). cosign and QuickJS-NG are pinned release binaries with a checked SHA-256. whisper.cpp is built for glibc (#377).
- CI builds and checks the release, and the deploy tests run in an Ubuntu 24.04 systemd container (#377, #378).
- Internal: the YouTube media feature is now called Media (D84).

### Added

- Podcast shares (pca.st, pocketcasts.com, podcasts.apple.com) resolve to the episode and use the published transcript or the audio, behind `Media:Enabled` (#350).
- Azure AI Speech fast transcription is a second transcription engine (#352).
- The PWA list page has a link to add an item (#355).

### Fixed

- Security: `Microsoft.Bcl.Cryptography` is pinned to 10.0.16 for GHSA-jhxf-6qff-p2jg (#391).
- The update brings existing guests the child users and `claude.env` (#344).
- The process-tree kill test no longer fails under load (#341).

## [0.13.0] - 2026-12-05

This release adds the knowledge step, live new items in the list, and a safer guest. Owner action: the update runs as usual. For the SEC-12-05 hardening, run the one command in the Fixed line below.

### Added

- New items pop into the open list over the live socket. An item that does not match the filters shows "New item not matching filters" (#345).
- Instagram links find the repository from the page keywords when the caption names none (#348).
- A project named in the note becomes a proposed project topic (#353).
- Step `distil` and lane `knowledge` (D83, #19): per item, topics, entities, claims and questions go into the knowledge store, with entity resolution. New topics are `proposed`; a doubtful merge is a `same-as` link. `Worker:Lanes` now defaults to `default,media,knowledge`; the installer and `squirrel-update` set it and `Knowledge__Owner` in the worker env.

### Fixed

- Security (SEC-12-05, D82): yt-dlp, ffmpeg and whisper run as the new user `squirrel-media`, and Claude Code as `squirrel-claude`, through `doas`. They can no longer read `worker.env` or the worker's environment (the database connection string). The Claude token moves to `/etc/squirrel/claude.env`. Owner action: run `pct exec <ctid> -- bash /usr/local/lib/squirrel/squirrel-install.sh` once after the update to create the users and move the token.
- Security (SEC-12-03/04/06): a valid `/mcp` token is never rate limited, `squirrel-ytdlp-update` and `squirrel-media-selftest` run downloaded binaries as `squirrel-worker`, and only Save or an edit of the note field marks a share as seen.
- Child users and the other security lows from the code review (SEC-12-02, #326, #327).
- The x64 whisper build runs on CPUs without BMI2 or LZCNT, such as the Ivy Bridge guest host. Media stays off by default (#337).
- Pipeline and API fixes from the code review (#321).
- PWA mock and UI fixes (#322).
- The deploy tests run in CI and on release (#323, #347).

### Changed

- Internal: the PostgreSQL model no longer maps the old jsonb steps column. The column stays until a later release (#23 step 4a).

## [0.12.1] - 2026-12-05

Do not install v0.12.0. Its update from v0.11.0 can leave the guest without database connections. Update from v0.11.0 straight to v0.12.1. Owner action: none. If a guest is already stuck after v0.12.0, run `rc-service postgresql restart`, then `squirrel-update`.

### Fixed

- The worker gives up on a page after 30 s of parsing, or when the HTML is nested deeper than 256 levels. The step fails with `needs-extractor` (`extract-timeout` or `extract-too-deep`), so one hostile page cannot stall the worker (SEC-12-01, #325).
- The sweep no longer stops for every item when the queue holds a job in a lane the worker does not serve. A rollback below 0.12 leaves YouTube items queued until the next update (they are not lost) (#320).
- The update from v0.11.0 upgraded Alpine (and `icu-libs`, `postgresql18`) but kept the old PostgreSQL process running. It lost its ICU data and refused every new connection, so the migration failed. The update and the nightly `squirrel-os-upgrade` now restart PostgreSQL after such a package change, then reindex and refresh the collation version of every database that differs from the OS (#318, D70).
- The update from v0.11.0 did not install the media tools (ffmpeg, quickjs, gnupg, yt-dlp and its nightly cron file), because the old update never calls `media`. `squirrel.sh runtime` now installs them too (#318).

### Changed

- MCP results also mark step error texts, suggested tags and every text inside step results as untrusted data (#312, D69).

### Added

- Internal, off by default: YouTube metadata and transcript handlers (captions first, local whisper.cpp as fallback) behind `YouTube:Enabled`. A later release turns them on. The update writes the yt-dlp path into the worker settings (#293, #294, D71-D77).
- README section "Connect Claude Code (MCP)": create a token, register the server, and the limits (read-only, 90-day expiry, what `q` covers, prompt-injection risk) (#277).

## [0.12.0] - 2026-12-05

This release adds access tokens and a read-only MCP endpoint, makes search match summaries and tags, and moves the guest to Alpine 3.25. The update also installs the media tools. It takes longer than usual because it upgrades the guest OS. Owner action: none. The update runs the new database migration (`access_tokens` table) and the Alpine upgrade by itself.

### Added

- Personal access tokens in the account menu: create one, copy it once, revoke it later. A token is read-only and valid for 90 days (#274, D68).
- A read-only MCP endpoint `/mcp` for Claude Code and other MCP clients, signed in with an access token. Add it to Claude Code with `claude mcp add --transport http squirrel https://<your-host>/mcp --header "Authorization: Bearer <token>"` (#275, D67, D69). Results mark the saved-page fields (title, display title, note, summary, text) as untrusted data, so a connected Claude session treats them as data (#276, D69).

### Changed

- Search also matches the summary and the tags (#278).
- Your share note now shapes the summary and the tag suggestions (#308, D79).
- The guest gets yt-dlp, ffmpeg, quickjs and a whisper.cpp binary for the coming YouTube support, with a nightly signed yt-dlp update. New commands: `squirrel-ytdlp-update` and `squirrel-media-selftest`. The update installs them (#292, D73, D74).
- Guests move to Alpine 3.25 during the update. Alpine 3.23 and 3.24 community packages no longer get security updates. The update upgrades the guest OS in place, one release at a time, and keeps PostgreSQL 18 (#289, D70).
- Internal: YouTube items go to their own queue lane `media`. The YouTube adapter itself is not in this release (#295, D77).
- Internal: the old jsonb steps column is no longer written. The column stays until a later release (#23 step 3 of 4).
- Internal: CI skips docs-only PRs, and the PostgreSQL suite runs in local verify (#302, D78).
- Internal: new knowledge tables (topics, entities, claims, links) for the coming knowledge graph. They are not used yet, and the update creates them by itself (#310, D80).

## [0.11.0] - 2026-12-05

This release closes two gaps in the IPv6 fence and stops showing Retry on a quota-blocked card.

### Changed

- The worker fetches over IPv4 only, and a firewall rule rejects all IPv6 output of the worker user. This closes two gaps in the IPv6 fence. A site that has only an IPv6 address fails the step with `no-ipv4-address` (security review S2, DESIGN.md D66, #264).
- A quota-blocked card no longer shows Retry. The worker retries by itself (#268).
- Internal: the worker reads step history from the step store, not from the old jsonb column. No schema change (#23 step 2 of 3, #265).

## [0.10.1] - 2026-12-05

This release shows why an item stopped and polishes the list at phone width.

### Added

- List items and `GET /api/captures/{id}` carry `problem` (the step and a short message) for an item that stopped (capture contract v5, D65, #255).

### Changed

- A failed or blocked card shows why it stopped, for example "fetch: the page answered 403", in the warn colour above Retry (#256).

### Fixed

- An item without a title shows its short link once, without `https://`, and long links no longer break inside a word (#254).
- At phone width the search placeholder fits next to Filters, queued cards use the small squirrel, and filter tags have no `#` (#257).

## [0.10.0] - 2026-12-05

This release gives the list a desktop layout with a filter pane and a card grid, and adds checkbox filters with counts.

### Added

- On a wide screen the list shows a filter pane on the left and the links as a card grid. The pane folds away with one button (#240).
- `GET /api/captures/counts` returns the total and a count per status and per source (capture contract v4, #236).

### Changed

- The list filter accepts several `status` and `sourceType` values (capture contract v4, D64, #234, #235).
- List cards match the design: links show host and path, tag pills have no `#`, a queued item shows four empty segments and "Queued… got it, next in line.", and a problem item shows its help text and Retry (#237).
- The header has an account menu, the Filters button is next to the search box, and the list shows "Saved · N links" with the server total (#238).
- The filters are checkbox groups with a count for each value. Several statuses or sources can be on at once (#239).
- A new version is used at once when the app opens and you have not touched it yet. After that, an "Update ready" bar asks first (D44, #241).

## [0.9.0] - 2026-12-04

This release makes the list rows compact and moves the list filters behind a Filters button.

### Changed

- List rows are compact. Each row shows the source and status chips with the date on top, then the title, a small link, the summary, and small tag pills. Running rows show the squirrel next to the step label, the segmented bar and the voice line (#228, #229).
- The row actions (Edit, Details, Reprocess, Archive, Delete) are in one menu for each row. Failed and blocked rows show a Retry button (#228).
- Status, Source, Show, "Untagged only" and the tag filter are behind a "Filters" button that shows how many filters are active. The search box stays visible (#229).

## [0.8.0] - 2026-12-04

This release adds a squirrel to the app and replaces the step progress bar with a segmented bar.

### Added

- A squirrel on running and problem rows, with a voice line: Holding while queued, Burying while processing, Stuck on failed or blocked items. A short Stashed moment shows when a run settles live (#214).
- The squirrel on the welcome and share pages (#215).
- Self-hosted Fraunces font for the wordmark and the voice lines (#212).

### Changed

- The step progress bar is a segmented bar, one segment for each pipeline step, and the current step pulses (#214).
- Reduced motion stops every animation.

## [0.7.0] - 2026-12-04

This release gives every item a descriptive title, restyles the step progress bar, and adds colour tones and rounder shapes to the app.

### Changed

- The title of an item is now a descriptive title that Claude writes in the summary step (D62). A confirmed GitHub link title still wins (D60).
- The step progress bar uses the app colours and the pill shape, in light and dark (#207).
- Status badges use colour tones (info, ok, attention, danger), and buttons and cards have rounder corners (#211).
- **Owner action:** items saved before this release keep their old title. To get the new title, reprocess each item from the "summarise" step.

## [0.6.0] - 2026-12-04

This release adds a step progress bar to the PWA list and fixes the findings of the code review and the security review.

### Added

- Items have a `progress` field: the step that runs now (D61).
- `GET /api/live` (self-hosted host): a WebSocket that pushes the progress of running items (`progress` and `settled` messages, docs/capture-contract.md).
- The PWA list shows a step progress bar on every running item.
- **Owner action:** the reverse proxy must pass WebSocket upgrades for `/api/live`. In the nginx sample, add the `map $http_upgrade $connection_upgrade` block and, in `location /`, `proxy_http_version 1.1`, `proxy_set_header Upgrade $http_upgrade` and `proxy_set_header Connection $connection_upgrade` (README.md, deploy/proxmox/README.md). In Nginx Proxy Manager, turn on the "Websockets Support" switch of the proxy host. Without it, the list falls back to polling and the progress bar updates more slowly.

### Changed

- CI, mutation tests and test-only changes (#98, #159, #179, #181) do not change how Squirrel works.

### Fixed

- A note that you save while the PWA syncs the item is kept and sent after the sync (#172).
- A summary or title no longer cuts a character in two at the end of a text (#173).
- The PWA list refresh updates the heading and links, ignores older list answers, and keeps new items when it syncs (#174).
- The pipeline handles three edge cases in the runner and the fetch step (#175).
- The Claude CLI output read has a time limit after the process exits, so a stuck read no longer blocks the worker (#176).
- The links step asks GitHub for at most 2 repositories from a caption (#177).
- The extension treats 413 and 415 as a rejected capture and shows rejected captures that wait to be sent (#178).
- `squirrel-update`, `squirrel-rollback` and `squirrel-os-upgrade`: a service that fails to restart no longer ends the script. The health gate decides, and a failed gate in `squirrel-update` switches back to the old release (#171).
- `squirrel-update` installs the scripts and services of the new release with the new release's own file list (`squirrel.sh tools <release-dir>`) (#171).
- The health gate needs a worker beat in a later second than the restart. A beat from the same second no longer passes (#171).
- Updates from 0.4.1 or older run the old script, which cannot install the new file list. Before such an update to 0.5.0 or later, copy `squirrel-onlink6.sh` from the release to `/usr/local/lib/squirrel/` (mode 0755). The 0.4.1 script did not copy it, and the 0.5.0 worker service needs it.

### Security

- A shared page is saved only after a trusted input in the PWA. A web page can no longer plant a capture through the share target (S1, #170).
- The Azure host applies the origin and content-type checks on data changes through `/api` (S3, #180).

## [0.5.0] - 2026-12-03

This release gives items a better title, fixes the review findings on the worker and the PWA, and hardens the installer.

### Added

- Items get a `displayTitle` from the worker, and the PWA shows it in the list (D60).
- Tag chips are 44 px high, and an Undo toast shows after you tap a suggested tag.
- The PWA offers Copy link and asks for confirmation before it removes a rejected share.
- The PWA list says that no items match when a filter finds nothing (#125). The status filter includes `processed`.
- The PWA shell pages have a dark `theme-color`.

### Changed

- The `/health` report is cached for 5 seconds (#123).
- The list page reads the step history of all items in one query (#113).
- CI tests on PostgreSQL 18, the version the installer uses (#119).

### Fixed

- A run from the links step keeps the summarised item (#102). The links step never fails the item, and the summary is stored before the links.
- Links stay when GitHub fails on a reprocess (#115). GitHub retries only on 403 rate limit, 429 and 5xx (422 is empty, 401 is rejected).
- A repository name in a caption loses trailing punctuation (#114).
- The login-page rule applies only after a redirect (#117). The page title sits inside per-run nonce markers (#118).
- The PWA rejects a share on 413 and 415 instead of a retry (#116).
- The PWA Reprocess button is disabled while a job is pending, and it looks disabled.
- A tapped suggestion keeps your other tag edits.
- The live refresh in the PWA rotates its batch, so later items refresh too (#112).
- The extension logs in through the host's provider list, uses one capture id per popup, and shows a clear message for a forbidden origin.
- A store error during a run no longer leaks the job lease (#99).
- The service worker shell includes `watch.js` and `suggestions.js`.
- `squirrel-update` and the installer now pass the health gate only when the worker wrote a heartbeat after the restart. A new release whose worker fails at start no longer passes with the old worker's heartbeat (#103).

### Security

- The database password no longer appears in process arguments (#104).
- The worker cannot reach on-link IPv6 prefixes (#110).

## [0.4.1] - 2026-12-02

This release fixes GitHub links on Instagram items: they now work with real captions.

### Fixed

- Instagram items now get a GitHub link when the caption names a repository in the way real captions do (D59).

## [0.4.0] - 2026-12-02

This release adds GitHub links and tag suggestions to Instagram items, and the list updates by itself.

### Added

- Instagram items get GitHub links: a repository named in the caption is confirmed by the GitHub API; a search match for a named project and author is shown as a guess (D59). Optional `GitHub:Token` setting.
- Suggested tags show as chips on an item. Tap a chip to add the tag. The chips cover existing tags and new ones (D39).

### Changed

- A list item in the PWA updates by itself when its processing finishes. You do not need to reload the list.

## [0.3.0] - 2026-12-02

This release adds the Instagram caption as the item text, so an Instagram share gets a summary.

### Added

- Instagram shares now get a summary: the post caption is the extracted text (D58).
- Research notes on how Android browsers install the PWA and offer the share target, in docs/research/.

## [0.2.0] - 2026-12-02

This release fixes the installer on a real Proxmox host (the backup step) and adds status details to the PWA list.

### Added

- A `linux-musl-arm64` server tarball next to the `linux-musl-x64` one, each with a `.sha256` and a `.sigstore.json`.
  The installer, `squirrel-update` and `ct/squirrel.sh` pick the release and the Alpine template for the host architecture.
- The extract step reads structured page metadata (JSON-LD and article meta tags) into its result.
- The PWA list has a reprocess button and shows the details of each step.
- The PWA list explains the statuses needs-extractor, blocked-auth and blocked-quota with badges and a filter.
- A welcome page with one sign-in button per login provider of the host ("Sign in with GitHub", "Sign in with Microsoft") when nobody is signed in,
  and `GET /.auth/providers` on the self-hosted web host, which lists those providers.
- A test that installs the v0.1.0 release and updates it to a build of this tree.
- Options notes for future features (capture clients, local development, extractors, harvesting, behaviours and others) in docs/research/.

### Changed

- `squirrel-update` installs the .NET runtime that the new release needs before it runs the migrations. `squirrel.sh runtime`
  is now the one place that names the runtime package. The installer, `squirrel-os-upgrade` and the CI checks use it too.
- Tags use the EF Core `PrimitiveCollection` mapping, so the tag filter stays on the server in a later EF Core version.
- Microsoft.IdentityModel.Validators 8.25.0. Squirrel stays on .NET 10: every other package is on its newest 10.x version.

### Fixed

- The login link went to `/.auth/login/aad` on a host with only GitHub configured, and returned 404. The PWA now links to the providers of the host.
- The installer failed at the backup step on a real Proxmox host: the squirrel helpers now run by full path under `pct exec`.
- `squirrel-os-upgrade` failed after a night with a changed package: OpenRC restarted `squirrel-web` and `squirrel-worker`
  together with PostgreSQL, and the second restart failed ("Call to flock failed", "stopped by something else").
  It now stops both services before it restarts PostgreSQL, and starts them after it, and waits for a healthy worker at the end.
- A page with JSON-LD that has duplicate keys no longer breaks the extract step. The extractor skips that JSON-LD.
- Keyboard focus stays on the list action after you use it, and the details toggle has `aria-expanded`.

## [0.1.0] - 2026-11-30

The first public release. It holds the capture path, the processing pipeline and the self-hosted installer for Proxmox VE.

### Added

- Capture from Android: the Squirrel PWA is a share target. Share a link from any app, add a note and tags, and save.
  The PWA stores every share on the phone first and sends it when the server answers, so a share is not lost offline.
- The PWA list: search in note, title and URL. Filter by tags (AND) or show untagged items. Edit the note and tags, archive and delete.
- Tags: flat tags with suggestions (recent, frequent, same site) as tap-to-add chips. Tags never block a save.
- Browser extension for Chrome and Edge (Manifest V3), also for Firefox 140 or later. It saves the current page with its title,
  description and image, tags and a note (Alt+Shift+S). It keeps a capture while you are logged out and sends it after the login.
  The release zip has a stable Chrome/Edge id: `meggmfccnnkhiioojonkdoehhjmikmfl`.
- Self-hosted web host (ASP.NET Core, .NET 10): Microsoft and GitHub login, an allow-list of immutable user ids, and the PWA.
- PostgreSQL store and queue with EF Core migrations. The release has a migration bundle, and an update runs it.
- Pipeline worker: fetch (one GET with an honest user agent), extract (Readability), and a summary with up to 5 tag suggestions
  from Claude Code with your own Claude subscription token. Tag suggestions use only existing tags and are not applied.
- Item status: `needs-extractor` (the page has too little text, for example Instagram or YouTube), `blocked-auth` (no or expired
  Claude token), `blocked-quota` (Claude usage limit: the job waits and does not count as a failure), `failed` and `processed`.
- Step history per item, `GET /api/captures/{id}` for the details, and `POST /api/captures/{id}/reprocess` to run steps again.
- `/health` with the store, queue, migrations, worker heartbeat and disk. The public answer shows the status only.
- Proxmox VE installer: one command on the host creates an unprivileged Alpine LXC, installs Squirrel and asks for the config.
  In the LXC: `squirrel-update`, `squirrel-rollback`, `squirrel-status` and `squirrel-backup`. A nightly `pg_dump` and a nightly
  OS update run in the LXC. The host script offers a daily vzdump job.
- Release files: the server tarball and the extension zip, each with a `.sha256` checksum and a `.sigstore.json` build provenance attestation.

### Security

- The installer and `squirrel-update` check every release before it runs: the checksum, the version, and the build provenance with
  `cosign` against this repository's release workflow at the release tag. The Proxmox host needs no GitHub CLI and no token.
- The worker fetches only public addresses and checks every redirect. In the LXC, nftables also blocks outbound traffic to private addresses.
- Data changes through `/api` need the app origin or a listed extension origin, and a JSON content type. Logout is a POST.
- The server checks the caller before it reads a request body and limits the body to 1 MiB.
- Security headers: a strict Content Security Policy, `frame-ancestors 'none'`, `nosniff` and `Referrer-Policy: same-origin`.
- Separate service users for the web host and the worker. Only the worker can read the Claude token.
  The services use a database role with data access only. A separate owner role runs the migrations.
- No SSH server in the LXC. PostgreSQL listens on localhost only. Claude Code runs without tools, settings files or MCP servers.


### Install and update

Install on the Proxmox VE host, as root (`deploy/proxmox/README.md`):

```bash
TAG=v0.1.0
bash -c "$(curl -fsSL https://raw.githubusercontent.com/droosma/squirrel/$TAG/deploy/proxmox/ct/squirrel.sh)" _ --version "$TAG"
```

Before you start, create the Microsoft or GitHub OAuth app, know the nginx IP address, and create a Claude token with `claude setup-token`.

Update in the LXC (`pct enter <ctid>`): `squirrel-update` installs the latest release. `squirrel-rollback` goes back one release.

Browser extension: download `squirrel-extension-0.1.0.zip`, check it with its `.sha256`, unzip it, and load the folder with
**Load unpacked** in `chrome://extensions` or `edge://extensions` (`extension/README.md`).

[Unreleased]: https://github.com/droosma/squirrel/compare/v0.18.0...HEAD
[0.18.0]: https://github.com/droosma/squirrel/compare/v0.17.0...v0.18.0
[0.17.0]: https://github.com/droosma/squirrel/compare/v0.16.3...v0.17.0
[0.16.3]: https://github.com/droosma/squirrel/compare/v0.16.2...v0.16.3
[0.16.2]: https://github.com/droosma/squirrel/compare/v0.16.1...v0.16.2
[0.16.1]: https://github.com/droosma/squirrel/compare/v0.16.0...v0.16.1
[0.16.0]: https://github.com/droosma/squirrel/compare/v0.15.0...v0.16.0
[0.15.0]: https://github.com/droosma/squirrel/compare/v0.14.0...v0.15.0
[0.14.0]: https://github.com/droosma/squirrel/compare/v0.13.0...v0.14.0
[0.13.0]: https://github.com/droosma/squirrel/compare/v0.12.1...v0.13.0
[0.12.1]: https://github.com/droosma/squirrel/compare/v0.12.0...v0.12.1
[0.12.0]: https://github.com/droosma/squirrel/compare/v0.11.0...v0.12.0
[0.11.0]: https://github.com/droosma/squirrel/compare/v0.10.1...v0.11.0
[0.10.1]: https://github.com/droosma/squirrel/compare/v0.10.0...v0.10.1
[0.10.0]: https://github.com/droosma/squirrel/compare/v0.9.0...v0.10.0
[0.9.0]: https://github.com/droosma/squirrel/compare/v0.8.0...v0.9.0
[0.8.0]: https://github.com/droosma/squirrel/compare/v0.7.0...v0.8.0
[0.7.0]: https://github.com/droosma/squirrel/compare/v0.6.0...v0.7.0
[0.6.0]: https://github.com/droosma/squirrel/compare/v0.5.0...v0.6.0
[0.5.0]: https://github.com/droosma/squirrel/compare/v0.4.1...v0.5.0
[0.4.1]: https://github.com/droosma/squirrel/compare/v0.4.0...v0.4.1
[0.4.0]: https://github.com/droosma/squirrel/compare/v0.3.0...v0.4.0
[0.3.0]: https://github.com/droosma/squirrel/compare/v0.2.0...v0.3.0
[0.2.0]: https://github.com/droosma/squirrel/compare/v0.1.0...v0.2.0
[0.1.0]: https://github.com/droosma/squirrel/releases/tag/v0.1.0
