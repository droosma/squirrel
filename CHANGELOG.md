# Changelog

All notable changes to Squirrel are in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).
A tag `v<version>` publishes the section `## [<version>]` as the GitHub Release notes (DESIGN.md D57).
Open work is in the GitHub issues: https://github.com/droosma/squirrel/issues (board: https://github.com/users/droosma/projects/1).

## [Unreleased]

### Changed

- .NET 11: the web host, the worker and the migration bundle run on .NET 11 (ASP.NET Core 11, EF Core 11, Npgsql 11).
- The .NET runtime in the LXC (DESIGN.md D58). Alpine 3.23 has no .NET 11, so `aspnetcore11-runtime` comes from Alpine edge
  through the tagged repository line `@edgecommunity` in `/etc/apk/repositories`. Only `aspnetcore11-runtime`,
  `dotnet11-runtime` and `dotnet11-hostfxr` come from edge. The nightly `squirrel-os-upgrade` patches them.
- When an Alpine stable repository has the runtime (Alpine 3.25), `squirrel-os-upgrade` and `squirrel-update` move it from edge
  to stable by themselves. To move the LXC to Alpine 3.25, see "Move to a new Alpine release" in `deploy/proxmox/README.md`.
- `squirrel-update` installs the .NET runtime that the new release needs, before it runs the migrations.

### Fixed

- `squirrel-os-upgrade` stops `squirrel-web` and `squirrel-worker` before it restarts PostgreSQL. Before, OpenRC restarted both
  services together with PostgreSQL, and the second restart failed ("stopped by something else").

### Install and update

- Update from 0.1.0: run `squirrel-update` two times (from the Proxmox host: `bash squirrel.sh --update <ctid>` two times).
  The first run is the 0.1.0 script. It installs the new scripts, but not the .NET 11 runtime, so the migration bundle
  does not start (".NET" lists the framework `Microsoft.NETCore.App` 11.0.0 as missing). The update stops, and 0.1.0 keeps
  running. The second run uses the new script: it installs the runtime, runs the migrations and switches to the new release.
  `deploy/test/test-update-from-v0.1.0.sh` tests this path with the real 0.1.0 GitHub Release.
- `aspnetcore10-runtime` stays installed, so `squirrel-rollback` to 0.1.0 still works. Remove it with
  `apk del aspnetcore10-runtime` when you no longer need that rollback.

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

[unreleased]: https://github.com/droosma/squirrel/compare/v0.1.0...HEAD
[0.1.0]: https://github.com/droosma/squirrel/releases/tag/v0.1.0
