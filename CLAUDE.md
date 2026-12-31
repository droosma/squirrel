# Squirrel: agent rules

Read `HANDOFF.md` (if present), then `DESIGN.md`, `PROGRESS.md`, `docs/capture-contract.md` (client API) and `docs/pipeline-contract.md` (queue, steps, artifacts) before you change code.

Before you change a prompt or add a kind of extract, read `docs/extraction.md`.

Before you change a contract text in `docs/`, read `docs/contract-cases.md` and answer each case.

The contracts (`docs/*-contract.md`) have one sentence per line: run `node tools/contract-lines.mjs`.

## Architecture rules

- Business logic (Core, pipeline handlers, contract, PWA) must not depend on a deployment target. Target differences live only in hosts, adapters selected by configuration, and infrastructure code (DESIGN.md D24–D28).
- Every store or queue adapter must pass the shared adapter test suite. Do not add behavior to one adapter that the suite does not define.
- Implement `docs/capture-contract.md` and `docs/pipeline-contract.md` exactly. Change the contract first, then the code.
- A contract with states that more than one process or person changes has a model in `formal/`, with planted faults. Change the model together with the contract.
- Azure is a capture-only target (DESIGN.md D47): no pipeline, content store or step store work for Cosmos or the Functions host.
- Identity enters shared code only as `(provider, userId)` from the host. Only the Functions host may read `x-ms-client-principal`. Authorize on immutable ids, never on email or user name.

## Database migrations (expand/contract)

- Use EF Core migrations for the PostgreSQL adapter. CI builds the migration bundle; the update script runs it.
- Never make a destructive schema change in one release. Dropping or renaming a column or table takes two releases:
  1. Release N: add the new shape, write to both shapes (or stop using the old one), keep the old shape.
  2. Release N+1 or later: remove the old shape.
- Additive changes must also be safe for the previous release: a new column is nullable or has a default; a new table or index must not break old queries.
- Every release must keep working on the schema of the next release, so an update can roll back by restarting the previous version.
- A migration must not lose data. If a change needs a data copy, do it in the expand release.

## Repo rules

- No secrets in files. Config values come from environment variables or local, git-ignored settings files.
- LF line endings.
- .NET: a test runs each line that a change adds or edits under `src/`, and takes each branch of it; CI stops the change otherwise (`tools/coverage-check.mjs`, D1146). Where no test can, write `// no-test: <reason>` on the line or on the line directly above it; for a block, `// no-test-begin: <reason>` and `// no-test-end`.
- .NET: mutation testing (Stryker) runs by hand (workflow `mutation`), not in the PR flow.
- A change that adds an error path, or a connection between two parts, has a test that fails when that path or connection is removed.
