# Operations runbook — POC environment

Environment:
- Function App `<function-app>`
- Azure SQL as the system of record (ADR 0010)
- Blob storage for formats and extractions
- Azure AI resource `<ai-resource>`

Credentials:
- Demo users live in Key Vault `<key-vault>`, secret `devauth-users`.
- Read them into the shell only. Never print them or commit them.

**The blind run** (the organisation's archive, any operator): `docs/operations/blind-run.md` is the whole procedure, in order. It covers the import, seal, verify, run, align, adjudicate, truth and score steps, and the vendor variant.

## Format registry

**Retire one format version.** `POST /api/v1/formats/{formatId}/versions/{version}/retire` with body `{ "reason": "…" }`.
- Allowed for Admin and UWManager.
- Audited (`format.retire`).
- The spec stays for lineage; it is only hidden from matching.

**Pre-bake-off reset.** Run it **one day before the blind-set run**, not earlier. It retires every learned version, so the bake-off starts from the hand specs and an empty learned set.

1. Dry run first. It lists what would be retired and changes nothing:
   ```bash
   lossrun formats reset --learned --reason "pre-bake-off reset <date>" --dry-run
   ```
2. Then the real reset:
   ```bash
   lossrun formats reset --learned --reason "pre-bake-off reset <date>"
   ```
- It calls `POST /api/v1/formats/reset` as an Admin. Set `LOSSRUN_API_USER` / `LOSSRUN_API_PASSWORD` from Key Vault, or `LOSSRUN_API_TOKEN`.
- It writes one `formats.reset` audit event naming every retired ref, plus each version's lifecycle record.
- Hand specs are kept.
- The registry-reset work ran the dry run only. It would retire `fictional-casualty-group-pdf@1` and keep 9 versions.
- **Owner:** the POC operator. They run it the day before the blind-set run, not earlier, as the Admin dev-auth user (Key Vault `devauth-users`), or with their Entra account once the app registration is on.
- Record the `formats.reset` audit event id in the bake-off log. Find it with `SELECT TOP 1 Id, AtUtc, Rationale, LedgerTransactionId FROM dbo.vAuditTrail WHERE Action = 'formats.reset' ORDER BY AtUtc DESC`.
- **Audit event id format (`docs/poc-plan/closeout/README.md`).** Record two values:
  - the event id: a `bigint` from `dbo.AuditEventSeq`, for example `8401`;
  - the ledger transaction that committed it: `LedgerTransactionId`, for example `62757`.

  Write it as `audit 8401 / ledger tx 62757`. `GET /quotes/{id}/audit` returns both, as `id` and `ledgerTransactionId`, and `lossrun-db audit-proof` verifies the ledger they sit in.
- **The close-out work dry run (2026-10-23 15:40 UTC, Admin).**
  - It would retire 10 learned versions and keep 9.
  - The 10 are `fictional-casualty-group-pdf@1` and 9 `notional-workers-comp-exchange-xlsx[-2…-9]@1`. The 9 are the duplicate learns of one workbook format from the integration work load test, from before the learn lock was held until commit.
  - A dry run writes no audit event. The real reset stays scheduled for the day before the blind set.

**Hand-spec versions share the live version space.** A hand-spec fix must take the next version that is free in the *live* registry, not just locally. In the live registry, learned `synthetic-mutual-pdf` v2–v4 (06/07 leftovers, retired in the registry-reset work) shadowed hand v2/v3, so the hand fix ships as **v5**.

## Model capacity

The learn concurrency cap is the `LearnGate` Durable entity, set from the Terraform variable `learn_max_concurrent` (app setting `Learn__MaxConcurrent`). Queued documents show `learn-queued` and wait on a 10 s durable timer. Set it by stage:

1. **POC and demo: cap 1 at 100K TPM.** `gpt-5.4-mini` DataZoneStandard, East US 2, keeps its 100K TPM quota.
   - Learns are rare and run one at a time; a learn takes about 25 s.
   - Replay uses no tokens.
   - **Live since the analytics work.** Terraform `learn_max_concurrent = 1` (default); app setting `Learn__MaxConcurrent = 1`.
2. **Production onboarding of many carriers: request 300K TPM first, then cap 3.**
   - **Evidence:** the registry-reset work burst test (`docs/evaluation/results/2026-10-22-corpus-v2/studies/learn-cap-burst.md`) made 8 simultaneous new-carrier learns at cap 3 / 100K TPM.
     - It produced 44 HTTP 429s against 26 successes.
     - The retry absorbed all of them, but each learn took 57–135 s instead of about 25 s.
   - Raise the cap only after the quota increase is granted.

## Deploy
- `infra/scripts/deploy-functions.ps1` zip-deploys the Function App. It and `deploy-web.ps1` take the resource names from the Terraform outputs (`infra/scripts/tf-output.ps1`, the export work), so run `terraform init` in `infra/` first; a parameter overrides an output.
- The CLI tools and the opt-in Azure tests name no environment either: set `LOSSRUN_AOAI_ENDPOINT`, `LOSSRUN_CU_ENDPOINT`, `LOSSRUN_API_BASE`, `LOSSRUN_BLOB_ENDPOINT` (and the others a command asks for) from `terraform output`. A missing one fails with its name and the output it comes from.
- After a deploy, run the simulator to check it:
  ```bash
  dotnet run --project src/LossRun.Simulator -- --concurrency 6
  ```
  Use an Underwriter account. Expect 5 uploads completed and bad-total awaiting review.
- The first run after a deploy is cold: about 15 s per upload, against 3–4 s warm.

### Integration (ADR 0014)
- **Outbox health.** `GET /integration/outbox` lists the latest rows. A row with no `publishedAt` after a minute means Service Bus or Event Grid is unreachable: `lastError` says why, and the 30 s `OutboxSweep` keeps retrying.
- **Dead letters.** Check that both are empty after a run:
  - Service Bus DLQ:

    ```bash
    az servicebus queue show -g <resource-group> --namespace-name <service-bus> -n quote-commands --query countDetails
    ```

  - Event Grid dead letters: the Blob container `eventgrid-deadletter`.
- **Mock quote system.** `<quote-mock-app>`, function key in Key Vault `quote-system-key`.
  - Read a quote with `GET https://<quote-mock-app>.azurewebsites.net/api/quotes/{quoteId}` and header `x-functions-key`.
  - Deploy it with `infra/scripts/deploy-functions.ps1 -App (terraform -chdir=infra output -raw quote_mock_app_name) -Project src/LossRun.QuoteSystemMock/LossRun.QuoteSystemMock.csproj`.
  - On a fresh environment, apply with `-var quote_mock_subscription=false`, deploy the mock, then apply again: the Event Grid subscription needs the mock's webhook handshake.
- **Before deploying orchestration code**, terminate in-flight uploads: they replay through the new code and fail. Use `lossrun admin terminate --upload <id>`. It terminates the upload's own orchestration only; document sub-orchestrations it started run to completion.
- **Deploy script.** It takes a lock per app and builds in its own temp folder; a second concurrent deploy fails at once. It disables MSBuild node reuse, because an idle node from another build held the DLLs locked (the cause of the earlier "flaky" deploys).

### Load test (ADR 0014)
- **Files:** `infra/loadtest/`:
  - `underwriters.jmx`;
  - `config.yaml` (criteria) with `user.properties` (25 users, 10 min, quote `Q-LOAD-1000`, its document ids);
  - `smoke.yaml` with `smoke.properties` (2 users, 90 s).
- **Render** the files for the environment first: `powershell -File infra/loadtest/render.ps1` fills the Key Vault URI and Function App host from the Terraform outputs into `infra/loadtest/out/` (`infra/loadtest/README.md`).
- **Create or update** the tests:

  ```bash
  az load test update --load-test-resource <load-testing> -g <resource-group> --test-id lossrun-12b-underwriters --load-test-config-file infra/loadtest/out/config.yaml
  ```

- **Run.** Start `az load test-run create … --test-id lossrun-12b-underwriters`. At the same time, run the browser sessions with `npx playwright test e2e/underload.spec.ts`; that needs `LIVE_BASE_URL`, `LOSSRUN_API_USER` / `LOSSRUN_API_PASSWORD` and `UNDERLOAD_DOCS`.
- **Results.**
  - Download with `az load test-run download-files … --result`, then run `python infra/loadtest/summarize.py <csv>`.
  - For server-side numbers, use `infra/loadtest/out/server-metrics.kql`.
- **Cost.** $0.15 per virtual-user hour. 25 users × 11 min ≈ 4.6 VUH ≈ $0.69, plus the minimum of 10 VUs per engine.

### Demo host (`docs/poc-plan/closeout/README.md`)
- **Quote names and retirement.** `PATCH /api/v1/quotes/{quoteId}` with `{ "rationale", "displayName"?, "retired"? }`. UWManager or Admin only.
  - The quote id never changes, because ledger rows name it. The display name shows in the quote selector and the Analytics title.
  - A retired quote leaves `GET /quotes` but stays readable by id. Use `?includeRetired=true` to list it.
  - Each change writes `quote.rename`, `quote.retire` or `quote.restore` to the ledger.
  - Send non-ASCII names from a script, not from Git Bash `curl -d`: Git Bash mangled `·` even as `\u00b7`.
- **Applied 2026-10-23.**
  - `Q-LOAD-1000` is displayed as "Q-DEMO-1000 · Large Account (synthetic)".
  - `Q-LOAD-BG`, `Q-12B-SMOKE` and `Q-LOAD-1K` are retired. The load test still targets `Q-LOAD-1000` by id.
- **Demo days: `demo_mode`.** Turn it on with `terraform apply -var-file=environments/poc.tfvars -var demo_mode=true` and back off after the demo.
  - It adds one always-ready instance each for `http` and `durable`. That removes the ~15 s cold start, at about $0.058 per hour per instance.
  - The close-out work checked it with a plan: the only change on the Function App is those two `always_ready` blocks, plus the usual in-place `ledger_digest_uploads` refresh.
  - Off today: `alwaysReady` is null on the site.
- **Inline Content Understanding** is on for documents up to 5 pages (`ContentUnderstanding__InlineMaxPages = 5`, Terraform `cu_inline_max_pages`).
- **Offline fallback.** If the live host or the network fails during a demo, switch to the offline demo (captured data, no sign-in). In order of preference:
  1. **The demo app:** `https://<demo-custom-domain>` (live since 2026-10-23). It is its own Static Web App, `<demo-static-web-app>` (Terraform `azurerm_static_web_app.demo`), default host `https://<demo-default-host>`. Its CSP is `connect-src 'self'`. `deploy-web.ps1` deploys it with every mock build (`-SkipDemo` skips it).
  2. **The demo pack on the laptop, no network:**
     - `lossrun demo pack --out <dir>`, then `node serve.mjs` in that folder and open http://localhost:4173.
     - The pack command fails if any Azure resource name is in the pack.
     - `e2e/pack.spec.ts` (with `PACK_BASE_URL`) walks every screen with every non-local request aborted.
  3. **The mock preview environment:** `https://<static-web-app-host>`.
- **Custom domain, one-time. Done 2026-10-23:** the CNAME was added, `demo_custom_domain` set, applied, and the managed certificate issued (GeoTrust, renews automatically). `e2e/pack.spec.ts` against the domain: chip shown, 0 outside requests.
  1. In Cloudflare (`<your-domain>`), add `CNAME lossrun-demo → <demo-default-host>` with **DNS only** (grey cloud). A proxied record hides the CNAME from Azure's validation and breaks the managed certificate.
  2. Set `demo_custom_domain = "<demo-custom-domain>"` in `environments/poc.tfvars`.
  3. Run `terraform apply`. It creates `azurerm_static_web_app_custom_domain.demo` (cname-delegation validation; the managed certificate is issued automatically, usually within minutes).
  4. `<your-domain>` is not needed: the demo app calls no API.
- **Attribution chip.** `VITE_ENV_LABEL` sets the top-bar chip at build time. The default is "Independent POC · synthetic data". There is no client branding in the app, and the bundle carries only the rule names, not the rule catalog's citations.

### SQL region move (ADR 0014)
The database is in Central US and the Function App in East US 2. Every SQL round trip crosses regions (~41–54 ms), which was most of the integration work override latency. Move it when the East US 2 SQL provisioning restriction (ADR 0003) is lifted for the subscription.

1. **Open the ticket on the org subscription, not the POC one** (`docs/poc-plan/closeout/README.md`; the request moves with the org subscription). Azure support → *Service and subscription limits (quotas)* → *SQL Database* → *Region access*. Paste:

   > Please enable Azure SQL Database provisioning in **East US 2** for this subscription. We need one logical server with one General Purpose serverless database (Gen5, up to 2 vCores; later up to 8) in East US 2, co-located with our Azure Functions app, to remove ~40 ms of cross-region latency per database round trip. Today, `az sql server create -l eastus2` fails with a region-restriction error, so the database runs in Central US. No other SQL regions are needed.

   Wait until a test `az sql server create -l eastus2` in a scratch resource group succeeds.
2. **Copy, once.** Create the database copy in East US 2:
   - Set `sql_location = "eastus2"` in `environments/poc.tfvars`. That creates `<sql-server>-<suffix>` there.
   - Then copy the data: `az sql db copy --dest-server <new server> …`, or a bacpac export/import.
   - A copy keeps the ledger tables and their digests. Take a fresh digest right after (`lossrun-db audit-proof`) and record both digest locations in the bake-off log.
3. **Point the app at it.** Terraform updates `Sql__ConnectionString` (it is built from the server resource). Then:
   - Run `lossrun-db deploy` against the new server, with `--param appPrincipalName=<function-app>-<suffix>`. It grants EXECUTE on `dbo.ApplyDecision`, and every changeset is rerunnable.
   - Run `lossrun-db audit-proof`.
4. **Re-measure.** Re-run the load test (Load test, above) and compare the override and features p95 with `docs/evaluation/results/2026-10-23-loadtest/` and the close-out work's run.
5. **Retire the old server** only after the bake-off. Keep it read-only until then as the audit copy.

### Chat (ADR 0013)
- **Index.** `lossrun chat init-index` creates or updates `lossrun-docs` from `infra/search/lossrun-docs.index.json`. Run it after any index-definition change. A field type change needs a new index name (`search_index`).
- **Backfill.** `lossrun chat reindex --from-api` (or `--uploads up-…,up-…`) queues uploads on `chat-index`. The `ChatIndex` queue trigger indexes them, idempotently by chunk id. After five failed tries a message goes to `chat-index-poison`; check that queue after a backfill:

  ```bash
  az storage message peek --account-name <storage-account> -q chat-index-poison --auth-mode login --num-messages 32
  ```

- **Queue binding.** The trigger's queue name is `%Chat:IndexQueue%`. The host resolves configuration keys, so writing it as `%Chat__IndexQueue%` disables the function at start ("does not resolve to a value").
- **Workspaces.** The hourly `ChatWorkspaceSweep` expires workspaces past their TTL and drops their chunks.
- **Smoke test.** `lossrun chat ask --scope quote --quote Q-DEMO-11 --question "What is the largest open claim?"` prints the answer, citations, tools, first-token time and cost.
- **Model.** Chat uses `Models__Chat` (today the delta deployment `gpt-5.4-mini`; ADR 0013 explains why there is no dedicated chat deployment yet).

### Workbench (ADR 0012)
- `infra/scripts/deploy-web.ps1` builds and deploys two environments:
  - **production:** live API, `https://<static-web-app-host>`;
  - **preview `mock`:** offline demo, `https://<static-web-app-host>`.
- **Before deploying:**
  - Stop any local `vite` dev server; it holds the native bundler module open on Windows.
  - Pass `-CleanInstall` for a CI-style `npm ci`.
- **After deploying:** sign in as `underwriter` and open a document. Or run `e2e/live.spec.ts` (docs/ui/README.md).
- **API CORS** allows only the Static Web App origins and `http://localhost:5173` (`infra/web.tf`).
  - A new browser origin goes in `web_preview_origins` / `web_extra_origins`.
- **Any Function App site update** (CORS included) rewrites `AzureWebJobsStorage`. The `blank_webjobs_storage` step now re-runs on CORS changes too.
  - After any manual portal or CLI change to the site, check that it is empty:

    ```bash
    az functionapp config appsettings list -g <resource-group> -n <function-app> --query "[?name=='AzureWebJobsStorage'].length(value)"
    ```

  - It should print `0`.

