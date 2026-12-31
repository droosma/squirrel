# Squirrel on Proxmox (self-hosted target)

Install with one line, as root on the Proxmox VE host:

```bash
bash -c "$(curl -fsSL https://github.com/droosma/squirrel/releases/latest/download/squirrel-lxc.sh)"
```

It takes the newest release and installs it. It does not update: run `update` inside the container (see "Update and rollback"). On a host that has a Squirrel, see "An installed Squirrel".
The file `squirrel-lxc.sh` is in each release after v0.18.0. For v0.18.0, use the address with a tag under "The command".

The install creates an unprivileged Ubuntu 24.04 LTS LXC with Squirrel in it (DESIGN.md D32–D34, D37, D131).
The style follows the community-scripts Proxmox helpers, but the code is our own and loads nothing from them.
The host needs only what a Proxmox VE host has: `bash`, `curl`, coreutils, `pct`, `pveam`, `pvesh` and `pvesm`. On arm64 it also uses `tar`, `xz` and `zstd` (see "The template on arm64"). It needs no GitHub CLI and no token.

| File | Runs on | Does |
|---|---|---|
| `ct/squirrel.sh` | Proxmox host | Finds the defaults, shows them in a menu, creates the LXC (`pveam`, `pct`), runs the installer in it, offers a backup job (`pvesh`). Finds an installed Squirrel and names how to update it. It only installs |
| `install/squirrel-install.sh` | the LXC | Gets and checks the release, then packages, PostgreSQL, config files, firewall, cron jobs, log rotation, first release. Idempotent |
| `install/squirrel.sh` | the LXC | `squirrel-update` (gets and checks a release), `squirrel-rollback`, `squirrel-status`, `squirrel-backup`, `squirrel-os-upgrade`, `squirrel-export` and `squirrel-import` (see "Move to another server") |
| `install/squirrel-ytdlp-update.sh`, `install/yt-dlp-public.key` | the LXC | `squirrel-ytdlp-update` (D74): gets the yt-dlp binary, checks the GPG signature of `SHA2-256SUMS` against the committed key and the SHA-256, smoke-tests, swaps atomically into `/usr/local/lib/squirrel/ytdlp/` (root only; the old binary stays as `yt-dlp.previous`) |
| `install/squirrel-media-selftest.sh` | the LXC | `squirrel-media-selftest`: yt-dlp with `--js-runtimes quickjs` on a video with and one without captions, then whisper `small` on 10 minutes of audio. Prints versions, seconds per audio hour and peak RAM. Run it once after the install: it downloads the 466 MiB model |
| `install/squirrel-browser-selftest.sh` | the LXC | `squirrel-browser-selftest` (D96): the worker renders one public page (`https://example.com/`) as `squirrel-browser` through `doas`. Prints the page title, the agent-browser and Chrome versions and the peak RSS (summed over all processes, so shared pages count once per process) of all `squirrel-browser` processes. Fails when a browser process is left after `close`. It does not run the loopback address-check proxy (D75): that is .NET code with its own tests |
| `build-whisper.sh` | CI | builds the static `whisper-cli` that the release ships in `whisper/` with the pinned model checksum (D73). The x64 build uses SSE4.2, AVX and F16C only (no AVX2, FMA, BMI1, BMI2, LZCNT or MOVBE) because the guest host is an Intel i5-3210M (Ivy Bridge). `check-whisper-isa.sh` fails the build when the binary holds any instruction outside that set, and the build runs `whisper-cli` on a sample under `qemu-x86_64 -cpu IvyBridge`. This CPU runs whisper slower than a modern or aarch64 CPU |
| `install/squirrel-onlink6.sh` | the LXC | Run by the worker service at each start: rejects all IPv6 output of the worker (D66) |
| `install/squirrel-web.service` | the LXC | systemd service `squirrel-web` |
| `install/squirrel-worker.service` | the LXC | systemd service `squirrel-worker` (fetch, extract, Claude Code summary) |

## Before you start

1. Create the OAuth apps, before the install or while you do the setup page (README.md, "Register the Microsoft (Entra) app" and "Register the GitHub OAuth app").
   Callback URLs: `https://<host>/signin-oidc` (Microsoft) and `https://<host>/signin-github` (GitHub).
2. Know the nginx IP address when nginx is not a container on this host. The setup page asks for it. The firewall in the LXC lets only this address in, and the app trusts forwarded headers only from it.
3. The one line takes the newest release from https://github.com/droosma/squirrel/releases. A release has these files
   (the `release` workflow builds them for a tag `v*`, DESIGN.md D55, D56):

   | File | Is |
   |---|---|
   | `squirrel-<version>-linux-x64.tar.gz` | the server for x86-64 hosts: web host, worker, migration bundle, these scripts |
   | `squirrel-<version>-linux-arm64.tar.gz` | the same for arm64 hosts (Proxmox VE for arm64) |
   | `squirrel-extension-<version>.zip` | the browser extension (`extension/README.md`) |
   | `squirrel-lxc.sh` | the host script with the release tag written into it |
   | `<file>.sha256` | the SHA-256 checksum of the file |
   | `<file>.sigstore.json` | the build provenance attestation of a tarball or zip (a Sigstore bundle) |

4. Create a Claude Code token on a machine where you are logged in to Claude: `claude setup-token`. It is valid for one year (D20). The setup page asks for it.

## Install

The trust chain (INST-1, D55):

- The host script comes from a **release** or a **tag**, not from a branch. It takes the two install scripts from the **same tag**.
- The LXC gets the release with that tag and checks it before it installs anything. `install/squirrel.sh` does the checks:
  1. The `.sha256` file must be there and match.
  2. `VERSION` in the tarball must be the tag's version. A release with an older tarball is refused.
  3. `cosign verify-blob-attestation` (the pinned `cosign` binary that the installer downloads and checks) checks the `.sigstore.json` bundle: the tarball's SHA-256 is in the
     signed SLSA provenance, the certificate chains to the Sigstore public-good root, the transparency log entry is valid, and the
     certificate names `https://github.com/droosma/squirrel/.github/workflows/release.yml@refs/tags/v<version>` from the issuer
     `https://token.actions.githubusercontent.com`. So only this repository's release workflow, run for this tag, could have built it.
- A failed check stops the install before the package step. No app runs. The script tells you how to remove the LXC.

### An installed Squirrel

On a terminal, the script first looks for a Squirrel on this host: the running containers that have
`/opt/squirrel/current`, whatever their tags. It lists each one with its id, name and release, prints how to update it
(`pct enter <ctid>`, then `update`) and offers:

- **1, cancel** (the default, Enter): change nothing.
- **2**: install a second Squirrel.

A stopped container cannot be checked. So a new container always gets the tag `squirrel`, also with your own `var_tags`.
A stopped container with the tag is named with its `pct start` command.
Without a terminal there is no menu: the script installs only with `--yes`.
Without `--version`, an install takes the newest GitHub Release, or with `--tarball` the release in the file name. To get the install scripts from a tag that you chose, give `--version`.

Without `--tarball`, the host script asks for the release file of this processor before it makes anything. When GitHub does not give it, the script stops and no container is made (see "How the server gets a release").

### The command

**A. One command on the host.** The release file `squirrel-lxc.sh` holds its own tag, so this address always installs the newest release, and you give no `--version`:

```bash
bash -c "$(curl -fsSL https://github.com/droosma/squirrel/releases/latest/download/squirrel-lxc.sh)"
```

To add an option, put `_` before it, for example `... squirrel-lxc.sh)" _ --dry-run`.
To install a release that you chose, or v0.18.0, take the script from the tag and use the same tag twice:

```bash
TAG=v0.18.0
bash -c "$(curl -fsSL https://raw.githubusercontent.com/droosma/squirrel/$TAG/deploy/proxmox/ct/squirrel.sh)" _ --version "$TAG"
```

**B. A tarball that you downloaded.** Put the tarball, its `.sha256` and its `.sigstore.json` in one folder on the host, then:

```bash
TAG=v0.18.0
bash -c "$(curl -fsSL https://raw.githubusercontent.com/droosma/squirrel/$TAG/deploy/proxmox/ct/squirrel.sh)" _ \
  --version "$TAG" --tarball /root/squirrel-0.18.0-linux-x64.tar.gz
```

The LXC checks the tarball in the same way as in A. It still needs internet access for the Sigstore trust root.

`--skip-provenance` skips only check 3. It is an escape hatch, for example for a tarball that you built yourself.
Use it only when you checked the tarball in another way, for example with
`gh attestation verify squirrel-0.18.0-linux-x64.tar.gz --repo droosma/squirrel` on your PC.
A workflow artifact of a manual `release` run is attested for `refs/heads/main`, not for a tag, so the LXC refuses it.

Add `--dry-run` to see every command that changes something without running it. A dry run still reads: it lists the containers,
checks the answers with `pvesh` and `pvesm`, and downloads the install scripts.

### The install menu

You paste the one line and you need no variable (D895). The script finds the defaults, shows all of them on one screen
and offers **Install**, **Change** and **Cancel**. With **Change** you pick a value, change it and come back to the list.
A bad value stays in its box with the reason. Nothing changes on the host before **Install**.

| Key | Does |
|---|---|
| Up, Down, `j`, `k` | move the mark |
| the first letter of a choice | move the mark to that choice |
| Enter | choose |
| Escape, Ctrl+C | cancel: nothing changes |

Before the first screen, the script asks only for what it cannot find, for example the secret of a client id that a variable gave. While it installs, it
writes the output to `/tmp/squirrel-install-<random>.log`. The setup key is not in that log. When the install fails, the
screen shows the last lines of the log and how to remove the container. At the end, the setup link stays in the terminal.
The line under the steps shows only the steps of Squirrel.

### The end of an install or an update

Above the setup link, you see **Everything went well.** or **Installed. <n> things to know:**, with one line for each thing:
what it is, and what to do or that there is nothing to do. A message without its own text is shown as it is. The next line
names the log. The text install shows the same, and `update` ends in the same way (**Updated.**, log
`/var/log/squirrel/update.log`). `squirrel-status` shows in its `open:` lines what is still open, for example a missing
yt-dlp.

The menu needs only `bash`, `stty` and, when it is there, `tput`. You get text questions in its place when the terminal
has no cursor control (`TERM=dumb`) or is smaller than 60 by 18. `NO_COLOR` turns the colors off. Without a UTF-8 locale,
the boxes are ASCII. `curl ... | bash` also works: the script then reads the keys from `/dev/tty`.

The script asks no host name, login, user, media choice or Claude token: you give those in the setup page. When a variable
gives a client id and none gives its secret, the script asks for the secret.

The first screen shows the release, but **Change** cannot change it: the install scripts come from the same tag. To install
another release, give `--version <tag>` (see "The command").

### Defaults and overrides

| Value | Default that the script finds |
|---|---|
| Container id | the next free id that also has no backup on an active backup storage |
| Storage | `local-lvm` when it has room for the disk, else the active container storage with the most free space |
| Memory, swap, disk, CPU | 3072 MB, 1024 MB, 16 GB, 2. The screen says when the host has less memory available than the limit |
| Network | DHCP. Reserve the address in your router |
| nginx | the address of the one running container on this host whose name or tag has `nginx`. With none or more than one, the script asks nothing and the setup page asks for the address. **Change** can also set it |
| Daily backup | yes when an active storage of type `pbs` exists, on that storage, else no. The screen says when a backup job names its guests one by one |

An environment variable wins over a default, and the script checks it. Set it before the command, for example
`var_ram=6144 var_net=192.168.1.50/24 var_gateway=192.168.1.1 bash ...`.

| Variable | Default | Meaning |
|---|---|---|
| `var_cpu` | `2` | CPU cores |
| `var_ram` | `3072` | Memory in MB. The services use less than 500 MB, the peak with file cache is 2.6 GB |
| `var_swap` | `1024` | Swap in MB |
| `var_disk` | `16` | Root disk in GB |
| `var_version` | `24.04` | Ubuntu version. The script uses the newest `ubuntu-24.04-standard` template for the host architecture (amd64 or arm64). If the storage has none, it downloads one with `pveam`. On arm64, where `pveam` has none, it makes one (see "The template on arm64") |
| `var_unprivileged` | `1` | Unprivileged container. Nesting is always off (D32) |
| `var_hostname` | `squirrel` | Container host name |
| `var_ctid` | see above | Container id, 100 or higher, not used by another VM or container |
| `var_storage` | see above | Storage for the root disk: an active storage with the content "Container" |
| `var_template_storage` | `local` | Storage for the template: an active storage with the content "Container template" |
| `var_bridge` | `vmbr0` | Network bridge |
| `var_net` | `dhcp` | `dhcp` or a static address such as `192.168.1.50/24`. Use a static address or a DHCP reservation: nginx needs a fixed target |
| `var_gateway` | empty | Gateway for a static address. Required with a static address |
| `var_backup` | `ask` | `yes`, `no` or `ask`: a daily vzdump job for the container. Without a terminal, `ask` is `no` |
| `var_backup_storage` | see above, else `local` | Storage for the vzdump job: an active storage with the content "Backup" |
| `var_backup_schedule` | `03:00` | Schedule of the vzdump job |

### The template on arm64

`pveam` lists Ubuntu templates for amd64 only. On an arm64 host with no Ubuntu template on the storage, the script makes one:

1. It downloads `ubuntu-<var_version>-server-cloudimg-arm64-root.tar.xz` from `https://cloud-images.ubuntu.com/releases/<var_version>/release/`.
2. It checks the file against the `SHA256SUMS` of the same folder. The check relies on HTTPS: the script does not check the GPG signature of that file.
3. It removes the `dev/*` entries (an unprivileged container cannot create device nodes) and saves the result as
   `ubuntu-<var_version>-standard_<var_version>-canonical_arm64.tar.zst` in the template cache of `var_template_storage`.

The next install uses that file and downloads nothing. To get a newer image, remove the file first (`pveam remove local:vztmpl/<file>`).
To use your own template, put it in the template cache with a name `ubuntu-<var_version>-standard_<any>_arm64.tar.zst` before you run the script.

### Text questions

In a terminal without the menu, the script asks in this order: container id, storage, network (and the gateway of a static
address), port and backup job. Each question shows the default. An environment variable with the same name
skips its question. On a terminal, a bad answer is asked again with the reason. A bad variable stops the script. Then the
script prints a summary, which shows a secret only as "set", and asks `Continue? [y/N]`. It creates nothing before you
answer `y`. `--yes` skips this question, and in the menu it skips the first screen.

Without a terminal, an install needs `--yes`. The script stops and lists the missing names, for example
`var_gateway` and `--yes`.

| Variable | Meaning |
|---|---|
| `SQUIRREL_HOSTNAME` | Public host name, for example `squirrel.example.com`. Optional. When set, it is the only public `Host` header that the server accepts. Without it, every `Host` passes until the setup page stores the public address |
| `SQUIRREL_NGINX_IP` | nginx IPv4 address. Never asked in the text questions. Empty: the setup page asks for it, and until then only setup reaches the app |
| `SQUIRREL_PORT` | App port. Asked. Default `8080` |
| `SQUIRREL_ALLOWED_USERS` | Allow-list, comma-separated immutable ids such as `github:12345678` (D35). Empty: the setup page makes the first admin. It only fills an empty user table, and the first entry becomes admin: once the table holds a user, a change does nothing (see "Add a user") |
| `SQUIRREL_MS_CLIENT_ID`, `SQUIRREL_MS_CLIENT_SECRET` | Microsoft login. Empty: no Microsoft login |
| `SQUIRREL_MS_ACCOUNTS` | `all` (default) or `personal`: the same as "Supported account types" of the Microsoft app. `squirrel-install.sh` only |
| `SQUIRREL_GH_CLIENT_ID`, `SQUIRREL_GH_CLIENT_SECRET` | GitHub login. Empty: no GitHub login |
| `SQUIRREL_ONEDRIVE_CLIENT_ID` | Optional, never asked. The client id of your own Microsoft app for OneDrive (see "OneDrive"). Empty: the id of the release |
| `SQUIRREL_AZURE_SPEECH_ENDPOINT`, `SQUIRREL_AZURE_SPEECH_KEY` | Optional, both or neither (D85). Transcribe audio with your own Azure AI Speech resource instead of local whisper.cpp. The audio file leaves the guest. The key goes to `worker.env` only |
| `SQUIRREL_MEDIA` | `on` or `off`. Default `off` (D84). `on` turns media on: `Media__Enabled`, the whisper paths and the pinned `ggml-small.bin` model in `/var/lib/squirrel-models` (466 MiB, SHA-256 checked). With the Azure Speech variables set, no model is downloaded. A config re-run keeps `on` |
| `SQUIRREL_CLAUDE_TOKEN` | Claude Code token from `claude setup-token`. Empty: every summary waits as `blocked-auth` until you set it |
| `SQUIRREL_CLAUDE_VERSION` | Optional. The Claude Code version to pin. Default: the stable channel |
| `SQUIRREL_EXTENSION_ORIGINS` | Optional. Browser extension origins that may save (`Auth:ExtensionOrigins`), comma-separated. Default: `chrome-extension://meggmfccnnkhiioojonkdoehhjmikmfl`, the release extension in Chrome and Edge. For Firefox, add `moz-extension://<uuid>` (`extension/README.md`) |

The answers go into the container in a file with mode 0600. The installer reads the file and deletes it.

The installer does not ask for the instance owner (`Auth:Owner`, D99). The worker takes it from `Knowledge__Owner` in `worker.env`, which the installer writes from the first allow-listed user. When you upgrade from a release before item ownership (capture contract v8), the items stored before the upgrade have no owner, and the one-time `owner-backfill` worker job gives them to the instance owner (docs/pipeline-contract.md). If another user must get them, add `Auth__Owner=<provider>:<userId>` to `squirrel.env` and `worker.env` before you upgrade (README.md, "Web host configuration").

### Setup in the browser

Without the nginx address, or without a complete login (client id and secret) and an allowed user in the variables, the install ends with a link that holds
the setup key:

```
Setup is open. Open this link:

http://192.168.1.50:8080/setup#key=<32 hex characters>

The link works once, for 24 hours, from 192.168.1.0/24.
To type the key instead, open http://192.168.1.50:8080/setup
  Key:     <32 hex characters>
```

Releases up to v0.18.0 have no setup page: their install asks for these values in the terminal.

Open the link from a computer in the same subnet. The page takes the key from the link and opens the first step. The key is
after `#`, so the browser does not send it in an address, and the page removes it from the address bar (D896). Use the IP address as printed: the page does not answer on a host name,
or through nginx. The page is plain HTTP, so the key, the secrets and the token that you type cross your local network
unencrypted (D128). The key works once, and the session that it opens lasts 1 hour. Five wrong keys lock your address for 15 minutes.

The page then leads through these steps (D127):

1. **Public address:** the `https` address at which you open Squirrel. Point its DNS name at nginx. The step also holds the **address of nginx**, filled in with what the install found. It is one private IPv4 address, and after setup only this address can reach Squirrel.
2. **Sign-in:** the client id and secret of a Microsoft app, a GitHub app or both. The page shows the callback address of each.
3. **Claude:** the token from `claude setup-token`. You can skip this step. Without a token, items are saved but not summarised.
4. **Media:** transcripts of reels, podcasts and videos, on or off, and optionally Azure AI Speech. You can skip this step.
5. **Check:** the page shows the nginx block of this server. Add it to nginx, reload nginx, and press **Check the public address**.
   The check names what is wrong: the proxy address, HTTPS or the host name. When the request came from another private address, the page says which one and **Use this one** takes it as the address of nginx. **Next** restarts the web host with the saved values.
6. **Sign in:** the person who signs in with the link becomes the admin. A link works once, for 10 minutes; reload the page for a new one.
   The sign-in goes through the public address, so nginx must work at this point.

The sign-in ends setup: `/setup` then answers 404 and the firewall closes the app port to the subnet again. You can reload the page
before that: it returns to the first step that is not done. An update never opens setup.

### Change the nginx address

An admin changes it on the Settings page under **Address**, **nginx**. The server opens the setup port for 10 minutes (the subnet, as `squirrel-setup` does), changes the firewall rule and the trusted proxy, and restarts. The page then checks the public address through nginx. When the check passes, the new address stays. When it does not pass in 10 minutes, the old address comes back, also after a restart of the container.

When you cannot reach the Settings page, for example because nginx moved already, run on the Proxmox host:

```bash
pct exec <ctid> -- /usr/local/bin/squirrel-setup --reopen
```

Open the link and change the address in the step **Public address**. A change in the setup page is kept at once.

### Open setup again

`squirrel-setup` is the way back in, for example when the key is lost or old, or no admin can sign in. Run it on the Proxmox host:

```bash
pct exec <ctid> -- /usr/local/bin/squirrel-setup
```

It makes a new key, opens the app port to the subnet for 24 hours and prints the link and the key. A new key ends all older
setup sessions and sign-in links. On a server with an admin it asks first. Saved values count as done steps: press **Back** to
change one, then go on through **Check**, so that the web host restarts with the new value. The sign-in at the end makes that person an
admin; the other users stay as they are.

A second run of the installer on a server without an admin also makes a new key; on a server with an admin it does not.
One exception: when no login is configured, in the variables or in the app, nobody can sign in, so the run makes a key also with
an admin (for example one that `SQUIRREL_ALLOWED_USERS` made).

## What the installer does

- Packages (`apt`, from the Ubuntu archive only; no PPA): the .NET runtime `aspnetcore-runtime-10.0` (through `squirrel.sh runtime`, the one place that names it), `postgresql`, `postgresql-client`, `nftables`, `iproute2`, `ca-certificates`, `tzdata`, `curl`, `cron`, `logrotate`, `jq`, `ffmpeg`, `gnupg` and `doas`.
  `cosign` is a pinned binary with a checked SHA-256 (the Ubuntu archive has no `cosign` package) for the release check (D55).
  No compilers. An SSH server is removed if the template has one: use `pct enter <ctid>`.
- Claude Code from Anthropic's native installer (stable channel), as the binary `/usr/local/bin/claude`. `apt upgrade` does not touch it,
  and `DISABLE_UPDATES=1` is set in `/etc/claude-code/managed-settings.json`. The worker runs it with a minimal
  environment: the system basics and the Claude Code variables, not the database connection string (INST-2).
- PostgreSQL listens on localhost only. The superuser `postgres` uses peer login; every other login needs a password.
  Two roles with random passwords (INST-2): `squirrel` owns the database and runs the migrations; `squirrel_app` is the role of
  both services and has only `SELECT`, `INSERT`, `UPDATE` and `DELETE` on the tables (the migration history is read-only).
  `squirrel-update` grants these after every migration.
- Two system users without a login shell (INST-2): `squirrel` runs `squirrel-web` (no home, `/var/empty`); `squirrel-worker` runs
  `squirrel-worker` (home `/var/lib/squirrel-worker`, mode 0700). The worker runs its children through `doas` as `squirrel-media` (yt-dlp, ffmpeg, whisper) and `squirrel-claude` (Claude Code, state in `/var/lib/squirrel-claude`), so they cannot read `worker.env` (SEC-12-05, D82).

  The browser fallback (D96) adds the child `squirrel-browser` (home `/var/lib/squirrel-browser`, no login shell, the same egress rules as the other children) and these paths:

  | Path | Holds |
  |---|---|
  | `/usr/local/lib/squirrel/browser/agent-browser` | agent-browser v0.45.1, pinned by SHA-256, root-owned. `Browser__Path` in `worker.env` |
  | `/usr/local/lib/squirrel/browser/chrome-linux64/` | Chrome for Testing 159.0.8154.59, pinned by SHA-256 (`chrome.sha256` is the stamp) |
  | `/usr/local/lib/squirrel/browser/chrome` | wrapper that adds `--no-sandbox --disable-dev-shm-usage` (an unprivileged LXC has no user namespaces for the Chrome sandbox) |
  | `/var/lib/squirrel-browser/.agent-browser/config.json` | `executablePath` = the wrapper |

  `squirrel.sh runtime` (so every `squirrel-update`, also from v0.16.3 and older) and `squirrel.sh browser` install them. A wrong checksum stops the step and leaves no binary.
  Chrome for Testing has no arm64 build: on arm64 the install warns and `Browser__Enabled` stays unset. A config re-run of `squirrel-install.sh` keeps the lines `SQUIRREL_BROWSER_USER`, `Browser__Path` and `Browser__Enabled='true'`.

  Memory (the guest has 1536 MB; whisper peaks at 889 MiB, #296): one worker loop claims one job at a time (`PipelineWorker`, `src/Squirrel.Worker/WorkerSetup.cs`), so a `fetch` job and a `media` job never run at the same time, and the browser and whisper never run together. The browser peak measured by `squirrel-browser-selftest` on the deploy-tests container (4 GB, Chrome for Testing 159, `https://example.com/`) is 1649 MiB RSS, summed over all `squirrel-browser` processes. The sum counts shared Chrome pages once per process, so it is an upper bound. The true value is lower, but it was **not measured** (PSS was unreadable in the container). It is close to the 1536 MB of the guest, together with PostgreSQL, the web host and the worker. Treat 1536 MB as too small for the browser fallback until it is measured on a real guest: run `squirrel-browser-selftest` there and raise `var_ram` if needed. The lanes are not changed.
- Config files in `/etc/squirrel/`. GSS is off in the connection strings, so `krb5-libs` is not necessary.

  | File | Owner, mode | Holds |
  |---|---|---|
  | `squirrel.env` | `root:squirrel` 0640 | web host config, OAuth secrets, the `squirrel_app` password, `AllowedHosts` = the host name, `localhost` and `127.0.0.1` (`*` without `SQUIRREL_HOSTNAME`; a stored public address then sets it), `Auth__ExtensionOrigins` |
  | `worker.env` | `root:squirrel-worker` 0640 | worker config (`Media__YtDlpPath` for the media tools, D84), the `squirrel_app` password |
  | `claude.env` | `root:squirrel-claude` 0640 | the Claude Code token (D82). The CLI runs as `squirrel-claude` through `doas` |
  | `/run/squirrel-claude/token` | `squirrel-worker:squirrel-claude` 0640 | a Claude Code token that is stored in the app (D122). Memory only. It wins over `claude.env` |
  | `settings.key` | `root:squirrel-settings` 0640 | the key of the stored settings (D119), readable by `squirrel` and `squirrel-worker` only. Made once, never replaced |
  | `migrate.env` | `root:root` 0600 | the `squirrel` owner password for the migration bundle |

  The web host never runs as root (D121). It asks for a root action with an empty file in `/var/lib/squirrel/requests` (owner `squirrel`, 0700). `squirrel-requests.path` starts `squirrel-requests.service`, which removes the file and runs the action of its name: `whisper-model`, `close-setup` (closes the setup port, see "Firewall"), `set-proxy`, `try-proxy` and `keep-proxy` (the nginx address, see "Change the nginx address"; root reads the address from the database and checks it) or `update` (starts `update` in the unit `squirrel-app-update`, see "Update and rollback"). It reads nothing from the file. It deletes any other name. Log: `journalctl -u squirrel-requests`.

  The web host asks for `whisper-model` when media is on without Azure Speech and the model is missing (D129). The action needs 1 GB of free disk space. Meanwhile the worker processes pages without media, and it restarts when the model is there. A failed download leaves its reason in `/var/lib/squirrel-models/ggml-small.bin.failed` (also in the detailed `/health`); the nightly OS update and the next start of the web host try again, unless Azure AI Speech is set up.

- Releases in `/opt/squirrel/releases/<version>/` (`app/` and `worker/`), owned by root and read-only for the services.
  `/opt/squirrel/current` is a symlink to the active release.
- Firewall (nftables, `/etc/nftables.d/squirrel.nft`) with a base ruleset that the installer writes in `/etc/nftables.conf` (inbound policy drop, established traffic, loopback, ICMP):
  - Inbound: TCP from the nginx IP to the app port. Without an nginx address there is no such rule.
  - Setup (D126, only while open): `squirrel-setup` also lets the IPv4 subnet of `eth0` reach the app port, with one rule in
    `/etc/nftables.d/squirrel-setup.nft`. The request `close-setup` removes it, and so does `squirrel-setup-close.timer` 24 hours
    after the opening (it looks every minute and after each boot). Opening and closing add or delete only that rule: nftables is
    not restarted or reloaded, so no service restarts.
  - Outbound (INST-3): loopback (PostgreSQL), replies, DNS (port 53, also to a resolver on the LAN), DHCP and IPv6 neighbour discovery.
    Then every private, loopback, link-local, CGNAT and multicast address is rejected (`10/8`, `172.16/12`, `192.168/16`, `169.254/16`,
    `100.64/10`, `fc00::/7`, `fe80::/10` and more). Public addresses stay open: `apt`, Claude Code and the worker's fetches need HTTPS,
    and so does `squirrel-update` (`github.com`, `release-assets.githubusercontent.com`, `tuf-repo-cdn.sigstore.dev`).
    Research with "look for new sources" on needs `hn.algolia.com`, `api.github.com` and `export.arxiv.org`. Only search words go to
    these three (README.md, "New sources").
    The worker also refuses non-public fetch targets itself (SEC-1).
  - IPv6 (issue #264, D66): the worker fetches over IPv4 only. `squirrel-onlink6.sh` runs at every `squirrel-worker` start, removes the old
    table `inet squirrel_onlink` and loads table `inet squirrel_worker6`: it rejects all IPv6 output of the user `squirrel-worker` except loopback.
    Check: `su -s /bin/sh squirrel-worker -c 'curl -6 -m 5 http://[<host IPv6>]:8006'` fails.
- Cron (`/etc/cron.daily`, run by the system `cron` service at 06:25): `squirrel-backup`, `squirrel-os-upgrade` and `squirrel-ytdlp-update` (`apt-get update`, the .NET runtime, `apt-get upgrade`;
  when a package changed: restart `postgresql`, then restart `squirrel-web` and `squirrel-worker`). Manage the services with `systemctl`, for example `systemctl status squirrel-web`.
- Logs in `/var/log/squirrel/` (folder `root:root` 0755): `web.log` (owner `squirrel`), `worker.log` (owner `squirrel-worker`),
  `backup.log`, `os-upgrade.log` and `update.log` (root). `/etc/logrotate.d/squirrel` rotates them weekly and keeps 8 compressed files.

## The console of the container

The console of the container in Proxmox opens as root without a name or a password (D912), so whoever may open it in Proxmox (`VM.Console`) is root in the container. Root keeps its locked password, and the container has no SSH server. After the login, one line shows the version, `update` and `squirrel-status`.

An install and an update set this up with the drop-in `squirrel-autologin.conf` for `container-getty@.service` and `console-getty.service`. A terminal that somebody uses at that moment keeps its session, and it opens without a login after the session ends. `squirrel-rollback` keeps the setting. When the step fails, the install or update prints a warning and goes on.

## Update and rollback

Update inside the container. On the Proxmox host, run `pct enter <ctid>`, then:

```bash
update                                # the latest GitHub Release (nothing to do when it is the current release)
update --version v0.18.0               # a given release
update --from /root/squirrel-0.18.0-linux-x64.tar.gz   # a file, with .sha256 and .sigstore.json next to it
```

`update` and `squirrel-update` are the same command. Only root runs it, and it asks no question.

1. It prints `release: <old> -> <new>`. When the container already has the release, it stops with exit 0 and changes nothing.
2. It gets and checks the release.
3. It waits up to 500 seconds until no job runs, makes a backup and checks again that no job runs. A busy container or a failed backup stops it (exit 1) with nothing changed.
4. It installs the release. When the new release is not healthy, it switches back to the old one.
5. It prints the release that runs, the backup file and how to go back (`/usr/local/bin/squirrel-rollback`).

A second update at the same time stops with a message. A closed terminal stops the update with nothing changed before step 4; from step 4 on it goes to its end. During step 4, Ctrl-C does nothing. The output is also in `/var/log/squirrel/update.log`.

An admin can also start the update from the app: **Settings**, **Version**, **Update now** (`POST /api/update`, D878). The web host leaves the request `update`, and root runs `update` with no argument in the unit `squirrel-app-update`, so it goes on when the web host restarts. Log: `journalctl -u squirrel-app-update` and `update.log`. Each update writes its state (running, done or failed) to `/var/lib/squirrel/update-state.json`, which the web host reads.

That file (D878) is one JSON object, written whole with a rename: `state`, `from`, `to`, `time`, `message`, `pid`, `start` and, since capture contract v40, `startedAt`, `step`, `stepAt`, `steps` (each step with its time `at`) and, during the download, `bytes` and `size`. The download writes `bytes` at most once a second. An update script of an earlier release writes no step, and that file stays valid. The steps are in [docs/capture-contract.md](../../docs/capture-contract.md), "The update shape".

The host script (`squirrel-lxc.sh`) only installs. It changes no container that exists. `--update <ctid>` changes nothing, prints how to update and exits 1.

### The first time on an earlier release

A release from before the command `update` does not know it. Its `squirrel-update` can lack step 3, so make a backup first, when no job runs:

```bash
/usr/local/bin/squirrel-backup
```

Then type this once in the container:

```bash
/usr/local/bin/squirrel-update
```

It gets and checks the newest release itself. After that, `update` exists.

### Snapshot

An update takes no Proxmox snapshot, because a container cannot make one of itself. To have one, make it on the host before the update:

```bash
pct snapshot <ctid> <name>
```

To go back to it: `pct rollback <ctid> <name> && pct start <ctid>`. You lose what was saved after the snapshot. When Squirrel is healthy, delete it: `pct delsnapshot <ctid> <name>`.
A storage without snapshots refuses the command.

### Go back

`squirrel-update` switches back by itself when the new release is not healthy. Check with `/usr/local/bin/squirrel-status`.
To go back to the previous release later, run `/usr/local/bin/squirrel-rollback` in the container. The database backup from before the update is in `/var/backups/squirrel` (see "Backups").

### How the server gets a release

An install and an update do not use the GitHub API (`api.github.com`). Its limit of 60 requests an hour counts for all computers behind one address. They need no token: the repository is public.

- The newest release: a `HEAD` request for `https://github.com/droosma/squirrel/releases/latest`. GitHub answers with a redirect to `/releases/tag/v<version>`. A draft or a pre-release is not the newest release.
- The files: `https://github.com/droosma/squirrel/releases/download/v<version>/squirrel-<version>-<linux-x64 or linux-arm64>.tar.gz`, with `.sha256` and `.sigstore.json`.
- The app looks for a newer release in the same way, at most once an hour.

When that fails, the script says why. The app shows the same words after a failed update.

| Message | Means | Do |
|---|---|---|
| `no answer from ...` | The server or the host does not reach GitHub | Check the network, or use a file (see "Offline") |
| `GitHub refused the request (HTTP 403)` or `(HTTP 429)` | This address made too many requests | Try again after the time in the message, or later |
| `release v<version> ... has no file for <processor> (HTTP 404)` | The release has no file for this processor, or the release does not exist | Choose another release with `--version` |
| `... names no newest release` or `... names no release` | GitHub did not redirect to a release | Try again later, or give `--version` |

### Offline

When the container cannot get the release from GitHub, download the tarball, its `.sha256` and its `.sigstore.json` from the release page. Push the three files from the Proxmox host, then install the file:

```bash
pct push <ctid> squirrel-0.18.0-linux-x64.tar.gz /root/squirrel-0.18.0-linux-x64.tar.gz
pct push <ctid> squirrel-0.18.0-linux-x64.tar.gz.sha256 /root/squirrel-0.18.0-linux-x64.tar.gz.sha256
pct push <ctid> squirrel-0.18.0-linux-x64.tar.gz.sigstore.json /root/squirrel-0.18.0-linux-x64.tar.gz.sigstore.json
pct exec <ctid> -- /usr/local/bin/squirrel-update --from /root/squirrel-0.18.0-linux-x64.tar.gz
```

The check of the provenance still needs internet access for the Sigstore trust root.

Every update makes the same three checks as the install (checksum, version, provenance with `cosign`). `--skip-provenance` skips only
the provenance check. Before the migrations, the update installs the .NET runtime that the new release names (`squirrel.sh runtime`
of that release).
When another apt run holds a lock (for example `apt-daily.service`), the update waits up to 5 minutes and says so.

| Command | Does |
|---|---|
| `update [--version <tag> \| --from <tarball>] [--skip-provenance]` | Installs the latest release, or the one you give, after a backup. It checks the release and waits until no job runs. `squirrel-update` is the same |
| `squirrel-rollback` | Switches back to the previous release. Run it again to go forward |
| `squirrel-status` | Shows the release, the services, the health and the newest backup. Also the OAuth callback URLs |
| `squirrel-backup` | Makes a dump of the database now. |
| `squirrel-os-upgrade` | Updates the packages of the system and restarts Squirrel when one changed. It runs each night |
| `squirrel-setup [--reopen]` | Makes a new setup key and opens the setup page to the local network. The port stays open for 24 hours. It prints the link with the key, and the key. On a server with an admin it asks first: this is the way back in when no admin can sign in |
| `squirrel-export [<file>]` | Writes the whole Squirrel to one file that a password protects. See "Move to another server" |
| `squirrel-import [--replace] <file>` | Puts an export in place on this server. See "Move to another server" |
| `squirrel-try <step> (--item <id or address> \| --items newest:<n>\|topic:<name>) [options]` | Runs a step of the pipeline on saved links and saves no result. See "Try a prompt" |
| `squirrel-ytdlp-update` | Installs the newest yt-dlp. It runs each night |
| `squirrel-media-selftest` | Measures yt-dlp and whisper on this server. |
| `squirrel-browser-selftest` | Measures the browser on this server. |
| `bash /usr/local/lib/squirrel/squirrel.sh wait-quiet <seconds>` | Waits until no job runs, for example before an update (`0` = check once). Exit 0 quiet, 1 still busy (prints the kind of each running job and the time since it was queued), 2 the check failed |

Each command in this table answers `--help` and `-h` with its usage and what it does, and changes nothing. A command without arguments stops with exit code 2 when it gets one.

`pct enter` and `pct exec <ctid> --` have no `/usr/local/bin` in their PATH. Use the full path, for example `pct exec <ctid> -- /usr/local/bin/squirrel-status`.

An update unpacks the release into a new folder, runs the migration bundle (as the owner role), grants `squirrel_app` its rights,
switches `current`, restarts `squirrel-web` and `squirrel-worker`, and waits up to 90 seconds for `/health` = 200 with a worker
heartbeat that is newer than the restart. If the new release does not become healthy, it switches back to the previous release and exits with an error.
A rollback does not undo migrations. That is safe because every release works on the schema of the next release (CLAUDE.md, D31).
A release from before the stored settings ignores them: the values in the files on the server count, the Claude token too. A login
or a token that was saved only in the app is not used until you go forward again.
A release from before the stored users (v0.18.0 and older) ignores the user table too: `Auth__AllowedUsers` in `squirrel.env` decides who has access.
A user that an admin added in the app cannot get in, and a user that is blocked or deleted in the app but still in that list gets in again (a deleted user finds no old items).
The update keeps the current, the previous and the newest three release folders.

### Release canary

The canary guest is the owner's x64 host (an Intel i5-3210M, Ivy Bridge). Update it first, before any other guest.
Before a release that changes whisper (the tag in `deploy/build-whisper.sh`, its flags or the model), also run `squirrel-media-selftest` on this x64 guest
after the update and check that whisper prints a transcript. A whisper binary with an instruction that this CPU lacks stops with SIGILL there.
The `build-whisper.sh` check finds such an instruction in CI. The selftest finds one that the check misses.

## Try a prompt

`squirrel-try` runs one step of the pipeline on saved links and changes nothing: no row, no file and no job. Use it to see what a changed
prompt gives before you release it, or what a new run would give for a link. Only `root` in the container can run it.

```sh
squirrel-try learnings --items newest:10 --runs 3
squirrel-try things    --item <id or address> --runs 10 --prompt /root/things.article-choose.md
squirrel-try learnings --items topic:agentic-os --against stored
```

| Part | Meaning |
|---|---|
| step | `summarise`, `distil`, `things`, `learnings`, or `extracts.<name>` for a kind with a prompt file |
| `--item <id or address>` | One link |
| `--items newest:<n>` or `--items topic:<name>` | The newest links, or the links of a topic. A link that the step cannot run is skipped |
| `--runs <n>` | Runs for each link (default 1) |
| `--prompt <file>` | This file replaces the prompt file with the same name, for this command only. The name is that of a file in `src/Squirrel.Pipeline/Prompts`, for example `learnings.extract.md` |
| `--against stored` | Shows for each run what is new, gone and changed next to what is stored |
| `--owner <provider:userId>` | The links of another user. Without it: the links of the instance owner |
| `--json <file>` | Also writes the results to this file (0600): for each run the result, the calls, the characters, the seconds and the errors |
| `--yes` | Do not ask before the first call |
| `--no-wait` | Do not wait for the jobs of the worker (also with `--cases`) |

- It first says the most calls to Claude Code that it can make, and asks to go on. It refuses a command of a step that can make more than 200 calls.
  These calls use your Claude plan.
- It makes one call at a time. Before a call it waits while a job of the worker is due or running. It does not wait for a job that is planned for later, such as a new try after a failure.
- After 10 minutes of one wait it tells you about `--no-wait`. With `--no-wait` the calls run at the same time as those of the worker on your Claude plan: a usage limit can come sooner, and the jobs of the worker then wait for it.
- A usage limit, a refused login or Ctrl-C stops it. It shows the runs that were done, and writes the JSON file.
- The step `learnings` also shows the facts that it finds on the link.
- The step `extracts.<name>` runs one kind (`docs/extraction.md`, "Add a kind of extract").
- The step reads what is stored for the link, so nothing is fetched. The step `things` is different: its finders ask the web again.
- It prints texts of your saved links on the terminal and writes them to no log. Delete the JSON file when you do not need it.

### Score the extraction

`squirrel-try --cases` runs the pipeline on a set of links with known answers and shows a score for each link and step. It changes nothing on the server.

```sh
squirrel-try --cases
squirrel-try --cases --runs 3 --prompt /root/learnings.extract.md
```

The command says how many calls the whole run needs and asks once; above 200 calls it runs in batches. A usage limit, a refused login or Ctrl-C stops it, and it says how to go on: `--resume <file>` runs only what is left. Without a GitHub token GitHub allows few requests, so give one in the environment:

```sh
read -rs GitHub__Token && export GitHub__Token
squirrel-try --cases --runs 5 --resume /root/cases-progress.json
```

The first run reads the texts of the links and keeps them in `/var/lib/squirrel/cases/`. Later runs use them again; `--fetch` reads them again. The last lines compare the score with the last score of `docs/extraction-scores.md` and give the row to add there (no row with `--prompt`). The fields of a case file and the rules of the score are in `docs/pipeline-contract.md` ("Score the extraction").

## Change the config

Run the installer again in the container with the changed values. Values you do not give stay as they are, and so does the database password.
Without `--from`, the release does not change. The installer restarts `squirrel-web` and `squirrel-worker` and waits for `/health`.

```bash
pct exec <ctid> -- env SQUIRREL_HOSTNAME=squirrel.example.com bash /usr/local/lib/squirrel/squirrel-install.sh
```

In `pct enter <ctid>`, the same command without `env` asks for the port, with the current value as the default. The nginx address changes on the Settings page.

An admin can also save the public host address, the logins, the Claude Code token and the media settings on the Settings page. A saved value wins over the files that the installer writes, so a re-run has no effect on that value while it is saved (README.md, "Stored settings and precedence"). A saved public address does not change nginx or the OAuth apps: change those yourself.

A new client id or secret of a login provider goes in under **Sign-in**, **Change app** (README.md, "Set up a login provider"). If a saved value stops the sign-in (for example a client secret that expired) and you cannot sign in, enter a new one in the setup page (see "Open setup again").
To go back to the server value instead, remove the saved value in the container and restart the services:

```bash
su -s /bin/sh postgres -c "psql -d squirrel -c \"DELETE FROM instance_settings WHERE name = 'github.clientSecret'\""
systemctl restart squirrel-web squirrel-worker
```

## OneDrive

Squirrel reaches OneDrive as an app that is registered at Microsoft. The client id of that app is not a secret. The app of the release is only for OneDrive. Your own app can also do the sign-in (README.md, "Register the Microsoft (Entra) app").

- **In the release.** The release workflow writes the repository variable `ONEDRIVE_CLIENT_ID` (GitHub Actions variable) into `OneDrive:ClientId` of `app/appsettings.json` and `worker/appsettings.json`. An install of such a release needs no setting. An empty variable gives a release without OneDrive. A value that is not a GUID stops the release.
- **Your own app.** It wins over the app of the release:

  ```bash
  pct exec <ctid> -- env SQUIRREL_ONEDRIVE_CLIENT_ID=<client id> bash /usr/local/lib/squirrel/squirrel-install.sh
  ```

  The installer writes the line `OneDrive__ClientId` to `/etc/squirrel/squirrel.env` and `/etc/squirrel/worker.env`. Updates, later runs of the installer, and an export with its import keep it. A value that is not a GUID stops the installer. To go back to the app of the release, remove the line from both files and run the installer again.

### Register the app at Microsoft

1. Open the [Microsoft Entra admin center](https://entra.microsoft.com), **App registrations**, **New registration**.
2. Name: `Squirrel`. OneDrive names the folder of the app after it.
3. Supported account types: **Personal accounts only**. Set no redirect address. Press **Register**.
4. **Authentication**: allow public client flows.
5. **API permissions**: Microsoft Graph, delegated permissions `Files.ReadWrite.AppFolder` and `offline_access`. Remove each other permission.
6. **Branding & properties**: the addresses of your website, your privacy statement and your terms of service.
7. **Overview**: copy the **Application (client) ID**.

## Add a user

`SQUIRREL_ALLOWED_USERS` only fills the empty user table. After that, an admin adds users in the app, with no restart and no file on the server.
Log in as an admin and open **Settings** in the account menu, behind the avatar at the top right.

- **GitHub user:** type the GitHub name in **Add by GitHub name** and press **Add**. The server looks the name up at GitHub.
- **Microsoft user (or a GitHub user):** the person logs in at `https://<host>/` and presses **Ask for access**. Then press **Accept** under **Requests**.

For roles, block, delete and the last-admin rule, see README.md, "Users and roles".

A person who has a user here and wants to sign in with another account does not ask for access: see "Move from GitHub to Microsoft".

## Move from GitHub to Microsoft

You keep your user, so you keep your links, topics, learnings, access tokens, OneDrive connection and role. The instance owner stays the same person. No setting and no file on the server changes for this. The server needs a release after v0.26.0.

An admin does step 1 once for the server:

1. Register the Microsoft app (README.md, "Register the Microsoft (Entra) app"). Open Squirrel, sign in with **GitHub**, open **Settings** and, under **Sign-in**, press **Set up** at Microsoft. Do the three steps and press **Save and continue** (README.md, "Set up a login provider"). The web host restarts and you sign in with your Microsoft account. Keep the GitHub app as it is. Then go to step 4.

Each user does the other steps:

2. Sign in with **GitHub**, as before. Do not sign in with Microsoft first. When you did, log out.
3. Open **Settings**. Under **Sign-in**, press **Connect account** at Microsoft and sign in with your Microsoft account. You have 10 minutes.
4. Read the result:
   - **Microsoft added**: go to step 5.
   - A question whether to bring the two together: that Microsoft account is a user of its own here. Press **Bring together** when its links must join yours. It cannot be undone. Two links of the same page both stay. That user is removed, and its OneDrive connection too: its notes stay in its OneDrive, and the links are written to yours. When you had no connection, connect again under **Obsidian**.
   - **That account can not be added to yours. Nothing was changed.**: the other user is blocked or declined, or the account was the removed first login of another user. An admin can unblock or delete that user. A delete removes its links.
5. Log out and sign in with **Microsoft**. Check that your links are there.
6. To stop the GitHub account: open **Settings** and press **Remove** at GitHub. From then on only Microsoft opens your user. Without this step, both accounts work.

### Back to GitHub

Do the same steps the other way around: sign in with Microsoft, press **Connect account** at GitHub under **Sign-in**, sign in with GitHub, and then **Remove** at Microsoft when you want. A login that you removed can be added again. The GitHub app must still be set up on the server.

### What an older release does

The releases up to v0.26.0 do not know added logins. After a rollback to such a release:

- The first account of your user (here GitHub) works, also when you removed it.
- The added account (here Microsoft) is a stranger. Do not press **Ask for access** with it: an accepted request makes a second user with no links. When that happened and you did not remove GitHub, add Microsoft again after the update and bring the two together.
- A user that was brought together stays gone. Its links are in your user.
- A Microsoft app for **Personal Microsoft accounts only** does not sign in. Keep the GitHub app set up as long as you can go back.
- The added and removed logins stay stored and apply again after the update.

## Replace the Claude token

The token is valid for one year. Replace it in the app:

1. On a machine where you are logged in to Claude, run `claude setup-token`.
2. Log in to Squirrel as an admin and open **Settings** (`https://<host>/settings.html`).
3. Under **Claude**, paste the token and press **Save**.

The web host restarts at once. The worker finishes its current job, restarts and uses the new token. The items in `blocked-auth` then run again. **Check** and **Save** test only the format of the token, so look at a new item to see that the token works.

The saved token wins over `claude.env`, so `SQUIRREL_CLAUDE_TOKEN` on a re-run has no effect while a token is saved. Without a saved token, you can also write the token to `claude.env`: `pct exec <ctid> -- env SQUIRREL_CLAUDE_TOKEN=<token> bash /usr/local/lib/squirrel/squirrel-install.sh`.

## The settings key file

`/etc/squirrel/settings.key` is 32 random bytes that encrypt the settings saved in the app (D119). The installer and each update make it when it is missing, and never replace it. It is not in the database, so a database dump alone reveals no saved secret.

- A vzdump of the container holds the key file and the database. A restore of the whole container keeps the saved settings.
- A `pg_dump` in `/var/backups/squirrel` does **not** hold the key file. To restore such a dump on another container, you also need the key file. Copy it on the Proxmox host and store it like a secret, apart from the dumps: `pct pull <ctid> /etc/squirrel/settings.key squirrel-settings.key`.
- To put the key back:

  ```bash
  pct push <ctid> squirrel-settings.key /etc/squirrel/settings.key --perms 0640
  pct exec <ctid> -- chown root:squirrel-settings /etc/squirrel/settings.key
  pct exec <ctid> -- systemctl restart squirrel-web squirrel-worker
  ```

**A restore without the key file** (a new container has a new key): the server starts, but it cannot decrypt the saved settings. They count as not saved, and `web.log` and `worker.log` name each one in a warning. The values in the files on the server count:

- A login, a public address or a Claude token that was saved only in the app is gone. When nobody can sign in, run the installer again with the login values (see "Change the config").
- Media that was switched on only in the app is off.
- Log in as an admin and save each setting again on the Settings page. The new key encrypts it.

## Backups (D37)

- Inside the LXC: a nightly `pg_dump` (custom format) in `/var/backups/squirrel`, owner `postgres`, folder 0700, files 0600, the newest 14 are kept
  (`SQUIRREL_KEEP_BACKUPS`). Restore: `su -s /bin/sh postgres -c 'pg_restore --clean --if-exists -d squirrel <file>'`, then `systemctl restart squirrel-web squirrel-worker`. A dump does not hold the settings key file (see "The settings key file").
- On the host: the vzdump job that `ct/squirrel.sh` offers (daily, keep 7 daily and 4 weekly). Or create one in Datacenter > Backup.
- Dumps and vzdump archives hold the cookie keys and the saved settings (encrypted), and vzdump archives also hold the OAuth secrets and the settings key file. Store them like secrets.
- Do one restore test before real use.
- Record the expiry dates: the Entra client secret (at most 24 months) and the Claude token (1 year, D20; see "Replace the Claude token").

## Move to another server

### In the browser

No shell is needed on either server.

1. Install Squirrel on the new server (see "Install"), with the same release or a newer one. You do not have to set up a login: the export brings it.
2. On the old server, sign in as an admin and open Settings. Under "Backup and move", choose a password of at least 12 characters and press "Make the file". Press "Download" when the file is ready. The server deletes the file after the download, or after 1 hour.
3. Open the setup link of the new server, choose "Bring over another Squirrel", and give the file and its password. Keep the page open until it says what arrived.
4. Stop the old server, so that only one server runs the jobs.
5. Point nginx to the address of the new server.
6. Sign in as before, and delete each copy of the file.

A wrong password changes nothing: type it again. The setup page takes a file only into a server without items or an admin.

### In a shell

`squirrel-export` makes one file that holds the whole Squirrel, protected with a password (D880). The file also works on a server with another CPU type, for example from arm64 to x64. The server keeps running during the export. The export has no OneDrive sign-in: on the new server, each user connects OneDrive again.

1. On the Proxmox host, enter the container: `pct enter <ctid>`.
2. Run `squirrel-export`. Type a password of at least 12 characters two times. The file is `/root/squirrel-<yyyymmdd-hhmmss>.squirrel`, or the path that you give as `squirrel-export <file>`. The command never overwrites a file.
3. Leave the container and copy the file to the host with the `pct pull` line that the command prints.

Without a terminal, the command reads the password from standard input.

The file holds:

| Part | Content |
|---|---|
| `manifest.json` | the format, the Squirrel version, the last migration, the time, and the number of items, topics, users and research |
| `database.dump` | the whole database (`pg_dump --format=custom`) |
| `settings.key` | the key of the settings that are saved in the app |
| `files.env` | from the files of the server: the public address, the logins with their secrets, the allowed users, the extension origins, the knowledge owner, the Claude token, media and speech, your own OneDrive client id |

It does not hold the database passwords, the nginx address, the port, paths or other values of this one server. A value that you added by hand to an env file under another name is not in it either.

Treat the file and the password as secrets, and delete each copy after the move. Nobody can open the file without the password.

#### Import on the new server

Install Squirrel on the new server first (see "Install"), with the same release or a newer one. You do not have to set up a login: the export brings it.

1. On the new Proxmox host, copy the file into the container: `pct push <ctid> <file> /root/<file>`.
2. Enter the container: `pct enter <ctid>`.
3. Run `squirrel-import /root/<file>` and type the password of the export.

The command shows what the export holds and what the server holds. A server that already has items or an admin is refused. `squirrel-import --replace /root/<file>` replaces all of it after you type `replace`.

The command restores the export into a new database while the old one stays in use. Then it stops the services for a short time, puts the export in place and checks the health. When a step fails or you stop the command, the old data and settings run again. An export of a newer Squirrel is refused: run `update` first.

The nginx address, the port, the database passwords and the paths of the new server stay. Before the change, the command makes a backup in `/var/backups/squirrel/` and copies `settings.key` and the env files to `/var/backups/squirrel-import/`. After a good import, the command makes the backup again from the old database, so that it also holds the items that arrived during the import. When this fails, the old database stays as `squirrel_before_import_<time>`.

The copies in `/var/backups/squirrel-import/` hold secrets. The command keeps the last 5 folders. A failed import removes its folder when the old data and settings run again.

The command runs the SQL of the export as the database owner of Squirrel. Import only a file that you made with `squirrel-export`.

After the import:

1. Stop the old server, so that only one server runs the jobs.
2. Point nginx to the address of the new server.
3. Only when the public address changes: set the new address in the settings of Squirrel, and change the callback address of the login.
4. Delete each copy of the export file.

Without a terminal, the command reads the password from the first line of standard input and the word `replace` from the second line.

## nginx and Cloudflare (D27, D38)

Both paths enter through nginx: pihole sends the host name to nginx on the LAN, and the Cloudflare tunnel sends it to nginx from outside.

nginx (TLS with Let's Encrypt as today):

```nginx
# Outside the server block (http context): the Connection header for /api/live (WebSocket).
map $http_upgrade $connection_upgrade {
    default upgrade;
    ''      close;
}

server {
    listen 443 ssl;
    server_name squirrel.example.com;
    # ssl_certificate / ssl_certificate_key: your Let's Encrypt files

    location / {
        proxy_pass http://<lxc ip>:8080;
        proxy_http_version 1.1;
        proxy_set_header Upgrade           $http_upgrade;
        proxy_set_header Connection        $connection_upgrade;
        proxy_set_header Host              $host;
        proxy_set_header X-Forwarded-For   $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_set_header X-Forwarded-Host  $host;
    }
}
```

Cloudflare Zero Trust:

1. Tunnel > Public hostname: `squirrel.example.com` → service `https://<nginx ip>:443`. Set **Origin Server Name** to the host name,
   so that the certificate matches.
2. Do **not** add an Access application or policy for this host name. A login in front of the PWA breaks the install and the background sync.
   The app does the login itself.

Then check from outside: `https://<host>/health` → 200, `https://<host>/.auth/me` → `{"clientPrincipal":null}`, and
an anonymous `POST https://<host>/api/captures` → 401.

## Limits of the local test

`deploy/test/test-install.sh` runs the installer in a Docker container (Ubuntu 24.04, systemd as PID 1) that stands in for the LXC. It has three parts (`install`, `update`, `move`) that each run alone: `deploy/test/test-install.sh --part <name>`, and
`--list` prints them. The head of the script says which part to run for which change.

- `ct/squirrel.sh` runs only with `--dry-run` (no Proxmox). The test checks that the install passes `--version <tag>` into the container
  and that `--update` changes nothing. `deploy/test/test-ct.sh` checks the list of installed containers with a stubbed `pct`.
  `shellcheck` checks the rest.
- The test tarballs are built locally, so they have no attestation. The test installs them with `--skip-provenance`.
  It checks with the real `cosign` and a real GitHub attestation bundle (`deploy/test/other-artifact.sigstore.json`, from a manual
  `release` run) that the install and `squirrel-update` refuse a tarball without a bundle or with the bundle of another file,
  and that a refused install leaves nothing installed.
- `squirrel-update` runs against a fake github.com on loopback (`SQUIRREL_GITHUB_URL`) that answers 403 to each API request: latest
  release, "already current", a release with an older tarball, a missing tag, no answer, 403, 429, and a newest release that is no
  version. The same fake serves the update from the app and `squirrel-install.sh --version`. The real github.com and a tag attestation
  are first used by a release.
- The test token is not a real Claude token, so no summary runs in the test.
- `squirrel-os-upgrade` runs once with a changed package: the test downgrades `libicu74` to the Ubuntu 24.04 release version first (the D70 rule: PostgreSQL restarts and the collations refresh).
