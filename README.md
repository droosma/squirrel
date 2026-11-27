# Squirrel

Capture links from your phone into a personal store for later processing.
See [DESIGN.md](DESIGN.md) and [docs/capture-contract.md](docs/capture-contract.md).

## Run locally

Needs Docker, the .NET SDK, Node.js, Azure Functions Core Tools and the Azure CLI (`az`, only to create the local queue).

```powershell
./scripts/setup-local.ps1   # Azurite + Cosmos DB emulator in Docker, queue, database, local.settings.json
./scripts/run-local.ps1     # Functions host (7071) + SWA CLI (4280) in the background
./scripts/stop-local.ps1    # stop all of it; add -Remove to also delete the containers and their data
```

Open http://localhost:4280. The API needs the role `owner`: open `/.auth/login/aad` and add `owner` to the roles in the SWA CLI login form.
Logs are in `scripts/logs/`. Cosmos Data Explorer: http://localhost:1234.

Tests: `dotnet test Squirrel.slnx` and `cd web && npm test`.

## Deploy to Azure

Infrastructure is in `infra/main.bicep` (resource group `rg-squirrel-prod`). The `deploy` workflow runs after `ci` passes on `main`, or by hand.

1. One time: `./infra/bootstrap.ps1` creates the resource group, the GitHub OIDC identity and the `production` environment variables.
2. After the first deploy: `./infra/invite-owner.ps1 -UserEmail <you>` prints a role invitation link for the role `owner`. Open it and sign in.
