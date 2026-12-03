# Local development: Aspire AppHost, Docker Compose or the scripts: options

Issue: https://github.com/droosma/squirrel/issues/31. Status: options note. It picks no option. The owner decides.
Date: 2026-12-02. Scope: docs only. No product code changed. PR proof: not applicable (docs only).

Labels: **[repo]** = checked in this repo (file:line). **[source]** = read in a primary source (URL given). **[check]** = I ran it today. **[assumption]** = not verified.

## 1. What happens today

- Three PowerShell scripts do local setup: `scripts/setup-local.ps1`, `run-local.ps1`, `stop-local.ps1`. [repo]
- `setup-local.ps1` starts three Docker containers: Azurite, the Cosmos emulator (vNext) and Postgres 17. `scripts/setup-local.ps1:24-33`. [repo]
- It creates the queues `captures` and `captures-poison` with the Azure CLI (`az`). `scripts/setup-local.ps1:40-43`. [repo]
- It creates the Cosmos database and container with `cosmoshell.sh` in the container. `scripts/setup-local.ps1:44`. [repo]
- It applies the EF Core migrations with `dotnet ef database update` from the pinned tool `dotnet-ef` 10.0.15. `scripts/setup-local.ps1:48-49`, `dotnet-tools.json`. [repo]
- It writes `src/Squirrel.Api/local.settings.json` for the Functions host. `scripts/setup-local.ps1:53-61`. [repo]
- `run-local.ps1` starts the Functions host (`func`, port 7071) and the SWA CLI (port 4280). It needs Windows paths and `Start-Process -WindowStyle Hidden`. `scripts/run-local.ps1:10-21`. Logs go to `scripts/logs/`, one file per process. [repo]
- `stop-local.ps1` stops the processes with `taskkill`. That command exists only on Windows. `scripts/stop-local.ps1:7`. [repo]
- None of the three scripts starts the self-hosted web host (`Squirrel.Api.Web`) or the worker (`Squirrel.Worker`). The README tells the developer to run them by hand with `dotnet run --launch-profile postgres`. `README.md:85-90`, `README.md:103`. [repo]
- The `postgres` launch profiles hard-code `Host=127.0.0.1;Port=5433;...;Password=squirrel`. `src/Squirrel.Api.Web/Properties/launchSettings.json:14-20`, `src/Squirrel.Worker/Properties/launchSettings.json:4-12`. [repo]
- The two hosts read the connection string from the key `Postgres:ConnectionString`. `src/Squirrel.Adapters/AdapterServices.cs:24`. They pick adapters with `Store:Provider` and `Queue:Provider`. `src/Squirrel.Adapters/AdapterServices.cs:22`, `:30`. [repo]
- Production applies migrations with an EF migration bundle (`efbundle`), not with `dotnet ef`. `deploy/build-release.sh:22`. [repo]
- The web host adds a `/health` check named `migrations` that fails while a migration is pending. `src/Squirrel.Api.Web/HostSetup.cs:41-43`, `:161-164`. [repo]
- The worker refuses `Store:Provider = Cosmos`. D47: Azure is capture-only. `src/Squirrel.Worker/WorkerSetup.cs:16-19`, `DESIGN.md:136`. [repo]
- The worker runs the local `claude` CLI as a child process. `src/Squirrel.Pipeline/ProcessClaudeCli.cs:37`, `src/Squirrel.Worker/appsettings.json` (`Claude:Path`). [repo]
- The fake login works only in Development and only in a Debug build. `src/Squirrel.Api.Web/SquirrelAuth.cs:31-38`. `appsettings.Development.json` turns it on and sets the allowed user `aad:dev-user`. [repo]
- The web host serves the PWA from `Web:Root` = `../../web`. `src/Squirrel.Api.Web/appsettings.Development.json`. [repo]
- The hosts have no OpenTelemetry package today. I searched `src/` for `OpenTelemetry`: no match. [repo] [check]
- The tests already start their own Postgres, Cosmos and Azurite containers with Testcontainers. `tests/Squirrel.Adapters.Tests/TestServers.cs:11-23`. They can use a running Postgres through `SQUIRREL_TEST_POSTGRES`. [repo]
- The phone test used `devtunnel host -p 4280 --protocol http --allow-anonymous`. An authenticated tunnel failed, because Chrome fetches the manifest without the tunnel cookie. `PROGRESS.md:38-41`, `DESIGN.md` D27. [repo]
- Every project targets `net10.0`. `global.json` pins SDK 10.0.404. Issue #3 asks to move to .NET 11 (released 2026-11-10 per the issue). [repo]
- Docker is installed on this machine (Docker Engine 29.10.1). The .NET SDK here is 10.0.404. `aspire` and `devtunnel` are not installed. [check]

## 2. Cheap checks

Run 2026-12-02. [check] unless noted.

| Question | Result |
|---|---|
| Which Aspire version is current? | 17.0.0, released 2026-11-17. [source] https://aspire.dev/support/ , https://aspire.dev/whats-new/aspire-17/ . NuGet: `Aspire.Hosting.AppHost` 17.0.0 published 2026-11-18. [check] |
| Does Aspire 17 support .NET 11? | The `Aspire.Hosting.AppHost` and `Aspire.Hosting.Testing` 17.0.0 packages list the target frameworks `net10.0` and `net11.0`. The Postgres, Azure Storage, Cosmos and Dev Tunnels packages list `net10.0` only. [check] NuGet registration API. The docs say Aspire 17 needs the .NET 10 SDK for a C# AppHost and "can run applications targeting .NET 8.0 or later". [source] https://aspire.dev/get-started/prerequisites/ . I did not find a page that says ".NET 11 is supported". |
| Is .NET 10 enough for an AppHost? | Yes. I built a throw-away AppHost (net10.0, SDK 10.0.404) outside the repo. It had `Aspire.Hosting.AppHost`, `.PostgreSQL`, `.Azure.Storage`, `.DevTunnels` and `.Dotnet` 17.0.0, and two `AddDotnetProject` resources that point at `Squirrel.Api.Web.csproj` and `Squirrel.Worker.csproj`. It restored and built with 0 warnings and 0 errors. I did not run it. |
| Does the old `AddProject<Projects.X>` still work? | It does not compile in a plain `Microsoft.NET.Sdk` AppHost: no `Projects` namespace. It is also marked obsolete in 17 ("Use AddDotnetProject(name, path) from the Aspire.Hosting.Dotnet package"). [check] The what's-new page says the same. [source] https://aspire.dev/whats-new/aspire-17/ |
| How long does Aspire support a version? | "At any time, only the latest release of Aspire is supported by Microsoft." Support for 17.0 ends when the next major or minor version ships. [source] https://aspire.dev/support/ . In 2026 the minors came every 1 to 3 months: 13.1 Dec 2025, 13.2 Mar, 13.3 May, 13.4 Jun, 13.5 Aug, 13.6 Sep, 17.0 Nov. [source] same page. The page also says "roughly a new major release every year". |
| Is it free to use? | MIT license. [source] https://github.com/microsoft/aspire ; NuGet nuspec. [check] |
| How do I install the CLI? | `curl -sSL https://aspire.dev/install.sh \| bash`, or `dotnet tool install -g Aspire.Cli`, or brew, npm, winget. [source] https://aspire.dev/get-started/install-cli/ . I did not install it. |
| Which container runtime does Aspire need? | Docker or Podman (`ASPIRE_CONTAINER_RUNTIME=podman`). [source] https://aspire.dev/get-started/prerequisites/ |
| Is there a documented way to run EF migrations before the hosts? | Yes. A separate worker project applies the migrations. The API then uses `.WithReference(migrations).WaitForCompletion(migrations)`. [source] https://aspire.dev/integrations/databases/efcore/migrations/ . That page builds the migration service on the app's `DbContext`. Squirrel's migrations are in `Squirrel.Adapters` and run in production through the bundle. How Squirrel would call it is an [assumption]. |
| Is there an Azurite and Cosmos story? | Azurite: `AddAzureStorage("storage").RunAsEmulator().AddQueues("queues")` is documented. [source] https://aspire.dev/integrations/cloud/azure/azure-storage-queues/azure-storage-queues-host/ . Whether it creates the queue names `captures` and `captures-poison`, and whether the Cosmos vNext emulator runs through `RunAsEmulator()`, I did not verify. [assumption] |
| Dev tunnels? | `Aspire.Hosting.DevTunnels` 17.0.0 exists. `AddDevTunnel(...).WithReference(web)`. "By default, the tunnel requires authentication"; `WithAnonymousAccess` opens it. It needs the `devtunnel` CLI and `devtunnel user login`. [source] https://aspire.dev/integrations/devtools/dev-tunnels/ . The repo's own phone test says an authenticated tunnel breaks PWA install (see section 1). So the tunnel would need anonymous access. |
| Test host? | `Aspire.Hosting.Testing` and `DistributedApplicationTestingBuilder` start the AppHost from a test. Closed-box only: "doesn't enable scenarios for mocking, substituting, or replacing services in dependency injection". [source] https://aspire.dev/testing/overview/ |
| What does ServiceDefaults add? | `AddServiceDefaults()` sets up OpenTelemetry metrics and tracing, default health check endpoints, service discovery, and HttpClient service-discovery config. The template is a `net10.0` library with `Microsoft.Extensions.Http.Resilience`, `Microsoft.Extensions.ServiceDiscovery` and OpenTelemetry packages. [source] https://aspire.dev/get-started/csharp-service-defaults/ |
| Do console logs reach the dashboard without ServiceDefaults? | The AppHost captures the console output of the processes it starts, and the home page says the dashboard shows console logs of every resource. [source] https://aspire.dev/ . Traces and metrics need the host to export OpenTelemetry. [source] https://aspire.dev/dashboard/standalone/ . That ServiceDefaults is not needed for the console logs is my reading. [assumption] |
| Does Squirrel's fetch client go through `IHttpClientFactory`? | No. `new HttpClient(GenericHttpFetch.CreateHttpHandler(fetch))`. `src/Squirrel.Worker/WorkerSetup.cs:36`. If ServiceDefaults sets resilience or discovery defaults on factory clients only, the fetch client is untouched. [assumption] This matters because the handler enforces the SSRF guard (`ConnectCallback`, `src/Squirrel.Pipeline/GenericHttpFetch.cs:70`). |
| Does it work end to end (containers start, hosts connect, dashboard shows logs)? | Not checked. It needs a run with Docker. I built only. |

## 3. Options

### A. Aspire AppHost (development only)

**What it is.** A new project `Squirrel.AppHost` models Postgres, a migration step, the web host, the worker, and optionally Azurite and Cosmos. One command starts everything: `aspire run`, or F5 in an IDE. A dashboard shows logs of all resources, and traces and metrics when the hosts export OpenTelemetry.

**What it changes in this codebase.**
- New project `Squirrel.AppHost` (net10.0). References the two hosts. Sits outside the shipped release (the release script packs `app worker efbundle deploy`, `deploy/build-release.sh:27`). It must stay out of the build and test of the release artifact. How CI treats it is open. [assumption]
- Connection strings. Aspire injects a connection string as `ConnectionStrings__<name>` [assumption: naming]. The hosts read `Postgres:ConnectionString` (`AdapterServices.cs:24`). Two ways to bridge: the AppHost sets `Postgres__ConnectionString` itself, or the hosts read the Aspire name. The first keeps the hosts unchanged. Aspire 17 has stable APIs for custom connection-string variable names. [source] https://aspire.dev/whats-new/aspire-17/ . I did not test either way. [assumption]
- Provider keys. The AppHost must set `Store__Provider=Postgres` and `Queue__Provider=Postgres` for both hosts, as the launch profiles do now.
- Migrations. Two sub-options:
  1. A small migration project in the AppHost: a console project that references `Squirrel.Adapters` and calls `Database.MigrateAsync()`, run before the hosts with `WaitForCompletion`. This follows the documented pattern. It is new code that exists only for local use.
  2. Run the existing `dotnet ef database update` (or the `efbundle`) as an executable resource. No new migration code. The AppHost would need `dotnet ef` to find the connection string at start; the exact wiring is untested. [assumption]
  The web host's `migrations` health check already fails when a migration is pending (`HostSetup.cs:161`), so `WaitForCompletion` matches the contract the host expects.
- OpenTelemetry. Add a `Squirrel.ServiceDefaults` project (or only the OpenTelemetry packages) and reference it from `Squirrel.Api.Web` and `Squirrel.Worker` only. `Squirrel.Core`, `Squirrel.Adapters` and `Squirrel.Pipeline` stay free of it. That follows the CLAUDE.md rule: target differences live in hosts. Without ServiceDefaults, the console logs still show. [assumption]
- Ports and contract. No change to `docs/capture-contract.md` or `docs/pipeline-contract.md`. No change to ports or adapters.
- Fixed ports. The scripts and launch profiles use fixed ports (Postgres 5433, web 5080). Aspire normally assigns random ports and a random Postgres password. Pinning them is possible but must be set on purpose. [assumption] Tools that use `127.0.0.1:5433` today (README `docker exec ... psql`, the e2e tests under `web/e2e`) would need a check.
- Azure path (D47). Optional resources for Azurite and Cosmos, and a Functions host. Aspire has a Functions integration; I did not check it. [assumption] The Functions host stays a capture-only target. The AppHost must not add pipeline resources for it.
- Worker and the `claude` CLI. The AppHost starts the worker as a normal child process, so it has the developer's PATH and login. This works the same as `dotnet run`. [assumption] Not run.
- Docs. README sections "Web host on PostgreSQL" and "Pipeline worker" would change. `PROGRESS.md:60`, `:108` mention the scripts.
- Optional extras. (a) Dev tunnel for phone tests. It must use anonymous access (see section 2). (b) `Aspire.Hosting.Testing` to start the real stack from a test. The repo already has Testcontainers (`TestServers.cs`) and host tests (`WebHostTests.cs`). The Testing package would cover a different level (full stack), and it is not needed for the options below.

**Cost.**
- Two or three new projects (AppHost, ServiceDefaults, optional migration project). Roughly one small program file for the AppHost. [assumption]
- A new tool for every developer: the Aspire CLI or an IDE workload, plus Docker or Podman (already needed today).
- Release cycle. Only the latest Aspire is supported. A minor ships every 1 to 3 months in 2026. Upgrades are the developer's work. [source] https://aspire.dev/support/ . API churn is real: `AddProject<T>` became obsolete in 17 and `Aspire.AppHost.Sdk` is deprecated. [check] [source] what's-new page.
- Dependabot and `NuGetAudit` (`Directory.Build.props`, warnings as errors for NU1903 and NU1904) will cover the new packages. A vulnerable transitive package in the AppHost would fail the build. `Aspire.Hosting.AppHost` 17.0.0 pulls in Grpc, Google.Protobuf, KubernetesClient and others. [check] nuspec. Whether any has an advisory now: not checked.

**Risks.**
- .NET 11 (issue #3). The core Aspire package lists `net11.0`; the Postgres, Storage, Cosmos and Dev Tunnels packages list `net10.0` only. A `net10.0` library can usually be used from a `net11.0` AppHost. [assumption] Not tested.
- Stryker and coverage in the PR flow (CLAUDE.md) must skip the AppHost. How it is configured today: not checked.
- A new runtime dependency in `Squirrel.Api.Web` and `Squirrel.Worker` (OpenTelemetry, if ServiceDefaults is used). It is development value only, but the packages would ship in the release unless they are conditional. [assumption]
- The fake login needs `ASPNETCORE_ENVIRONMENT=Development` and a Debug build (`SquirrelAuth.cs:31-38`). The AppHost sets Development for projects by default. [assumption]
- Aspire's dashboard login token and its ports are new local surfaces. Local only. [assumption]
- Windows, Linux and macOS all work for the AppHost. [assumption] The old scripts are Windows-only in practice.

**What it rules out later.** Nothing in production. It adds a second way to start the stack, so the scripts can go or stay. If the owner later wants Kubernetes or Azure deploy from the AppHost (`aspire publish`), that is open but is not planned. Production stays the Proxmox native install (issue text, DESIGN.md D24 to D28).

### B. Docker Compose for the dependencies, `dotnet run` for the hosts

**What it is.** A `compose.yaml` starts Postgres (and optionally Azurite and the Cosmos emulator). The developer starts the web host and the worker with `dotnet run --launch-profile postgres`, as the README says today.

**What it changes in this codebase.**
- New file `compose.yaml`. The three containers and ports from `setup-local.ps1:24-33` map one to one. Healthchecks replace `Wait-Until`.
- Migrations stay a manual step: `dotnet ef database update --project src/Squirrel.Adapters --connection ...`. Or a one-shot compose service that runs the `efbundle`; that needs a container image of the bundle and a connection string. [assumption]
- Queues and the Cosmos database: today created with `az` and `cosmoshell.sh`. In Compose they would need init containers or stay manual. Only the Azure path needs them (D47). The self-hosted path uses the Postgres queue and needs none.
- Launch profiles stay as they are: fixed port 5433 and password `squirrel`. No change to hosts, contracts, ports or adapters.
- No OpenTelemetry. Each host logs to its own terminal.

**Cost.** One file. No new project and no new tool beyond Docker. `docker compose` runs the same on Linux, macOS and Windows. Maintenance is low.

**Risks.**
- The developer must start three things in three terminals (compose, web, worker) and apply the migrations by hand. This is the gap the issue names.
- Compose does not start the Functions host and the SWA CLI. The Azure path keeps `func` and `npm`-installed SWA (`scripts/run-local.ps1:10-21`). It stays parked (D47).
- Compose files do not order a host process after a migration. The `/health` check for pending migrations reports it, but the host starts anyway. [repo] `HostSetup.cs:161`.

**What it rules out later.** Nothing. It can sit beside Option A: Aspire can also model an existing compose file (the docs have a "Docker Compose to AppHost" migration page, not read). [source] sidebar of https://aspire.dev/get-started/csharp-service-defaults/

### C. Keep the scripts, make them cross-platform

**What it is.** Keep `setup-local`, `run-local` and `stop-local`. Port them to bash or PowerShell 7 so they run on Linux and macOS. Drop the Cosmos and SWA parts while Azure is parked.

**What it changes in this codebase.**
- `run-local.ps1` and `stop-local.ps1` use Windows-only parts: `$env:LOCALAPPDATA`, `func.exe`, `taskkill`, `-WindowStyle Hidden`. `scripts/run-local.ps1:10-13`, `scripts/stop-local.ps1:7`. They need a rewrite. `setup-local.ps1` is mostly `docker` calls and ports with small edits (`Invoke-WebRequest` and `ConvertFrom-Json` exist in pwsh 7).
- If the Cosmos and SWA parts go, `az`, `func`, Node and `scripts/package.json` are no longer needed for local work. `setup-local.ps1:40-46`, `:53-70`, `scripts/package.json`. The README section "Functions host + SWA CLI (Azure target)" would shrink or go. `README.md:126-141`.
- The scripts could also start the web host and the worker. Today they do not (see section 1). That would be new.
- No change to hosts, contracts, ports or adapters.

**Cost.** Smallest change. No new dependency. No new framework to upgrade.

**Risks.**
- No dashboard, no shared log view. Each process logs to its own file, as now. A merged log view would be new work. [assumption]
- A script that starts processes and tracks their ids is fragile (the pid file, background processes). Both are cross-platform problems that Aspire and Compose solve differently.
- Parked Azure code (`Squirrel.Api`, Cosmos adapter) loses its local runbook. D47 says Azure is capture-only and parked; a later restart needs the runbook back (git history keeps it).

**What it rules out later.** Nothing. A later switch to A or B can reuse the same container settings.

### Side by side

| | A. Aspire | B. Compose + `dotnet run` | C. Scripts, cross-platform |
|---|---|---|---|
| One command starts everything | Yes (`aspire run`) | No (compose, then hosts) | Only if the scripts also start the hosts (new) |
| Migrations before the hosts | Yes, a resource (new migration code or an exec resource) | Manual or one-shot service | In the setup script (today) |
| Logs of all processes in one place | Yes, dashboard | No | No |
| Traces and metrics | If hosts export OpenTelemetry (host change) | No | No |
| Connection strings injected | Yes, needs a key bridge | No (fixed in launch profiles) | No (fixed) |
| New projects in the repo | 2 or 3 | 0 | 0 |
| New tool for the developer | Aspire CLI or IDE support | none | pwsh 7 or bash |
| Upstream upgrade work | Every 1 to 3 months for a supported version | Image tags only | None |
| Works on Linux and macOS | Yes [assumption] | Yes | After a rewrite |
| Azure path (D47) | Optional resources, partly unverified | Emulators in compose, init by hand | Dropped or kept as is |
| Change to ports, contracts, adapters, migrations | None | None | None |

## 4. Respecting the repo rules

- Target-neutral business logic. In all three options the changes are in new top-level projects, scripts or files, and (for A) in the two hosts only. `Squirrel.Core`, `Squirrel.Pipeline` and `Squirrel.Adapters` need no change. [repo] CLAUDE.md "Architecture rules".
- Contract first. No capture or pipeline contract text changes in any option.
- Expand/contract migrations. Local tools only apply the migration set of the checked-out branch. They do not change how a release migrates. Rolling back a local database means a reset (delete the volume or container). That is the same today.
- D47. In A and B the Azure emulators are optional and capture-only. Nothing adds pipeline work to Cosmos or the Functions host.
- No secrets in files. The local Postgres password `squirrel` is already in launch profiles and the setup script (local only, bound to 127.0.0.1, `setup-local.ps1:31-33`). Aspire can generate a random password instead. [assumption]
- LF line endings apply to any new file.

## 5. Questions for the owner

1. **Which local-start model do you want?**
   - A: one command, one dashboard, connection strings injected. Cost: two or three projects, a new CLI, and Aspire upgrades every 1 to 3 months.
   - B: one `compose.yaml`. Cost: three terminals and a manual migration step. Nothing to upgrade.
   - C: the same scripts, ported. Cost: no gain except Linux and macOS support; no shared log view.
   - Mixed: B now, A later. Cost: the compose file would be partly redundant.
2. **If A: do you want OpenTelemetry in the two hosts?**
   - Yes: traces and metrics in the dashboard, plus a `ServiceDefaults` project and packages in `Squirrel.Api.Web` and `Squirrel.Worker`. They would ship in the release unless made conditional.
   - No: the dashboard shows console logs only (my reading; unverified). The hosts stay unchanged.
3. **If A: how do the migrations run in dev?**
   - A small migration project (documented pattern, new local-only code).
   - The existing `dotnet ef` or `efbundle` as an executable resource (no new migration code, wiring untested).
4. **Does the Azure path (Azurite, Cosmos, Functions) belong in the new local setup?**
   - Yes, optional: keeps the capture-only target testable locally. Cost: more resources to maintain, some unverified.
   - No, while Azure is parked (D47): smaller AppHost or compose file. The runbook stays in git history.
5. **Do you want the dev tunnel for phone tests inside the AppHost?**
   - Yes: replaces the manual `devtunnel host`. It must use anonymous access or PWA install fails. Needs the `devtunnel` CLI and a login.
   - No: keep the manual command.
6. **Do you want `Aspire.Hosting.Testing` for full-stack tests?**
   - Yes: a test starts the real stack (closed-box). Overlaps part of the Testcontainers setup and `WebHostTests`.
   - No: keep the current tests.
7. **How does this relate to the .NET 11 move (issue #3)?**
   - Decide first, then add the AppHost on the same target. The core Aspire package lists `net11.0`; the integration packages list `net10.0` only.
   - Or add the AppHost now on `net10.0` and re-check at the .NET 11 move.
8. **Should the old scripts stay?**
   - Delete them when the new path works. One way to start the stack.
   - Keep `setup-local.ps1` and friends for the Azure path only.

## 6. Not checked

- I did not run an AppHost. I did not start any container, so I cannot say that the hosts connect, that the worker finds `claude`, or that Azurite and the Cosmos emulator start through Aspire.
- I did not read the Aspire pages for the Cosmos DB integration, the Functions integration and "Docker Compose to AppHost".
- I did not check Aspire 17 packages for NuGet advisories.
- I did not check how Stryker and CI would treat an AppHost project.
- The throw-away AppHost used for the build check is not in the repo.
