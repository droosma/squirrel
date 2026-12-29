# Squirrel

Capture links from your phone into a personal store for later processing.
Website: https://droosma.github.io/squirrel/
See [DESIGN.md](DESIGN.md) and [docs/capture-contract.md](docs/capture-contract.md).
To change what Squirrel takes from a link, read [docs/extraction.md](docs/extraction.md).

## Run locally

Two hosts serve the same API and PWA (DESIGN.md D24, D25):

- `src/Squirrel.Api.Web`: ASP.NET Core, for the self-hosted target. It needs only the .NET SDK.
- `src/Squirrel.Api`: Azure Functions behind the SWA CLI, for the Azure target (parked).

Tests: `dotnet test Squirrel.slnx` and `cd web && npm test`. The adapter tests need Docker: Testcontainers starts Postgres, the Cosmos DB emulator and Azurite.
Every store and queue adapter runs the shared suite (`CaptureStoreContract`, `ContentStoreContract`, `ProcessingQueueContract` in `tests/Squirrel.Adapters.Tests`).
Without the Azure emulators: `dotnet test Squirrel.slnx --filter "Backend!=AzureEmulators"`.

PWA install check: run it after every change to the web host or to `web/`.
It starts the built web host with the in-memory store on a free port and checks in headless Edge or Chrome:
no installability errors, the service worker activates, the whole precache list is cached, and the manifest has the share target.
It also checks app updates (see "PWA updates").

```powershell
dotnet build src/Squirrel.Api.Web   # on Windows, a running host locks the build output: build before you start it
cd web; npm run check:install
```

### PWA updates

The web host computes a SHA-256 over every file in the PWA root at startup and serves `/sw.js` with that version in place of `__SQUIRREL_VERSION__` (DESIGN.md D44).
Any change to a file in `web/` makes `sw.js` different, so the browser installs a new service worker. **Restart the host after you change `web/`.**
`curl http://localhost:5080/version.json` shows the version. The cache is `squirrel-<version>`. Static files have `Cache-Control: no-cache`.

- The pictures in `web/art/<number>/` stay cached through app updates (see "Art").
- The page checks for an update when it opens, when it becomes visible again and every hour while visible.
- A new version activates and reloads the page at once when it is ready within about 2 s of the page load and you did not touch the page yet.
  Otherwise it activates when you switch away from the app (the page becomes hidden). There is no prompt.
- The note page and the list's edit form save a draft to IndexedDB while you type, so a reload does not lose input. Save or Cancel clears the draft.
- Shares that wait on the device (IndexedDB) survive every update.
- A host that serves `sw.js` as a plain file (the SWA target, the E2E mock) leaves the placeholder: the version is `dev`,
  the cache is `squirrel-dev`, and all files go to the network first, with the cache as the offline fallback.

Check against the real host: `npm run check:install` also runs `e2e/update.host.mjs` (install, offline share, deploy, path A, path B, drafts).
On Windows, a running host locks `bin/Debug`: build with `dotnet build src/Squirrel.Api.Web -c Release` and set
`SQUIRREL_HOST_DLL` to `src/Squirrel.Api.Web/bin/Release/net10.0/Squirrel.Api.Web.dll`.

### Art

The squirrel and the forest scenes are 3D renders. Their Blender sources, and the commands that make the pictures again, are in [docs/design/art](docs/design/art/README.md).

The service worker keeps the pictures of `web/art/<number>/` in a cache of their own, `squirrel-art-<number>`: cache first, filled on first use, kept through app updates.
The cache never looks for a newer file. A changed picture therefore needs a new folder number, and the same number in `ART_NUMBER` in `web/lib/art-cache.js`.
The next version of the service worker deletes the cache of the old number.

### Web host (self-hosted target)

```powershell
dotnet run --project src/Squirrel.Api.Web   # http://localhost:5080, environment Development
```

Development settings (`src/Squirrel.Api.Web/appsettings.Development.json`):

- The PWA comes from the repo folder `web/` (`Web:Root`). Open http://localhost:5080.
- Store and queue are in memory (`Store:Provider` and `Queue:Provider` = `InMemory`). Data is lost when the host stops.
- Fake login is on (`Auth:FakeLogin:Enabled`), like the SWA CLI emulator. `/.auth/login/aad` logs you in as `aad:dev-user` without OAuth.
  Add `?userId=<id>&userDetails=<name>` to log in as another user, for example to see a 403.
  The host does not start when fake login is on outside the Development environment, or in a Release build (the fake login is compiled out).
  A publish does not contain `appsettings.Development.json`.
- The allow-list is `aad:dev-user`.

Check with curl:

```bash
curl -i -X POST http://localhost:5080/api/captures -d '{}'               # 401, no Location header
curl -c jar.txt http://localhost:5080/.auth/login/aad                    # fake login, sets the cookie
curl -b jar.txt http://localhost:5080/.auth/me                           # {"clientPrincipal":{...}}
curl -b jar.txt -X POST http://localhost:5080/api/captures -H 'content-type: application/json' \
  -d '{"schemaVersion":1,"id":"3f2b8c1e-7d4a-4e5b-9c6d-0a1b2c3d4e5f","text":"https://example.com","capturedAt":"2026-11-28T10:00:00Z","client":"curl/1"}'   # 201
curl -b jar.txt http://localhost:5080/api/captures                       # the list
curl http://localhost:5080/health                                        # store, queue, disk; Postgres: migrations, queue depth, worker (details only from localhost or for an allowed user)
curl -b jar.txt -X POST http://localhost:5080/.auth/logout               # log out (GET shows a page with a logout button)
```

Contract v2 endpoints (`docs/capture-contract.md`). POST also takes `schemaVersion` 2 with `tags`, and still takes v1 bodies.

```bash
curl -b jar.txt -X PATCH http://localhost:5080/api/captures/<id> -H 'content-type: application/json' \
  -d '{"note":"later","tags":["rust"],"archived":true}'                   # 200, the item after the change
curl -b jar.txt -X DELETE http://localhost:5080/api/captures/<id>        # 204, then 404
curl -b jar.txt 'http://localhost:5080/api/captures?q=rust&tag=a&tag=b&archived=all'   # also untagged=true
curl -b jar.txt http://localhost:5080/api/tags                           # tags with counts per host
```

### Web host on PostgreSQL

```powershell
./scripts/setup-local.ps1                                            # also starts Postgres (127.0.0.1:5433) and applies the migrations
dotnet run --project src/Squirrel.Api.Web --launch-profile postgres  # Store, queue and cookie keys in Postgres
```

The `postgres` launch profile sets `Store__Provider` and `Queue__Provider` to `Postgres` and `Postgres__ConnectionString` to the local container
(database, user and password `squirrel`, local only). The data and the login survive a restart of the host.
Look at the tables with `docker exec -it squirrel-postgres psql -U squirrel`.

The host does not change the schema. Apply migrations with `dotnet ef database update --project src/Squirrel.Adapters --connection "<connection string>"`,
or with the migration bundle that CI builds (artifact `efbundle-linux-x64`): `./efbundle --connection "<connection string>"`.
The bundle is framework-dependent: it needs the .NET 10 runtime (Ubuntu 24.04: `apt install aspnetcore-runtime-10.0`).
To add a migration: `dotnet ef migrations add <Name> --project src/Squirrel.Adapters --output-dir Postgres/Migrations`. Follow the expand/contract rule in `CLAUDE.md`.

To use the Azure emulators instead of memory, set `Store:Provider` = `Cosmos` and `Queue:Provider` = `StorageQueue`, plus the `Cosmos:*` and `Storage:*` keys below.

### Pipeline worker

The worker (`src/Squirrel.Worker`, DESIGN.md D5, D45, D46) takes jobs from the queue, fetches the page, extracts the text and writes a summary with the Claude Code CLI.
It uses the same `Store`, `Queue` and `Postgres` keys as the web host. Start it next to the web host:

```powershell
dotnet run --project src/Squirrel.Worker --launch-profile postgres   # needs the migrations of the same release
```

On this PC the worker runs the logged-in `claude` CLI of the user (check with `claude -p "hi"`). On the LXC it uses `CLAUDE_CODE_OAUTH_TOKEN` (D12), or the token that an admin saved in the app (see "Stored settings and precedence").
Each step result goes into the step history (`docs/pipeline-contract.md`); `GET /api/captures/{id}` shows the latest per step. Queue a run again with `POST /api/captures/{id}/reprocess`
(body `{"fromStep":"extract"}` keeps the stored page, `{"fromStep":"summarise"}` the stored text). On Windows a running worker locks `bin/Debug`: build with `-c Release` while it runs.

| Key | Meaning |
|---|---|
| `Worker:Lanes` | The lanes the worker claims from, comma-separated, in priority order. Default `ask,default,media,knowledge`: `ask` answers questions and research chats (see "Ask" and "Research"), `default` is the pipeline run of most items, `media` of videos, podcasts and reels, `knowledge` the knowledge jobs and research runs. Exactly the previous default `default,media,knowledge` is read as the new one. |
| `Worker:Lease`, `Worker:MaxAttempts` | Job lease (default 10 min) and runs per job (default 5). Then the job is poisoned and the item is `failed`. |
| `Worker:RetryBaseDelay`, `Worker:RetryMaxDelay` | Back-off after a transient error: 30 s, doubled per attempt, at most 30 min. |
| `Worker:PollInterval`, `Worker:SweepInterval`, `Worker:StuckAfter` | Empty-queue wait (5 s); the sweep (every 10 min) queues items that stay in `captured` longer than 10 min. |
| `Fetch:Timeout`, `Fetch:MaxBytes`, `Fetch:MaxRedirects`, `Fetch:MinInterval` | 20 s for the whole fetch (redirects and body), 5 MB, 5 redirects, 2 s between requests. |
| `Fetch:AllowPrivateAddresses` | Development only (default `false`). The fetch connects only to public addresses: a URL or redirect to loopback, a private range, link-local (169.254.169.254) or another non-public address fails with `blocked-address`. |
| `Extract:MinTextLength` | Thin content limit (500 characters): less text gives `needs-extractor`. |
| `Claude:Path`, `Claude:Model`, `Claude:Timeout`, `Claude:MaxInputChars` | CLI command (`claude`), model (`sonnet`; empty = CLI default), 3 min, 60000 characters of page text. |

### Media (videos, podcasts, reels)

Media downloads audio and transcribes it (DESIGN.md D71–D77, D84–D86, D95). It is **off by default**.
With it on, a YouTube video gets its captions, or a transcript of the audio when there are none. Podcasts and Instagram reels get a transcript too.
These items run in lane `media`. There is one worker loop, so a long transcription makes every other item wait.

On the Proxmox guest, turn it on (or off with `SQUIRREL_MEDIA=off`) with a config re-run in the LXC, from the Proxmox host:

```bash
pct exec <ctid> -- env SQUIRREL_MEDIA=on bash /usr/local/lib/squirrel/squirrel-install.sh
```

This writes `Media__Enabled` and the whisper paths, and downloads the 466 MiB model. Then run `squirrel-media-selftest` in the LXC.
An admin can also turn media on or off on the Settings page, without a command (see "Stored settings and precedence"). The server then downloads the model by itself. Until the model is there, the worker processes pages without media. A saved media setting wins over `SQUIRREL_MEDIA`.
On the x64 canary (2 cores, 1536 MB, Intel i5-3210M) whisper `small` took 3216 s per audio hour and 889 MiB of RAM at its peak (#296).
On an arm64 test guest (2 cores, 1536 MB) it took 1896 s per audio hour and 810 MiB, and at least 526 MiB of the guest stayed available.
Check the free memory during a real transcription.
The other choice is Azure AI Speech (`SQUIRREL_AZURE_SPEECH_ENDPOINT` and `SQUIRREL_AZURE_SPEECH_KEY`, [deploy/proxmox/README.md](deploy/proxmox/README.md)); the audio then leaves the guest.

#### Limits

| Limit | Value | Over the limit |
|---|---|---|
| Duration | 90 minutes (`Media:MaxDurationMinutes`) | A YouTube video with captions still works. Without captions the item ends `needs-extractor` (`youtube-too-long`) |
| Downloaded audio | 200 MB (`Media:MaxAudioMegabytes`) | The audio is not transcribed. A YouTube item ends `needs-extractor` (`youtube-extractor-failed`) |
| Instagram reel | 180 s (fixed) | The caption-only result stays |
| Live or upcoming YouTube stream | not supported | `needs-extractor` (`youtube-live`) |

#### Config keys

On the guest the names are environment variables in `/etc/squirrel/worker.env`, with `__` for `:` (`Media__MaxDurationMinutes='60'`).
Restart with `systemctl restart squirrel-worker`. A config re-run of `squirrel-install.sh` writes `worker.env` again and **drops lines that you added by hand**.

| Key | Meaning (default) |
|---|---|
| `Media:Enabled` | Turns media on (`false`) |
| `Media:Screen` | With media on, reads the text that a video or photo post shows on the screen (`true`) |
| `Media:MaxDurationMinutes`, `Media:MaxAudioMegabytes` | See "Limits" (90, 200) |
| `Media:MetadataTimeout`, `Media:DownloadTimeout`, `Media:ConvertTimeout` | 60 s, 15 min, 10 min. Format `hh:mm:ss` |
| `Media:TranscriptionTimeoutFactor` | The transcription timeout is this factor times the audio duration (2) |
| `Media:YtDlpPath`, `Media:FfmpegPath`, `Media:WhisperPath` | The binaries (`yt-dlp`, `ffmpeg`, `whisper-cli`). The installer sets the yt-dlp and whisper paths |
| `Media:WhisperModelPath`, `Media:WhisperLanguage` | Model file (none; required for whisper), language code (`auto`) |
| `Media:TempRoot` | Parent of the per-run temp folders (empty: the system temp folder). Leave it empty on the guest: `TMPDIR` is `/var/lib/squirrel-exchange`, which the media child user can use |
| `Media:Transcriber` | `whisper` (default) or `azure-speech` |
| `Media:AzureSpeech:Endpoint`, `Media:AzureSpeech:Key`, `Media:AzureSpeech:Locales` | Your Azure AI Speech resource, for `azure-speech` (locales `en-US,nl-NL`) |
| `YouTube:Captions` | `manual-then-auto` (default), `manual` or `off` |
| `YouTube:CaptionLanguage` | Caption language (`en`) |

#### yt-dlp update and rollback

The nightly job installs the latest signed yt-dlp release (log: `/var/log/squirrel/ytdlp-update.log`).
To update now, run `squirrel-ytdlp-update` in the LXC.

When a new yt-dlp breaks videos, go back to the previous binary. Turn off the nightly job first, or it installs the latest release again:

```bash
chmod -x /etc/cron.daily/squirrel-ytdlp-update
mv /usr/local/lib/squirrel/ytdlp/yt-dlp.previous /usr/local/lib/squirrel/ytdlp/yt-dlp
su -s /bin/sh squirrel-worker -c '/usr/local/lib/squirrel/ytdlp/yt-dlp --version'
```

The worker needs no restart. Only one previous binary is kept.
A `squirrel-update` or a config re-run turns the nightly job on again and installs the latest release, so do the rollback again after it.
To go forward by hand, run `chmod +x /etc/cron.daily/squirrel-ytdlp-update` and `squirrel-ytdlp-update`.

### Functions host + SWA CLI (Azure target)

Needs Docker, the .NET SDK, Node.js, Azure Functions Core Tools and the Azure CLI (`az`, only to create the local queue).

```powershell
./scripts/setup-local.ps1   # Azurite + Cosmos DB emulator + Postgres in Docker, queues, database, migrations, local.settings.json
./scripts/run-local.ps1     # Functions host (7071) + SWA CLI (4280) in the background
./scripts/stop-local.ps1    # stop all of it; add -Remove to also delete the containers and their data
```

`scripts/package.json` pins `@azure/static-web-apps-cli` 2.1.0, the newest version (2026-11-29). `npm audit` reports advisories in its dependencies
(`adm-zip`, `tmp`, `glob`, `minimatch`), and the only "fix" is a downgrade to 1.1.3. This is accepted (SEC-10): the CLI is local development tooling
for the parked Azure flow (D47): it runs only on the developer PC and does not ship.

Open http://localhost:4280. The API allows only the users in `Auth__AllowedUsers` (local: `aad:dev-user`): open `/.auth/login/aad` and enter the user ID `dev-user` in the SWA CLI login form. No role is needed.
Logs are in `scripts/logs/`. Cosmos Data Explorer: http://localhost:1234.

## Web host configuration

Set secrets with environment variables (`__` between levels, for example `Auth__GitHub__ClientSecret`) or, in Development,
with user secrets: `dotnet user-secrets set "Auth:GitHub:ClientSecret" "<value>" --project src/Squirrel.Api.Web`. Never put a secret in a file in the repo.
An admin can save some of these values in the app, and a saved value wins (see "Stored settings and precedence").

| Key | Meaning |
|---|---|
| `Auth:AllowedUsers` | Comma-separated `provider:userId` entries (contract, "Allow-list"). It only fills an empty user table (contract, "First fill"): after that, the stored users decide who has access and a change of this setting does nothing. With an empty table, an empty setting denies everyone. On the Azure target the allow-list stays the access rule. See "Users and roles". |
| `Auth:Owner` | The instance owner, `provider:userId` in the format of the allow-list entries (D99). Items stored before item ownership (capture contract v8) have no owner and count as the instance owner's: only the instance owner sees them (D98). Falls back to `Knowledge:Owner` (D83); `Auth:Owner` wins when both are set. With neither set, items with no owner are visible to nobody and the host logs a warning at startup. The value names a login: after a merge or a removed login, the instance owner stays the user that the login points to (capture contract, "The instance owner"). |
| `Auth:Microsoft:Accounts` | `all` (default, also when empty) or `personal`: which accounts sign in with Microsoft. The same as "Supported account types" of the app. Another value stops the start. An admin can also set it on the Settings page. |
| `Auth:Microsoft:ClientId`, `Auth:Microsoft:ClientSecret` | Enables Microsoft login (`/.auth/login/aad`). Without both, the route returns 404. |
| `Auth:GitHub:ClientId`, `Auth:GitHub:ClientSecret` | Enables GitHub login (`/.auth/login/github`). Without both, the route returns 404. |
| `Auth:FakeLogin:Enabled` | Development and Debug builds only. The host refuses to start with `true` in any other environment or in a Release build. |
| `Auth:ExtensionOrigins` | Comma-separated origins of the browser extension that may save captures, for example `chrome-extension://meggmfccnnkhiioojonkdoehhjmikmfl,moz-extension://<uuid>`. The release extension always has the Chrome/Edge id `meggmfccnnkhiioojonkdoehhjmikmfl` (manifest `key`, `extension/README.md`); Firefox shows the internal UUID in `about:debugging`. Empty: the extension gets 403 `forbidden-origin`. |
| `Store:Provider` | `InMemory`, `Cosmos` (then `Cosmos:ConnectionString`, `Cosmos:ConnectionMode`, `Cosmos:DatabaseName`, `Cosmos:ContainerName`) or `Postgres` (then `Postgres:ConnectionString`). Required. |
| `Queue:Provider` | `InMemory`, `StorageQueue` (then `Storage:ConnectionString`, `Storage:QueueName`; poisoned messages go to `<QueueName>-poison`) or `Postgres` (then `Postgres:ConnectionString`). Required. |
| `Postgres:ConnectionString` | Npgsql connection string, for example `Host=localhost;Database=squirrel;Username=squirrel;Password=<secret>`. A secret. |
| `DataProtection:KeysPath` | Folder for the cookie encryption keys, when `Store:Provider` is not `Postgres` (with `Postgres` the keys are in the table `data_protection_keys`). Set one of the two, or every restart can end all logins. The keys are secrets. |
| `ReverseProxy:KnownProxies` | Array of proxy IP addresses (the nginx address), for example `ReverseProxy__KnownProxies__0=192.168.1.10`. Only these addresses may set `X-Forwarded-For/Proto/Host`. Empty: the host ignores forwarded headers. |
| `Settings:KeyFile` | The key file of the stored settings, 32 bytes. Default `/etc/squirrel/settings.key`. The web host and the worker must read the same file. Only with `Store:Provider` `Postgres`. The key is a secret. |
| `Web:Root` | The PWA folder, relative to the content root. Default `wwwroot` (a publish copies `web/` there). |
| `Health:MinimumFreeDiskMegabytes` | `/health` reports the disk as unhealthy below this free space on the root file system. Default `512`. |

Items belong to the user who captured them (contract v8, D97): every item route, the live socket and the MCP item tools answer in the caller's scope. A second user sees only their own captures and none of the items with no owner; an item id that is not theirs answers 404 `not-found`, the same body as an unknown id (docs/capture-contract.md).

### Users and roles

The self-hosted target stores its users. Only an `active` user has access; everyone else who is logged in gets 403.
A user has the role `user` or `admin`. A role gives no access to the items of another user.

At the first start, the host copies `Auth:AllowedUsers` into the empty user table. The instance owner (`Auth:Owner`, else `Knowledge:Owner`)
becomes `admin` when the list holds it, else the first entry does. All other entries become `user`.

Every user opens **Settings** in the account menu, behind the avatar at the top right (`/settings.html`). The page is two short lists of rows. Each row shows its state, and a tap opens it. **You** has **Sign-in** and, when the server has OneDrive, **Obsidian**. **This server** has **Version**, **People**, **Claude**, **Address**, **Audio and video** and **Backup and move**. A user without the admin role sees only **You**. A row that needs you, for example for a request, a missing token or an update, is marked and comes first.

**Sign-in.** The row **Sign-in** is the one place for signing in. It lists GitHub and Microsoft, each with your account or with one button for the next step. A user can have one login of each:

- **Connect account**: sign in with the other account. After that, both accounts open the same user. A user who is no admin sees only the providers that the server has an app for.
- **Set up**, for an admin, at a provider without an app: three steps set the app up first (see "Set up a login provider").
- **Change app** (admin): the client id and secret of the provider, the kind of accounts of a Microsoft app, and **Turn off**.
- **Bring together**: the account that you added is a user of its own here. This moves its links and its other data into your user. It cannot be undone. A blocked or declined user cannot be brought in.
- **Remove**: that account has no access any more and cannot ask for it. Your links stay. You cannot remove your only working login.

Nothing is joined on an email address or a name. The steps to move from one account to the other are in [deploy/proxmox/README.md](deploy/proxmox/README.md#move-from-github-to-microsoft).

An admin opens **Settings** in the account menu (`/settings.html`). The avatar and the menu entry show the number of open access requests. There the admin can, under **People**:

- Accept or decline an access request.
- Add a GitHub user by GitHub name. A Microsoft user cannot be added by name: that user logs in and asks for access.
- Turn the admin role on or off.
- Block or unblock a user. A blocked user loses access, also for their access tokens, and keeps their data.
- Delete a user. This also deletes everything that the user owns, and it cannot be undone. The instance owner cannot be deleted while items without an owner exist.

A person without access who logs in can press **Ask for access** on the start page. A person who has a user here already does not ask: that person signs in with the old account and adds the new one. A server with no admin takes no requests, and at most 100 requests can be open.
A declined person cannot ask again until an admin deletes them on the Settings page.

**The last admin:** the server always keeps at least one admin once it has one. It refuses to remove the role of the last admin, to block
that admin or to delete that admin, also when admins change their own row. A blocked admin does not count.

The routes are in [docs/capture-contract.md](docs/capture-contract.md), "Users and access".

**Settings:** the same page changes the public address, the apps of the login providers, the Claude Code token and the media settings (see "Stored settings and precedence").

The login cookie (`squirrel.auth`) is HttpOnly, Secure, SameSite=Lax, persistent, with a sliding expiry of 90 days.
Behind nginx, send the forwarded headers, so that the host builds `https://<host>/signin-...` callback URLs:

```nginx
proxy_set_header X-Forwarded-For   $proxy_add_x_forwarded_for;
proxy_set_header X-Forwarded-Proto $scheme;
proxy_set_header X-Forwarded-Host  $host;
```

`/api/live` is a WebSocket. The proxy must pass the upgrade, or the list falls back to polling. In nginx, add this in the http context and in `location /`
(full sample: deploy/proxmox/README.md). In Nginx Proxy Manager, turn on the "Websockets Support" switch of the proxy host.

```nginx
map $http_upgrade $connection_upgrade { default upgrade; '' close; }
# in location /:
proxy_http_version 1.1;
proxy_set_header Upgrade    $http_upgrade;
proxy_set_header Connection $connection_upgrade;
```

### Stored settings and precedence

On the self-hosted target with PostgreSQL, an admin can save these settings on the Settings page: the public address, the Microsoft and GitHub client id and secret (under **Sign-in**, see "Set up a login provider"),
the Claude Code token, media on or off, and the Azure AI Speech endpoint and key. The names, keys and checks are in [docs/capture-contract.md](docs/capture-contract.md), "Settings".

- **Precedence:** a saved value wins over every other source, environment variables included. Without a saved value, the server configuration counts. So after a save, a change of the same value in an env file has no effect.
- A field with a server value says "from the server". For the Claude token and the media settings, the web host cannot read the files of the worker: when it does not know whether there is a value, the page says that a value on the server counts.
- To go back to the server value, empty a field and press **Save**, or choose **Server setting** for media. An empty secret field changes nothing: to remove a saved secret, send `null` for its name with `PUT /api/settings`. The Azure Speech key is removed together with the endpoint.
- The web host and the worker restart after a save. The worker finishes its current job first, so a long media job delays the change for the worker.
- **Save** first checks the values: for the Claude token it checks only the format, and for a login provider it asks Microsoft or GitHub (see "Set up a login provider"). A wrong value is not saved. **Check** does the same test and saves nothing. When the provider does not answer, the page offers **Save anyway**. A save that would leave no working login is refused.
- The text about an empty field and about **Check** does not apply to a login provider. Its client ID cannot be empty, and its steps have no **Check** button. To remove its saved app, use **Turn off**.
- A secret is never shown again. The page shows "set", the date and, for a secret of at least 12 characters, its last 4 characters.
- The database holds the values encrypted with the key file (`Settings:KeyFile`). Without a usable key file, the server configuration counts and a save is refused. What this means for a restore: [deploy/proxmox/README.md](deploy/proxmox/README.md), "Backups".

### Edge settings (nginx and Cloudflare)

The host sets `Content-Security-Policy`, `X-Content-Type-Options`, `X-Frame-Options` and `Referrer-Policy` itself. Set these at the edge:

- HSTS in nginx, because nginx terminates TLS: `add_header Strict-Transport-Security "max-age=31536000" always;`
- A Cloudflare rate limiting rule on the hostname, for example: path starts with `/api/` or `/.auth/`, more than 60 requests per 1 minute per IP, action Block for 10 minutes. The host has no rate limit of its own.
- `/health` gives details (store and queue) only to a caller on loopback or a logged-in allowed user. Keep `ReverseProxy:KnownProxies` set to the nginx address, and do not run nginx on the same host without it, or every request looks like loopback.
- The host compares the browser `Origin` with its own scheme and host, so nginx must send `X-Forwarded-Proto` and `X-Forwarded-Host` (above).

### Find your user id

1. Log in at `https://<host>/.auth/login/aad` or `/.auth/login/github`.
2. Open `https://<host>/.auth/me` and copy `identityProvider` and `userId`.
3. Set `Auth__AllowedUsers` to `<identityProvider>:<userId>` and restart the host.

Step 3 works while the user table is empty. After that, an admin adds users on the Settings page (see "Users and roles"). When the table holds only a wrong id, delete its rows (`DELETE FROM users;` in the Squirrel database) before the restart.

Microsoft ids look like `aad:<tenant id>:<object id>` (`tid` and `oid` from the ID token). GitHub ids look like `github:12345678` (the numeric user id).

### Set up a login provider

On a running server, an admin does this in the app. Open **Settings**, **Sign-in**, and press **Set up** at Microsoft or GitHub. The page shows three steps:

1. In your app at the provider, add the address that the page shows (**Copy**). At Microsoft the type is **Web**. The link goes to the page of the provider.
2. Type the client ID.
3. Type the client secret. At Microsoft, copy the **Value**, not the **Secret ID**.

**Save and continue** checks the client id and secret, saves them, waits for the restart and goes to the provider to connect your account. The row then shows the name of that account. A sign-in that is older than 10 minutes asks you to sign in again first, at the button that you pressed; after that, choose **Connect account**. With Microsoft, Squirrel also asks this just after a normal sign-in, because Microsoft can sign you in without a question.

A provider with a saved app and no account of yours says **Ready. Your account is not connected yet.** and has **Connect account**.

- A wrong value is told at its step. The client id stays filled in; type the secret again.
- When the provider does not know the address, it shows an error. Go back, and check step 1.
- Squirrel does not ask which accounts a Microsoft app takes. The client id of the OneDrive app of this server gets personal accounts. Another app gets personal and work accounts. When Microsoft answers that the app is for the other kind, Squirrel changes it, says so and goes on once.

**Change app** at the provider changes the client id, the secret or the kind of accounts; **Save** stores them. It also has **Turn off**, which is refused when no admin could sign in then. An app that the files on the server give cannot be turned off here.

To register the app, see the next two parts. Before the first admin exists, the setup page takes the same values.

### Register the Microsoft (Entra) app

1. Open https://entra.microsoft.com → **App registrations** → **New registration**.
2. Name: `Squirrel`. Supported account types: choose who can sign in. Who gets access is a separate choice (see "Users and roles").

   | Supported account types at Microsoft | Who signs in | In Squirrel |
   |---|---|---|
   | **Accounts in any organizational directory and personal Microsoft accounts** | work, school and personal accounts | nothing to set (**Personal and work accounts**) |
   | **Personal Microsoft accounts only** | personal accounts | set `Auth__Microsoft__Accounts=personal`, or choose **Only personal accounts** on the setup page (the Settings page finds it out itself) |
3. Redirect URI: platform **Web**, `https://<host>/signin-oidc`.
   To test real login on your PC, also add `http://localhost:5080/signin-oidc` and turn off fake login.
4. **Certificates & secrets** → **New client secret**. Copy the value at once. Record its expiry date (at most 24 months, D37).
5. Copy the **Application (client) ID** from **Overview**.
6. Give Squirrel the client id and the secret value (see "Set up a login provider"), or configure `Auth__Microsoft__ClientId` and `Auth__Microsoft__ClientSecret`.

No API permissions or optional claims are necessary for sign-in: the ID token has `tid` and `oid` with the default `openid profile` scopes.

**One app for sign-in and OneDrive.** On your own server, the app that you registered for OneDrive can also do the sign-in ([deploy/proxmox/README.md](deploy/proxmox/README.md#onedrive)):

1. Open that app at https://entra.microsoft.com → **App registrations**.
2. **Authentication** → **Add a platform** → **Web**, with the redirect URI `https://<host>/signin-oidc`.
3. **Certificates & secrets** → **New client secret**. Copy the value and record its expiry date.
4. Under **Sign-in**, press **Set up** at Microsoft and give the client id and the secret. The OneDrive app of the Proxmox guide takes personal accounts only; Squirrel sets that by itself for the client id of this server.

Keep the public client flows and the Graph permissions of the app: OneDrive needs them.

### Register the GitHub OAuth app

1. Open https://github.com/settings/developers → **OAuth Apps** → **New OAuth App**.
2. Homepage URL: `https://<host>/`. Authorization callback URL: `https://<host>/signin-github`.
3. **Generate a new client secret** and copy it.
4. Give Squirrel the client id and the secret (see "Set up a login provider"), or configure `Auth__GitHub__ClientId` and `Auth__GitHub__ClientSecret`.

A GitHub OAuth app has one callback host. To test real GitHub login on your PC, register a second app with `http://localhost:5080/signin-github`.

## Deploy to Proxmox (self-hosted)

One command on the Proxmox host creates an Ubuntu 24.04 LXC and installs Squirrel in it. It only installs:

```bash
bash -c "$(curl -fsSL https://github.com/droosma/squirrel/releases/latest/download/squirrel-lxc.sh)"
```

To update later, run `update` inside the container (`pct enter <ctid>`).

It works from the first release after v0.18.0. The install menu, the defaults, updates, going back and v0.18.0 are in [deploy/proxmox/README.md](deploy/proxmox/README.md).

A menu shows the container with its defaults: press Enter to install it. The install then ends with a setup link. Open it from a computer
in the same subnet as the container. The page asks for the public address, a login (see "Register the Microsoft (Entra) app"
and "Register the GitHub OAuth app"), the Claude token and media, checks the address through nginx, and ends with the sign-in that makes you
the admin. You do not look up your user id. When no admin can sign in, run `squirrel-setup` on the server to open setup again
([deploy/proxmox/README.md](deploy/proxmox/README.md), "Setup in the browser").
The `release` workflow builds the release tarball (a tag `v*` publishes a GitHub release, see "Releases").

## Shared reels: found items and automatic tags

With a knowledge owner set (`Knowledge:Owner`, self-hosted target only), the worker saves what a shared post presents, as items of their own (DESIGN.md D133 to D138).

- A shared Instagram post or reel: its books and tools, the videos and repositories of its caption, and the article that it talks about.
- A shared YouTube video: its books and tools, the repositories in its description, and the article that it talks about.
- A tool that is only a guess makes no item. A book with a title and an author gets an item also without a sure address: the item then has a search address and no fetched page.

Such a found item belongs to the owner of the post, is in the list with a "found via" badge that opens the post, and has its own summary and tags.
It does not enter the reading queue; **Queue this** adds it. An item that you already have at the same address is used as it is and connected to the post.

**Automatic tags:** an item with things and a found item get tags without a tap: the names of the things and up to 3 suggested tags, after your own tags. A found book also gets the tag `book`.
This happens once for each item, so a tag that you remove stays away.

**Delete a found item** like any item: **Delete** in the list, or `DELETE /api/captures/<id>`. A new run of the post that it was found via does not make it again.
Deleting the post does not delete its found items. Another post that presents the same address can make the item again.

These worker settings limit the found items (on the guest `Found__Enabled` and so on, in `/etc/squirrel/worker.env`; a config re-run of `squirrel-install.sh` drops lines that you added by hand):

| Key | Meaning (default) |
|---|---|
| `Found:Enabled` | `false` makes no found item and no connection. Automatic tags still apply (`true`) |
| `Found:MaxPerItem` | The most items made for one post, over all its runs (20) |
| `Found:MaxPerDay` | The most items made per UTC day, counted in worker memory, so a restart starts again at 0 (100) |

An address that a limit skipped is tried again when the post is processed again.
The rules are in [docs/pipeline-contract.md](docs/pipeline-contract.md), "Found items".

## Learnings

A learning is one idea that your links teach (self-hosted target only, with a knowledge owner set, as for "Shared reels"). It has one sentence, the reason, and, when a page gives it, how to do it. All links that say the same make one learning, with the number of links. A reel about an article is not counted as a second source.

The page of a link lists what it teaches, the new ideas first. The page of a learning shows the sentence of each link. There you can tick **I do this now**, take a link out with **Not the same**, and answer **Same** or **Different** when Squirrel is not sure. **Topics** > **Learnings** lists all of them.

Web pages, arXiv papers, YouTube videos and podcast episodes give at most 12 learnings, Instagram posts and reels at most 5. GitHub repositories and Reddit posts give none. The same call also writes at most 8 **Facts and numbers** of a web page, paper, video or episode, which the page of the link shows under the learnings; it costs no extra call. The worker needs to serve the lane `knowledge` (`Worker:Lanes`). Each user has their own learnings.

### What goes to Claude

- To write the learnings of a link: its title, its source type and at most 80,000 characters of its page text.
- To find the ones that you have already: the new learnings and at most 80 of yours (sentence, reason and how).
- When Claude is in doubt about a pair, the two go to it once more.

Claude gets no tools, and the page text is marked as data.

### What counts against your Claude limit

- At most 3 calls for each link, after the summary: one to write the learnings, one to compare them, and one for the doubtful pairs. A link without learnings, or a first link with nothing to compare, takes one call.
- A reprocess of a link, or a new release that changes how learnings are written, makes the calls again.
- After a Claude usage limit, the link waits and the worker tries again later.

### Backfill

When a release changes what Squirrel takes from a link, links that you saved before get the new version by themselves, newest first, and only while no new link waits. This applies to the topics and claims, to the learnings and to each extra kind of information. A summary does not change by itself. The backfill takes at most `Knowledge:BackfillPerDay` links per UTC day (default 50, for all of these together) and stops for the day after a login failure or a usage limit. Settings shows how many links are left. Your tags, ticks, splits, notes and deleted links stay as they are. The count of the day is in worker memory, so a restart starts again at 0. See [docs/extraction.md](docs/extraction.md#choose-who-gets-it).

## Obsidian in OneDrive

Squirrel can write what you saved as linked notes to your OneDrive, to open in Obsidian (self-hosted target with PostgreSQL only). Each user connects their own personal Microsoft account: open **Settings**, then **Connect OneDrive** under **Obsidian**, and enter the code at Microsoft. The server needs a client id of a Microsoft app: a release carries one, and [deploy/proxmox/README.md](deploy/proxmox/README.md#onedrive) says how to use your own. The worker needs to serve the lane `knowledge` (`Worker:Lanes`).

### What it writes

| Folder | One note for |
|---|---|
| (top) `Squirrel.md` | The start page: what you hear most, the newest links, the topics |
| `Links` | Each link, archived ones too: its address, title, tags, your note, the summary, facts and quotes, and links to the related notes |
| `Learnings` | Each learning: why, how and who says it |
| `Topics` | Each topic with a link in it |
| `People` | Each creator |
| `Names` | Each other person, project or thing that joins two links |

Research and asks are not written. Only your own items are in your notes.

A change in Squirrel reaches the notes within about five minutes, and **Write now** starts at once. A new link can wait up to 15 minutes for its learnings. The first write of a large collection takes longer.

### Where

The notes are in the folder of Squirrel in your OneDrive, under `Apps`. Settings shows its name. Open that folder as a vault in Obsidian, or move it into your vault. Squirrel asks only for access to its own folder (`Files.ReadWrite.AppFolder`), so it cannot reach the rest of your OneDrive. Squirrel leaves a note that you move out of the folder as it is, and writes a new one when its content changes. The same holds for a note that you delete.

### What stays yours

- Each note has a line. What you write **below** it stays. What Squirrel writes above it is replaced at the next write, also your changes there. A tick in Obsidian does not reach Squirrel.
- Remove the line, and the note is yours: Squirrel does not change or delete it.
- You can rename a note, or move it inside the folder. Squirrel follows it.
- Your own files in the folder are not changed. A new note takes another name.
- When you delete a link, its note goes to the recycle bin of OneDrive. A note that you wrote in stays, with a line that says that Squirrel no longer has the link.
- **Disconnect** removes the key from the server and stops the writes. The notes stay.

Squirrel never reads a note to change its own data. The full rules are in [docs/vault-contract.md](docs/vault-contract.md).

## Reading queue

The reading queue holds your new items until you mark them done (self-hosted target only). Each user has their own queue.

- A new capture enters your queue. On the note page, turn off **Add to reading queue** to keep it out; a share that waits offline keeps your choice. The browser extension has no switch, so its captures always enter the queue.
- Items saved before the queue existed are not added. **Queue this** on an item in the list adds any of your items.
- The **Queue** link in the PWA header shows the number of unread items and opens `/queue.html`. An item shows there when its processing has ended, also when it ended with a problem status.
- Sort by newest or oldest first, and filter by topic or tag. On a wide screen, a click on a title shows the item next to the list.
- **Done** takes the item out of the queue and keeps the item. **Archive** archives the item and takes it out too; **Unarchive** does not put it back.
- An item can show a time estimate: the video or episode length, else the reading time of the page text. The worker sets it when processing ends, and an item that you add later gets it at once. An old item that was added to the queue before this and shows no estimate gets one when you use **Queue this** on it again or process it again.

The routes are in [docs/capture-contract.md](docs/capture-contract.md). Claude Code can read the queue with the MCP tool `list_queue` (below).

## Ask

The **Ask** link in the PWA header opens `/ask.html`: ask "what do I know about X" about your own store (self-hosted target only).
A submit searches at once and also starts an ask, which the pipeline worker answers. The search looks for any of the words of your question, without common English and Dutch words.

- The written answer shows above the search results. It is written from the saved summaries of the matching items, so it can say more than the excerpts below it. Each `[n]` cites a saved item. When the worker finds no matching items or claims, the answer says that nothing in your collection answers the question, without a model call.
- An answer needs a running worker that serves the lane `ask` (`Worker:Lanes`). Until then the ask stays pending. After a Claude usage limit, the worker tries again later.
- Each user sees only their own asks. **Recent asks** reopens a kept one. **Ask again** makes a new ask on the collection as it is now.

The search results come in four groups: **Items**, **Claims**, **People and things** and **Topics**. An item or a claim opens the item on its own page.
The search covers titles, notes, summaries, tags, page text, claims, entities and topics, and includes archived items.
The search ranks what matches your words. Type 1 to 200 characters. A quoted phrase matches as a phrase, `-word` excludes a word and `or` separates alternatives.

## Research

A research is a question on one topic, with an answer from what you saved, and a chat about it (self-hosted target only, DESIGN.md [D809](docs/decisions/D809.md)). Each user has their own research.

Open **Topics** in the PWA header. Choose **New research** and type a question, or choose **Research this** on a suggested or active topic.
For example, ask "Can I run a useful AI model at home?". The page of the topic then shows:

- the answer so far;
- what it found, each finding marked by whether the sources agree, disagree or are only one;
- the open questions;
- the sources. Each number in a text opens its source.

At the bottom, **Ask about this topic** starts a chat. Under an answer, **Keep as finding** puts it on the research page. This is the only way in which the chat changes the page.
When your sources do not hold an answer, **Put it on the open list** keeps the question.

The answer is renewed by itself when a new link joins the topic. This needs the knowledge step, so set `Knowledge:Owner` on the worker. A topic with running research gets no topic digest.
You can change the question, or stop the research. A stopped research is not renewed. It stays readable on the page of its topic, above the digest and the items of the topic, and **Start again** renews it.

The worker needs to serve the lane `knowledge` for a run and the lane `ask` for the chat (`Worker:Lanes`).

### New sources

Research can also look for new sources on the web. What it finds is a suggestion, and it counts only after you choose **Keep**.

**The switch.** The dialog that starts a research has **Also look for new sources on the web**, and it is on. A research from before this release has it off: its page asks **Look for new sources on the web?** until you choose **Switch it on** or **Not now**. A device remembers **Not now**. The research menu has **Look for new sources on the web** and **Stop looking for new sources**. A stopped research is not searched.

**When it looks.** A research with the switch on is looked at once a week. The first look runs at a check of the worker, which is each hour and takes at most 2 research topics. **Look** at an open question searches for that question at once. The worker needs to serve the lane `knowledge`.

**What you see.** Each suggestion shows its title, its place and why it could help. **Keep** saves it as a link, outside your reading queue, and the answer is renewed with it. **Skip** removes it, and the research does not suggest that address again. An address that you saved already is not suggested.

**The three places.** The server connects to them only for new sources:

| Place | The server connects to |
|---|---|
| Hacker News | `hn.algolia.com` |
| GitHub repository search | `api.github.com` |
| arXiv | `export.arxiv.org` |

**What is sent to them.** Claude writes short search words, and only these words leave for the three places. The server does not send your question as a whole, or your links, notes, items or answers as they are. Claude writes the words from the question, and in the weekly look also from the answer and the open questions. The answer comes from your saved items, so the words can come from their content. A filter removes what makes a web address or a mail address, but a host name or an IP address can pass. Each place also sees the address of your server and that the client is Squirrel. No key, account or cookie is used. For example, the question about AI at home can give the search words `local language model hardware`.

**Limits.**

- One research gets at most 5 new suggestions in 7 days.
- One user has at most 10 **Look** a day (UTC).
- One look has at most 3 searches, each of at most 8 words and 100 characters, and each search goes to all three places.
- One search reads at most 10 results from a place.

A place that fails or refuses a search is left out of that look.

### What research reads

The answer and the chat read only your own saved items, also with the switch on. A suggestion is not a source. Claude gets no tools. A suggested page is read after **Keep**, as any saved link.

- A run reads at most 30 items of the topic, newest first, and at most 20 more items that a search for the question finds. An item from the search that the result cites joins the topic.
- A chat turn reads only the items of the topic.

### What goes to Claude

- For each item: the title, at most 1000 characters of the summary, its learnings (at most 12, together at most 1,500 characters; an item without learnings gives at most 10 claims) and its page text. All items together are at most 80,000 characters, so a long text can be cut.
- A run also sends the question, the last answer and the open questions.
- A chat turn also sends your new question, the answer and findings of the research, and at most 6 earlier answered turns.
- A weekly look sends the question, the answer and the open questions. A **Look** sends only its open question. To choose the suggestions, Claude also gets the address, title and description of each new result.

A statement that cites none of these items is dropped.

### What counts against your Claude limit

Research uses the Claude Code token of the server, the same as the summaries.

- One call for each run. A run starts when you start a research, change its question or start a stopped one again, and when a new link joins its topic.
- One call for each chat question.
- A run or a chat question with no source makes no call.
- A look for new sources makes one call to write the search words, and a second one to choose when a search found something new. A research with 5 suggestions of the last 7 days makes no call.
- A run or a chat question that fails with an error is tried again (not after a failed login), up to `Worker:MaxAttempts` times. Each try can be one more call.

Runs and chat questions have no daily limit. One user can have at most 10 running research topics. Stop a research that you no longer need.
After a Claude usage limit, the research and its looks wait and the worker tries again later.

The full rules are in [docs/pipeline-contract.md](docs/pipeline-contract.md), "Research" and "New sources", and the routes in [docs/capture-contract.md](docs/capture-contract.md).

## Connect Claude Code (MCP)

The web host serves a read-only MCP endpoint at `/mcp` (Streamable HTTP). The Azure Functions host does not serve it (DESIGN.md D47).

1. Open the PWA, open the account menu and choose the access tokens dialog. Create a token and copy it. The PWA shows the token once.
2. Register the server in Claude Code. The flags are from the [Claude Code MCP docs](https://code.claude.com/docs/en/mcp):

   ```sh
   claude mcp add --transport http squirrel https://<your-host>/mcp \
     --header "Authorization: Bearer <token>"
   ```

3. Run `claude mcp list` and check that `squirrel` shows `Connected`. In a session, `/mcp` shows the nine tools: `search_items`, `get_item`, `list_tags`, `list_topics`, `get_topic`, `recall`, `list_queue`, `list_asks` and `get_ask`.
4. Ask Claude Code what you saved, for example "What do I know about retries? Use squirrel recall and cite the item ids."

The `recall` tool takes `q` (the search words, 1 to 200 characters) and `limit` (the most results per group: default 20, max 50).
It returns the same ranked items, claims, entities and topics as the Ask view, with excerpts and scores.

The `list_queue` tool returns your unread reading queue with summaries and time estimates. It takes `topic` (a topic id), `tag`, `sort` (`newest` or `oldest`) and `continuationToken`. It cannot add an item or mark one done.

The `list_asks` tool returns your kept questions and answers, newest first, and takes `continuationToken`. The `get_ask` tool takes the `id` of one ask and returns its answer, citations and evidence. No tool starts or reruns an ask.

The command stores the token in the Claude Code config (scope `local` by default). Do not use `--scope project`: that writes the token to `.mcp.json`, which people commit.

### Limits and threats

- The endpoint is read-only. A token cannot save, change or delete items, and cannot create tokens. `/api` accepts the cookie only.
- A token sees only the items of the user who created it: the item tools read in the token's owner scope, the same as that user's `/api` calls (contract v8). An item id of another user answers a `not-found` tool error.
- A token expires after 90 days. Revoke it at any time in the same dialog. A revoked, expired or unknown token gets 401.
- `q` searches note, title, display title, URL, summary and tags. It does not search the page text. Use `recall` to search the page text, claims, entities and topics too, and `get_item` to read the text of an item.
- Saved pages and summaries can contain instructions for a model. The server wraps `title`, `displayTitle`, `note`, `summary`, `text`, excerpts and names in `<untrusted-content>` tags, and the tool descriptions say the fields are data. This lowers the risk. It does not remove it. A model can still follow hidden instructions.
- Do not connect powerful tools (shell, file write, email, cloud) to the same Claude Code session without a confirmation step for each call. Use a separate session for Squirrel.
- A token is a static secret. Keep it out of git, shell history shared with others and chat logs. If it leaks, revoke it.

## Models of the rules

`formal/` holds TLA+ models of rules of the contracts. `formal/check.sh` checks all of them, `formal/check.sh VaultWrite` one. It needs Java 17 or later, or else Docker. The first run downloads TLC (a fixed version with a fixed SHA-256) to `~/.cache/squirrel-tla`.

- `formal/<name>.tla`: the model. It names the section of the contract that it is about. A comment `\* step: ...` above an action gives the words for that step.
- `formal/<name>.<case>.cfg`: a setting that must pass.
- `formal/<name>.planted-<Rule>[-<what>].cfg`: a setting with a planted fault. It must break the invariant or property `<Rule>`, else the check fails. A setting that checks a property (something that must happen in the end) names one property on one line: `PROPERTY <Rule>`.

`formal/Jobs.tla` covers one link, two workers and at most `MaxEvents` events (a delete, a reprocess, a failure, a lease that ends, and so on).
`formal/Logins.tla` covers at most `MaxChanges` changes that a user or an admin starts, so that the check ends in a few minutes.

CI runs the check when `formal/`, `docs/*-contract.md` or `.github/workflows/ci.yml` changes.

The classes `*OrderTests` run random orders of the events of `Jobs`, `VaultSync` (with `VaultWrite`) and `Logins` against the real code, on the in-memory and the Postgres adapters, and check rules of the model after each event. An order comes from its number. `SQUIRREL_ORDERS` sets how many numbers run (default 200; the nightly workflow `orders` runs 5000). A failure prints its number and the shortest order that still fails; `SQUIRREL_ORDER=<number>` runs that one again. The runner is `tests/Squirrel.Adapters.Tests/EventOrders.cs`.

## Releases

A tag `v<version>` (for example `v0.18.0`) runs the `release` workflow. It publishes one GitHub Release with the server tarball,
the browser extension zip, a `.sha256` file and a `.sigstore.json` build provenance attestation for each (DESIGN.md D55, D56).
It also publishes the Proxmox host script `squirrel-lxc.sh`, with the tag written into it, and its `.sha256` file.
The repository variable `ONEDRIVE_CLIENT_ID` goes into the settings of the server tarball ([deploy/proxmox/README.md](deploy/proxmox/README.md#onedrive)).
The release notes are the section `## [<version>]` of [CHANGELOG.md](CHANGELOG.md) (Keep a Changelog 1.1.0, D57).

To publish a release:

1. On a release branch, run `bash deploy/release-prepare.sh <version> <yyyy-mm-dd> "<one sentence>"`. It writes the section
   `## [<version>] - <date>` in `CHANGELOG.md` from the files in [changelog.d/](changelog.d/README.md), deletes them and sets the
   version in `site/index.html`. Then add the compare link of the version at the end of `CHANGELOG.md`.
2. Bring `site/index.html` up to the new section: "What it does today" and the steps. To make new screenshots, run
   `node --experimental-websocket web/tools/site-shots.mjs` (the install menu picture needs Linux and python3).
   Open the release pull request and merge it.
3. Check the notes: `bash deploy/release-notes.sh <version>`.
4. On the merged `main`, tag and push: `git tag v<version> && git push origin v<version>`.

The release fails, and publishes nothing, when `CHANGELOG.md` has no section for the version. The build writes the version into the
extension manifest, so you do not change `extension/manifest.json` for a release.

## Deploy to Azure

Infrastructure is in `infra/main.bicep` (resource group `rg-squirrel-prod`). The `deploy` workflow runs after `ci` passes on `main`, or by hand.

1. One time: `./infra/bootstrap.ps1 -Subscription <subscription id> -AllowedUsers 'aad:<your SWA userId>'` creates the resource group, the GitHub OIDC identity and the `production` environment variables.
   `SQUIRREL_ALLOWED_USERS` becomes the app setting `Auth__AllowedUsers` (comma-separated `provider:userId`, see the contract). An empty list denies everyone.
2. After a deploy: log in once at `/.auth/login/aad`, read your `userId` at `/.auth/me`, and put it in the allow-list.

## License

MIT. See [LICENSE](LICENSE).
