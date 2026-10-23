# lossrunresearch — guide for the implementer

This repo holds requirements, research, decisions and code for a **workers' comp loss run ingestion POC on Azure** (.NET 10 backend, React front end) competing in a build-vs-buy bake-off against Nomad Data, Bevaya, SortSpoke and Convr.

Hard constraints for every task: Azure only; no labelled training data; minimize LLM calls by learning a carrier format once and replaying it deterministically (model = fallback); cell-level lineage and a tamper-evident audit log are required features, not nice-to-haves.

## Start here
1. `docs/requirements/poc-requirements.md` — the client's requirement document (two use cases, objectives, acceptance criteria, deliverables). Every task traces back to a scenario or deliverable in this file.
2. `docs/research/poc-strategy-report.md` — the synthesized strategy report. Read the first section (BLUF) and the section relevant to your task before touching code.

## Which document to read for which task

| If the task is about… | Read | Then, for depth |
|---|---|---|
| Solution overview for the organisation: architecture PDF (diagram, component roles, services table, service rationale), next steps in the sandbox, blind run on historical documents | `docs/solution-overview/README.md` | `docs/poc-plan/closeout/handover.md`; `docs/operations/blind-run.md` (`docs/operations/blind-run.md`) |
| Overall approach, priorities, what "winning" means | `docs/research/poc-strategy-report.md` | — |
| End-to-end architecture: demo topology vs production recommendation, which models/services are in use, what needs the client | `docs/architecture/architecture-overview.md` | — |
| Azure services, pricing, limits, SDKs, orchestration, security config | `docs/architecture/azure-extraction-stack.md` | report §"Content Understanding plus Durable Functions…" |
| Carrier format registry, fingerprinting, learn-once/replay routing, glossary, confidence gating, cost per path | `docs/architecture/carrier-format-memory.md`; spec contract `docs/evaluation/carrier-format.schema.json`, code `src/LossRun.Formats`, example specs `src/TestShared/formats/` | report §"Format memory compiles each carrier…" |
| Canonical schema, field aliases, WCIO/WCIRB code sets, validation rules, CA specifics, derived metric definitions, evaluation method, sample sizes, proposed thresholds | `docs/evaluation/README.md` (the data files: schema, glossary, code sets, rule catalog, comparator) then `docs/evaluation/evaluation-and-wc-domain.md` | report §"A sealed 300–500 document set…" |
| Running or scoring an evaluation, sealing a test set, aligning to a keyed archive | `docs/evaluation/scoring-protocol.md`; code `src/LossRun.Evaluation` (`lossrun eval …`) | `docs/evaluation/results/` |
| Running the blind evaluation on a real archive (import → seal → verify → run → align → adjudicate → truth → score) | `docs/operations/blind-run.md` (the whole procedure, copy-pasteable); proof on the fixture `docs/evaluation/results/2026-10-23-blind-run-proof/` | — |
| SQL schema, ledger/temporal tables, the command handler, audit proof, deploying changesets | `db/master.xml` + `db/changelog/`, `docs/decisions/0010-sql-system-of-record.md`; code `src/LossRun.Data`, `src/LossRun.DbDeploy` (`lossrun-db …`) | `docs/poc-plan/closeout/05-lineage-and-audit-spec.md` |
| Use Case 2: charts, what-if, lineage view, audit/override log, RBAC, quote-system integration, load testing, analytics catalog | `docs/analytics/underwriter-analytics.md` | report §"Client-side what-if and ledger-backed audit…" |
| Underwriter metrics, feature snapshots, what-if engine (C# + TypeScript twin), quote payload v2, pricing memo, insight accuracy | `docs/analytics/catalog.yaml` (source of truth), ADR 0011; code `src/LossRun.Analytics`, `src/web/packages/metrics`, `src/LossRun.Orchestration/QuoteAnalytics.cs` | `docs/analytics/hand-account-arithmetic.md` |
| UI workbench: screens, design system, tokens, mock mode, lineage thread, a11y tests, Static Web App hosting, demo script | `docs/ui/README.md`, `docs/ui/design-brief.md`; code `src/web/apps/workbench`, `src/web/packages/ui`; ADR 0012; `docs/poc-plan/demo-script.md` | — |
| Chat service: scoped Q&A, AI Search index, tools, workspaces, chat eval | `docs/api/README.md` §9 + ADR 0013; code `src/LossRun.Chat`, `src/LossRun.Functions/ChatFunctions.cs`, index `infra/search/lossrun-docs.index.json` | `docs/evaluation/results/2026-10-23-chat/` |
| Quote-system integration (outbox, Service Bus, Event Grid, mock quote system), reopen, direct overrides, load test | ADR 0014, `docs/api/README.md` §10, runbook §Integration / §Load test; code `src/LossRun.Integration`, `src/LossRun.QuoteSystemMock`, `src/LossRun.Orchestration/DocumentCommands.cs`; `infra/integration.tf`, `infra/loadtest/` | `docs/evaluation/results/2026-10-23-loadtest/` |
| Metering and attributing Azure cost per uploaded document, price table, reconciliation to the bill | `docs/architecture/cost-tracking.md`; reconciliation `docs/evaluation/results/2026-10-23-cost-reconciliation/` (`lossrun eval reconcile`); TCO `docs/poc-plan/tco.md` | report §TCO paragraph in "Format memory compiles each carrier…" |
| HTTP API, orchestration, upload manifest, review queue, simulator, deploy | `docs/api/README.md` + `docs/api/openapi.yaml`; code `src/LossRun.Orchestration`, `src/LossRun.Functions`; ADR 0008 | `docs/evaluation/results/2026-10-23-batch50/` |
| Operating the POC environment: format retire / pre-bake-off reset, learn cap, TPM quota, deploy check | `docs/operations/runbook.md` | `docs/poc-plan/closeout/07-runbooks.md` |
| Vendor capabilities, pricing, weaknesses, questions to ask them | `docs/vendors/vendor-landscape.md` | report §"Position each vendor…" |
| POC scope, 8-week timeline, demo script, TCO, compliance/governance pack, failure modes | `docs/poc-plan/bakeoff-strategy.md`; the final demo `docs/poc-plan/demo-script.md`; the close-out pack (9 governance artefacts, acceptance table, sealed-set protocol) `docs/poc-plan/closeout/` | report §"Seven failure modes…"; `docs/poc-plan/closeout/README.md` |

## Folder layout
```
docs/
  requirements/   client requirement doc (markdown transcription + original images)
  research/       synthesized strategy report (the single best summary)
  research/notes/ reserved for future raw research notes
  architecture/   Azure stack + carrier-format-memory design research
  evaluation/     evaluation playbook + WC domain (schema, codes, rules, metrics)
  analytics/      Use Case 2 design research
  vendors/        competitor profiles
  poc-plan/       bake-off strategy, timeline, demo, governance
  decisions/      ADRs — create docs/decisions/NNNN-title.md when you make a design decision
infra/            Terraform (azurerm, azapi where needed); remote state in Azure Storage; never commit state or tfvars with secrets
src/              code (to be created; .NET solution at src/, React app at src/web)
```

## Working rules for agents
- **Decisions get an ADR.** Any choice that deviates from the research (different Azure service, different model, different data store) gets a short `docs/decisions/NNNN-title.md` with context, decision, consequences.
- **Cite the research.** When a task brief or ADR relies on a number (price, limit, threshold), reference the doc and section it came from. Research notes carry inline source URLs; keep them.
- **Model names are configuration**, never literals in code. Default learn-path model: `gpt-5.2` (Data Zone Standard, US). Default delta/classification model: `gpt-5.4-mini`. Do not use the GPT-4.1 family (retires Apr 2027).
- **Deterministic replay must have zero model calls**, and validators run on every document including replay hits.
- **Every billable call is metered** (`CostMeter` → `UsageEvent`), cost is attributed per document and per path, and prices live in `config/azure-prices.json`, never in code. See `docs/architecture/cost-tracking.md`.
- **Every extracted value carries lineage** (document id, page + polygon or sheet + cell, format version, model/prompt version, confidence) and every mutation is an append-only audit event (user, role, time, old→new, rationale).
- **Keep the canonical schema and validation rule catalog (R-01..R-15) in `docs/evaluation/`** as the source of truth; code generates from or validates against it, never the other way round.
- **Every upload produces a manifest** (`UploadManifest`: each file/segment with its classification, status processed | kept-not-processed | unsupported, reason, page range, blob path). Non-loss-run documents are never discarded: they stay in Blob under the same upload, are listed back to the user, and are indexed for the chat service. The API and UI show the manifest.
- **Azure SQL: all tables in the `dbo` schema**; no custom schemas. Ledger/temporal/history tables included.
- **Database deployment is plain T-SQL scripts in Liquibase-compatible style** (`db/changelog/` — one file per changeset, `--liquibase formatted sql` header, `--changeset author:id` markers, `--rollback` lines), even though we run them with `sqlcmd`/a .NET migrator, not Liquibase. **Every script is rerunnable**: `IF NOT EXISTS` / `CREATE OR ALTER` / idempotent data seeds; ledger tables guarded (they cannot be altered, so changes are new tables). A master `db/deploy.sql` or runner applies them in order and records applied ids in `dbo.SchemaChangeLog`. No EF migrations as the deployment mechanism (EF models may be generated/validated from the scripts).
- **UI is a deliberate design pass, not a template.** Figma Make prototype (accessibility-first, WCAG 2.1 AA mandatory at State Fund) is the visual reference; the implementer builds from design tokens + component specs + mock JSON matching real contracts, on the existing React stack (TanStack Table/Query, Zustand, RHF+Zod, Radix/React Aria). See `docs/ui/design-brief.md` (tokens, components, screens, a11y acceptance), `docs/ui/mock/` (API-shaped sample data), `docs/ui/figma-export/` (reference only — do not port its code).
- **Infrastructure is Terraform only** (no Bicep, no portal clicks). Any manual change gets captured back into Terraform or recorded in an ADR.
- Do not commit client documents, real loss runs, or anything with PII. Synthetic/public samples only.
- Prefer `docs/research/notes/` for any new raw research; update the table above when you add a document agents should read.
