# Squirrel on Proxmox (self-hosted target)

One command on the Proxmox VE host creates an unprivileged Alpine LXC and installs Squirrel in it (DESIGN.md D32–D34, D37).
The style follows the community-scripts Proxmox helpers, but the code is our own and loads nothing from them.

| File | Runs on | Does |
|---|---|---|
| `ct/squirrel.sh` | Proxmox host | Gets the release, asks for the config, creates the LXC (`pveam`, `pct`), runs the installer in it, offers a backup job (`pvesh`) |
| `install/squirrel-install.sh` | the LXC | Packages, PostgreSQL, config files, firewall, cron jobs, log rotation, first release. Idempotent |
| `install/squirrel.sh` | the LXC | `squirrel-update`, `squirrel-rollback`, `squirrel-status`, `squirrel-backup`, `squirrel-os-upgrade` |
| `install/squirrel-web.initd` | the LXC | OpenRC service `squirrel-web` |
| `install/squirrel-worker.initd` | the LXC | OpenRC service `squirrel-worker` (fetch, extract, Claude Code summary) |

## Before you start

1. Create the OAuth apps (README.md, "Register the Microsoft (Entra) app" and "Register the GitHub OAuth app").
   Callback URLs: `https://<host>/signin-oidc` (Microsoft) and `https://<host>/signin-github` (GitHub).
2. Know the nginx IP address. The firewall in the LXC lets only this address in, and the app trusts forwarded headers only from it.
3. Pick a release tag, for example `v0.1.0`. A release is the file `squirrel-<version>-linux-musl-x64.tar.gz` and its `.sha256`.
   The `release` workflow builds it: a tag `v*` publishes a GitHub release with a build provenance attestation;
   a manual run gives a workflow artifact only (no attestation).
4. Install the GitHub CLI 2.49 or later on the Proxmox host (`gh attestation verify` checks the provenance), or check the
   tarball on another machine (see B).
5. Create a Claude Code token on a machine where you are logged in to Claude: `claude setup-token`. It is valid for one year (D20).

## Install

The trust chain (INST-1): the script comes from a **tag**, not from a branch; the release is the one with the **same tag**
(there is no "latest"); the `.sha256` file must be there and match; and `gh attestation verify` proves that this repository's
`release` workflow built the tarball. Any failure stops the script.

**A. Download on the host.** Use the same tag twice:

```bash
TAG=v0.1.0
bash -c "$(curl -fsSL https://raw.githubusercontent.com/droosma/squirrel/$TAG/deploy/proxmox/ct/squirrel.sh)" _ --version "$TAG"
```

While the repository is private, export `GITHUB_TOKEN` (a fine-grained token for `droosma/squirrel` with **Contents: read-only**)
and fetch the script through the API instead:
`curl -fsSL -H "Authorization: Bearer $GITHUB_TOKEN" -H "Accept: application/vnd.github.raw" "https://api.github.com/repos/droosma/squirrel/contents/deploy/proxmox/ct/squirrel.sh?ref=$TAG"`.
The token stays on the host: the container gets only the tarball.

**B. Copy the tarball.** Download the release files on your PC, check them there, copy them to the host, then:

```bash
gh attestation verify squirrel-0.1.0-linux-musl-x64.tar.gz --repo droosma/squirrel   # on your PC
mkdir -p /root/squirrel-src && tar -xzf squirrel-0.1.0-linux-musl-x64.tar.gz -C /root/squirrel-src deploy
bash /root/squirrel-src/deploy/proxmox/ct/squirrel.sh --tarball /root/squirrel-0.1.0-linux-musl-x64.tar.gz --skip-provenance
```

Keep the `.sha256` file next to the tarball: the script checks it. Use `--skip-provenance` only when you ran
`gh attestation verify` yourself. A workflow artifact has no attestation.

Add `--dry-run` to see every `pveam`, `pct` and `pvesh` command without running it.

### Defaults and overrides

Set an environment variable before the command to change a default, for example `var_ram=6144 var_net=192.168.1.50/24 var_gateway=192.168.1.1 bash ...`.

| Variable | Default | Meaning |
|---|---|---|
| `var_cpu` | `2` | CPU cores |
| `var_ram` | `4096` | Memory in MB. Claude Code needs at least 4 GB |
| `var_swap` | `512` | Swap in MB |
| `var_disk` | `8` | Root disk in GB |
| `var_version` | `3.23` | Alpine version. If no template exists, the newest Alpine template is used |
| `var_unprivileged` | `1` | Unprivileged container. Nesting is always off (D32) |
| `var_hostname` | `squirrel` | Container host name |
| `var_ctid` | next free id | Container id |
| `var_storage` | `local-lvm` | Storage for the root disk |
| `var_template_storage` | `local` | Storage for the template |
| `var_bridge` | `vmbr0` | Network bridge |
| `var_net` | `dhcp` | `dhcp` or a static address such as `192.168.1.50/24`. Use a static address or a DHCP reservation: nginx needs a fixed target |
| `var_gateway` | empty | Gateway for a static address |
| `var_backup` | `ask` | `yes`, `no` or `ask`: a daily vzdump job for the container |
| `var_backup_storage` | `local` | Storage for the vzdump job |
| `var_backup_schedule` | `03:00` | Schedule of the vzdump job |

### Questions

The script asks these questions on the host. An environment variable with the same name skips the question (unattended install).

| Variable | Question |
|---|---|
| `SQUIRREL_HOSTNAME` | Public host name, for example `squirrel.example.com`. Required |
| `SQUIRREL_NGINX_IP` | nginx IPv4 address. Required |
| `SQUIRREL_PORT` | App port. Default `8080` |
| `SQUIRREL_ALLOWED_USERS` | Allow-list, comma-separated immutable ids such as `github:12345678` (D35). Empty is allowed: log in once, read your id at `/.auth/me`, then set it (see "Change the config") |
| `SQUIRREL_MS_CLIENT_ID`, `SQUIRREL_MS_CLIENT_SECRET` | Microsoft login. Empty: no Microsoft login |
| `SQUIRREL_GH_CLIENT_ID`, `SQUIRREL_GH_CLIENT_SECRET` | GitHub login. Empty: no GitHub login |
| `SQUIRREL_CLAUDE_TOKEN` | Claude Code token from `claude setup-token`. Empty: every summary waits as `blocked-auth` until you set it |
| `SQUIRREL_CLAUDE_VERSION` | Optional. The `claude-code` apk version to pin. Default: the newest in the stable channel |

The answers go into the container in a file with mode 0600. The installer reads the file and deletes it.

## What the installer does

- Packages: `aspnetcore11-runtime`, `postgresql18`, `postgresql18-client`, `nftables`, `ca-certificates`, `tzdata`, `curl`, `bash`, `logrotate`.
  No compilers. An SSH server is removed if the template has one: use `pct enter <ctid>`.
- Claude Code from Anthropic's signed apk repository (stable channel; the key checksum is checked). The installed version is pinned in
  `/etc/apk/world`, and `DISABLE_UPDATES=1` is set in `/etc/claude-code/managed-settings.json`. The worker runs it with a minimal
  environment: the system basics and the Claude Code variables, not the database connection string (INST-2).
- PostgreSQL listens on localhost only. The superuser `postgres` uses peer login; every other login needs a password.
  Two roles with random passwords (INST-2): `squirrel` owns the database and runs the migrations; `squirrel_app` is the role of
  both services and has only `SELECT`, `INSERT`, `UPDATE` and `DELETE` on the tables (the migration history is read-only).
  `squirrel-update` grants these after every migration.
- Two system users without a login shell (INST-2): `squirrel` runs `squirrel-web` (no home, `/var/empty`); `squirrel-worker` runs
  `squirrel-worker` (home `/var/lib/squirrel-worker`, mode 0700, for the Claude Code state).
- Config files in `/etc/squirrel/`. GSS is off in the connection strings, so `krb5-libs` is not necessary.

  | File | Owner, mode | Holds |
  |---|---|---|
  | `squirrel.env` | `root:squirrel` 0640 | web host config, OAuth secrets, the `squirrel_app` password, `AllowedHosts` = the host name, `localhost` and `127.0.0.1` |
  | `worker.env` | `root:squirrel-worker` 0640 | worker config, the Claude Code token, the `squirrel_app` password |
  | `migrate.env` | `root:root` 0600 | the `squirrel` owner password for the migration bundle |

- Releases in `/opt/squirrel/releases/<version>/` (`app/` and `worker/`), owned by root and read-only for the services.
  `/opt/squirrel/current` is a symlink to the active release.
- Firewall (nftables, `/etc/nftables.d/squirrel.nft`) on top of Alpine's default ruleset (inbound policy drop, established traffic, loopback, ICMP):
  - Inbound: TCP from the nginx IP to the app port.
  - Outbound (INST-3): loopback (PostgreSQL), replies, DNS (port 53, also to a resolver on the LAN), DHCP and IPv6 neighbour discovery.
    Then every private, loopback, link-local, CGNAT and multicast address is rejected (`10/8`, `172.16/12`, `192.168/16`, `169.254/16`,
    `100.64/10`, `fc00::/7`, `fe80::/10` and more). Public addresses stay open: apk, Claude Code and the worker's fetches need HTTPS.
    The worker also refuses non-public fetch targets itself (SEC-1).
- Cron (`/etc/periodic/daily`, 02:00): `squirrel-backup`, then `squirrel-os-upgrade` (`apk update && apk upgrade`; when a package changed,
  restart `postgresql`, `squirrel-web` and `squirrel-worker`).
- Logs in `/var/log/squirrel/` (folder `root:root` 0755): `web.log` (owner `squirrel`), `worker.log` (owner `squirrel-worker`),
  `backup.log` and `os-upgrade.log` (root). `/etc/logrotate.d/squirrel` rotates them weekly and keeps 8 compressed files.

## Update and rollback

From the Proxmox host, with the same checks as the install (tag, checksum, provenance):

```bash
bash squirrel.sh --update <ctid> --version v0.2.0
bash squirrel.sh --update <ctid> --tarball /root/squirrel-0.2.0-linux-musl-x64.tar.gz --skip-provenance   # after gh attestation verify
```

The container itself downloads no release. Inside the container (`pct enter <ctid>`):

| Command | Does |
|---|---|
| `squirrel-update --from <tarball>` | Installs the release from a file. The `.sha256` file must be next to it |
| `squirrel-rollback` | Switches back to the previous release. Run it again to go forward |
| `squirrel-status` | Release, services, `/health`, newest backup, the OAuth callback URLs |
| `squirrel-backup` | A `pg_dump` now |

An update unpacks the release into a new folder, runs the migration bundle (as the owner role), grants `squirrel_app` its rights,
switches `current`, restarts `squirrel-web` and `squirrel-worker`, and waits up to 90 seconds for `/health` = 200 with a healthy worker
heartbeat. If the new release does not become healthy, it switches back to the previous release and exits with an error.
A rollback does not undo migrations. That is safe because every release works on the schema of the next release (CLAUDE.md, D31).
The update keeps the current, the previous and the newest three release folders.

## Change the config

Run the installer again in the container with the changed values. Values you do not give stay as they are, and so does the database password.
Without `--from`, the release does not change. The installer restarts `squirrel-web` and `squirrel-worker` and waits for `/health`.

```bash
pct exec <ctid> -- env SQUIRREL_ALLOWED_USERS=github:12345678 bash /usr/local/lib/squirrel/squirrel-install.sh
```

In `pct enter <ctid>`, the same command without `env` asks every question and shows the current value as the default.

## Backups (D37)

- Inside the LXC: a nightly `pg_dump` (custom format) in `/var/backups/squirrel`, owner `postgres`, folder 0700, files 0600, the newest 14 are kept
  (`SQUIRREL_KEEP_BACKUPS`). Restore: `su -s /bin/sh postgres -c 'pg_restore --clean --if-exists -d squirrel <file>'`.
- On the host: the vzdump job that `ct/squirrel.sh` offers (daily, keep 7 daily and 4 weekly). Or create one in Datacenter > Backup.
- Dumps and vzdump archives hold the cookie keys and the OAuth secrets. Store them like secrets.
- Do one restore test before real use.
- Record the expiry dates: the Entra client secret (at most 24 months) and the Claude token (1 year, D20).
  To replace the token: `pct exec <ctid> -- env SQUIRREL_CLAUDE_TOKEN=<token> bash /usr/local/lib/squirrel/squirrel-install.sh`.

## nginx and Cloudflare (D27, D38)

Both paths enter through nginx: pihole sends the host name to nginx on the LAN, and the Cloudflare tunnel sends it to nginx from outside.

nginx (TLS with Let's Encrypt as today):

```nginx
server {
    listen 443 ssl;
    server_name squirrel.example.com;
    # ssl_certificate / ssl_certificate_key: your Let's Encrypt files

    location / {
        proxy_pass http://<lxc ip>:8080;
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

`deploy/test/test-install.sh` runs the installer in a Docker container that stands in for the LXC. See the comments in that script.
It cannot check `ct/squirrel.sh` itself (no Proxmox, no release with an attestation yet): that script is checked with `shellcheck`
and `--dry-run` only. The test token is not a real Claude token, so no summary runs in the test.
