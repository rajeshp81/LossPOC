# src — build and test

.NET 10 solution `LossRun.sln` (backend, CLI, tests) and the npm workspace `web/` (workbench, metrics twin, UI kit).

```bash
dotnet build src/LossRun.sln
dotnet test src/LossRun.sln                                   # everything except latency budgets and opt-in Azure tests
dotnet test src/LossRun.Analytics.Tests --filter Category=Performance   # latency budgets, alone
cd src/web && npm ci && npm test                              # metrics twin + workbench unit tests
```

## Test categories

| Category | How it runs | Why |
|---|---|---|
| (none) | `dotnet test`: the default | Unit, contract and end-to-end tests. The SQL end-to-end tests start SQL Server in Docker (`DockerFact`); without Docker they skip |
| `Performance` (`[Trait("Category", "Performance")]`) | Left out by default (`VSTestTestCaseFilter` = `Category!=Performance` in `Directory.Build.props`); run with `--filter Category=Performance`, on its own | A latency budget (ADR 0011; p50 ≤ 50 ms for a 1,000-claim account, about 25 ms on an idle machine). With other test assemblies running in parallel, CPU contention pushes it past the budget |
| `Azure` (`[Trait("Azure", "true")]`) | Skipped unless `LOSSRUN_AZURE_TESTS=1`; they then need `LOSSRUN_AOAI_ENDPOINT`, `LOSSRUN_CU_ENDPOINT`, `LOSSRUN_STORAGE_BLOB_ENDPOINT` (from `terraform output`) and an `az login` with access | Real calls; they cost a few cents |

Any `--filter` replaces the default one, so add `&Category!=Performance` to a filter of your own if you want the default exclusion kept.

CI: `.github/workflows/dotnet.yml` runs the default tests, then the `Performance` category alone. `.github/workflows/web.yml` runs the web workspace.

## Settings the tools need

No environment's resource names are built in. The CLI (`lossrun`), the simulator, `lossrun-db` and the web capture scripts read `LOSSRUN_*` variables. A missing variable fails with its name and the `terraform output` it comes from. See `docs/operations/runbook.md` §Deploy.
