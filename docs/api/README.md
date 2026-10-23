# LossRun POC API (v1) — first cut

The contract is [`openapi.yaml`](openapi.yaml) (OpenAPI 3.1). The DTOs are in `src/LossRun.Api.Contracts`, and `ApiContractTests` fails if the two drift apart.

- **Host:** the Durable Functions app `<function-app>` (ADR 0008).
- **Base URL:** `https://<function-app>.azurewebsites.net/api/v1`.

## Auth

Every route needs credentials. `/webhooks/test` is the one exception: the HMAC signature authenticates it instead.

- **Production shape: Entra ID bearer tokens.** The app roles `Applicant`, `Underwriter`, `UWManager` and `Admin` live on the API app registration. Set `Auth__Mode=entra`, `Auth__TenantId` and `Auth__Audience`.
- **Demo host (deployed today): `LOSSRUN_DEV_AUTH=basic`, i.e. HTTP Basic.**
  - There is one user per role: `applicant`, `underwriter`, `uwmanager`, `admin`.
  - Terraform generates the passwords. They are stored only in Key Vault, secret `devauth-users`, in the form `name:password:Role;…`.
  - To read them (needs Key Vault access):

```bash
az keyvault secret show --vault-name <key-vault> --name devauth-users --query value -o tsv
```

What each role can see:
- **Applicants** see only their own uploads and documents.
- **Underwriter, UWManager and Admin** see all uploads and documents, and can decide reviews.

## Walkthrough (curl)

Set the variables first. Don't commit credentials.

```bash
API=https://<function-app>.azurewebsites.net/api/v1
AUTH="underwriter:<password>"
```

### 1. Upload

Multipart form, one or more `file` fields. The optional `Idempotency-Key` header makes retries safe.

```bash
curl -s -u "$AUTH" -H "Idempotency-Key: demo-001" -F "file=@src/TestShared/fixtures/lossrun-native.pdf" -F quoteId=Q-1001 -F "carrierHint=Synthetic Mutual Insurance Co." "$API/uploads"
```

The response is `202` with `{ "uploadId": "up-…", "statusUrl": "/api/v1/uploads/up-…", "eventsUrl": "/api/v1/uploads/up-…/events", "existing": false }`.

### 2. Follow progress

Server-Sent Events: `event: progress` carries an `UploadStatusView`, and `event: end` closes the stream.

```bash
curl -N -s -u "$AUTH" "$API/uploads/<uploadId>/events"
```

Polling fallback:

```bash
curl -s -u "$AUTH" "$API/uploads/<uploadId>/status"
```

### 3. Manifest

Every file and segment, with its status (processed / kept-not-processed / unsupported / awaiting-review), routing badge and cost line.

```bash
curl -s -u "$AUTH" "$API/uploads/<uploadId>"
```

### 4. Extracted document

The canonical loss run, with lineage per field (page + polygon, or sheet + cell; formatId@version; extractor; confidence), the rule outcomes, the routing decision and the cost.

```bash
curl -s -u "$AUTH" "$API/documents/<documentId>"
```

Page image and the layout slice for click-to-highlight:

```bash
curl -s -u "$AUTH" -o page1.png "$API/documents/<documentId>/source/pages/1"
```

```bash
curl -s -u "$AUTH" "$API/documents/<documentId>/source/pages/1/layout"
```

Payload for the pricing engine (see [quote-payload.md](quote-payload.md)):

```bash
curl -s -u "$AUTH" "$API/documents/<documentId>/quote-payload"
```

### 5. Review queue

There are two kinds of review item:
- **`document-review`** — a hard-rule failure, a carrier mismatch, or a learn that could not verify. Processing waits for the decision.
- **`confirm-format`** — the first documents of a newly learned (shadow) format. They are already processed; the reviewer confirms the format.

List the pending items:

```bash
curl -s -u "$AUTH" "$API/reviews?state=pending"
```

To fix a misread subtotal, send an override with a rationale. The document is re-validated and the change is audited:

```bash
curl -s -u "$AUTH" -H "Content-Type: application/json" -d '{"action":"override","overrides":[{"fieldPath":"policyPeriods[0].subtotals.medical.paid","newValue":9200,"rationale":"printed subtotal disagrees with its claim rows"}],"rationale":"subtotal misprint"}' "$API/reviews/<documentId>/decision"
```

To confirm a new format, accept it (or set `promoteToFormat: true` on any decision):

```bash
curl -s -u "$AUTH" -H "Content-Type: application/json" -d '{"action":"accept","rationale":"format looks right"}' "$API/reviews/<documentId>/decision"
```

### 6. Format registry

All formats, with live status (shadow / active):

```bash
curl -s -u "$AUTH" "$API/formats"
```

One format, with its spec:

```bash
curl -s -u "$AUTH" "$API/formats/fictional-casualty-group-pdf?version=1"
```

### 7. Quote analytics (Use Case 2, the analytics work)

These endpoints are for Underwriter, UWManager and Admin; an Applicant gets `403`. Definitions are in `docs/analytics/catalog.yaml`; design notes are in ADR 0011.

| Endpoint | Returns |
|---|---|
| `GET /quotes/{quoteId}/features?view=adjusted\|reported` | Cached baseline feature snapshot: every catalog metric with breakdowns, contributing claims and the overrides behind it. |
| `POST /quotes/{quoteId}/features/what-if` | Body `{ "scenario": { "reserveFactorBps": 1000, "capPerClaim": 250000, "excludeCatastrophicAbove": 500000, "includeCT": false, "includeNonCA": false, "trendFactorBpsByYear": {"2023": 10500}, "excludeClaimIds": [] }, "context": { "payrollByYear": {"2023": 1200000} } }`. Returns baseline, scenario and per-metric delta. |
| `GET /quotes/{quoteId}/claims?view=…` | The per-account claims payload (amounts in cents, ≤ 5,000 claims) the client twin `src/web/packages/metrics` recomputes from, with baseline flags. |
| `GET /quotes/{quoteId}/quote-payload` | Quote payload v2 (quote-payload.md): both feature views, periods, claims with flags, lineage. |
| `GET /catalog` | The catalog as JSON. |

Latency on the deployed host, sample quote (ADR 0011):
- cached features: server p50 42 ms / p95 84 ms; client round trip p50 159 ms / p95 280 ms;
- the first request per instance after a deploy: 2–3.5 s.

To build the pricing memo:

```bash
lossrun report --quote <id> --out memo.docx
```

It writes `memo.docx` and `memo.json`.

### 8. Workbench endpoints (ADR 0012)

These are what the UI needs beyond the API work through the analytics work. All are underwriting roles only, except `/me`.

| Endpoint | Returns |
|---|---|
| `GET /me` | The caller: `userId`, `role`, `canReview`. The UI's role-aware navigation reads this. |
| `GET /quotes[?includeRetired=true]` | Quotes with loss-run documents: documents, claims, insured, valuation, pending reviews, `displayName`, `retiredAt`. Feeds the quote selector. Retired quotes are left out unless asked for (`docs/poc-plan/closeout/README.md`). |
| `PATCH /quotes/{quoteId}` | UWManager and Admin. `{ rationale, displayName?, retired? }` sets the display name (an empty string clears it) and retires or restores the quote. The id never changes and nothing is deleted. Audited as `quote.rename`, `quote.retire` and `quote.restore` (ADR 0015; `docs/poc-plan/closeout/README.md`). |
| `GET` and `PUT /quotes/{quoteId}/context` | Submission context (ADR 0011): `payrollByPeriod[]` and `fteByPeriod[]` as `{ effectiveDate, amount, policyNumber? }`, plus `lastDayWorked`. Notes below. |
| `GET /documents/{documentId}/audit`, `GET /quotes/{quoteId}/audit` | The audit trail, newest first. Notes below. |
| `GET /costs` | POC-to-date metered cost: by path (replay / learn / delta / review), learn-once vs replay per carrier, and per-document cost lines. `reconciliation` gives metered vs billed from the latest `lossrun eval reconcile --publish`: the ratio, the export date, the platform bill and a scope note (`docs/poc-plan/closeout/README.md`). |
| `GET /quotes/{quoteId}/memo?format=docx\|json` | The pricing memo (Word, or its JSON twin). Audited. PDF comes from the export pipeline: [memo-pdf.md](../analytics/memo-pdf.md). |
| `POST /quotes/{quoteId}/flags` | Pushes per-claim flags to the quote. Recorded and audited (`quote.flags.pushed`); Service Bus delivery is the integration work. |
| `GET` and `POST /quotes/{quoteId}/follow-ups` | Assigns or lists follow-up actions, as `{ assignee, action, note?, claimIds?, due? }`. Audited as `quote.followup`. |

**Quote ids are immutable.** A quote is renamed by its display name only. Ledger rows keep the original id on purpose: the audit trail must show that, say, `Q-LOAD-1000` and "Q-DEMO-1000 · Large Account (synthetic)" are the same quote (`docs/poc-plan/closeout/README.md`).

Quote context:
- An upload can carry the same fields as multipart `payrollByPeriod`, `fteByPeriod` and `lastDayWorked`. They merge into the quote context.
- Feature snapshots key on the context.
- Metrics without an input print `notMeasurable` with the reason (catalog 1.1.0).

Audit trail:
- On SQL, each row shows the ledger transaction that committed it (`dbo.vAuditTrail`). The API's database user has `VIEW LEDGER CONTENT` (changeset 0013).
- Quote-level events carry `fieldPath = quotes/{quoteId}`.
- The engine's committing principal is shown as "app managed identity"; tenant ids are not returned.

Source layouts: `GET /documents/{id}/source/pages/{n}/layout` serves PDFs and spreadsheets alike. For a workbook, page n is sheet n: its cells carry `a1`, and `sheets` lists the workbook's sheets. The UI renders that grid. Page images (`/source/pages/{n}`) exist for PDFs only (409 otherwise).

CORS: the Function App allows only the Static Web App origins and `http://localhost:5173` (ADR 0012, `infra/web.tf`).

### 9. Chat (ADR 0013)

| Endpoint | Returns |
|---|---|
| `POST /chat/turns` | One answer: `{ scope: org\|quote\|workspace, question, quoteId?, workspaceId?, conversationId? }` returns a `ChatTurnResult`. With `Accept: text/event-stream` it streams events instead: `tool` (each tool call as it finishes), `delta` (`{ text }`), then `final` (the turn) or `error`. |
| `GET /chat/conversations/{id}` | The caller's own conversation, oldest turn first. Another user's conversation is 404. |
| `POST /workspaces`, `GET`/`DELETE /workspaces/{id}` | An ad-hoc workspace, private to its creator, expiring after 72 h (`Chat__WorkspaceTtlHours`). Upload into it with multipart `workspaceId` (not together with `quoteId`). Delete removes its chunks from the index; the files stay in Blob (ADR 0005). |

```bash
curl -N -u "$LOSSRUN_API_USER:$LOSSRUN_API_PASSWORD" -H "Accept: text/event-stream" -H "Content-Type: application/json" \
  -d '{"scope":"quote","quoteId":"Q-DEMO-11","question":"What is the largest open claim?"}' "$BASE/chat/turns"
```

How a turn works:
- **Scope.** The scope comes from the request and the caller, never from the model. Applicants may use only their own workspace (403 otherwise); underwriting roles may use all three. Every tool pushes the scope down as a filter and post-filters what comes back.
- **Tools.** The model has three:
  - `search_documents`: AI Search `lossrun-docs`, hybrid plus semantic ranking. Kept (not processed) documents are included.
  - `query_claims`: the scope's claims, as adjusted or as reported, with filters.
  - `compute_metric`: catalog metrics, with optional filters and a what-if scenario.
- **Citations.** Inline refs `S#` (page), `C#` (claim) and `M#` (metric) must be ones this turn's tools returned. Any other ref is dropped and listed in `invalidCitations`.
- **Record.** Each turn is written to `dbo.ChatTurn` (an append-only ledger) with a `chat.turn` audit event and usage events. `usage.costUsd` is the turn's metered cost.
- **Pages.** A page citation of a kept segment resolves through `GET /documents/{id}/source/pages/{n}` like any document.

CLI: `lossrun chat init-index | reindex (--uploads <ids> | --from-api) | ask --scope … --question …`. Evaluation: `lossrun eval chat` (docs/evaluation/results/2026-10-23-chat).

### 10. Quote-system integration, reopen, direct overrides (ADR 0014)

| Endpoint | Returns |
|---|---|
| `POST /quotes/{quoteId}/flags`, `/follow-ups`, `/annotations` | Recorded with their audit row and an outbox row in one transaction, then delivered to the quote system: Service Bus queue `quote-commands` → dispatcher → quote system, with `Idempotency-Key` = outbox id. The flags result's `delivery` names the outbox id. |
| `GET /quotes/{quoteId}/memo` | Also pushes the memo's link to the quote record (`quote.memo-link`). |
| `GET /quotes/{quoteId}/integration`, `GET /integration/outbox` | What was sent (commands and events), when it was published, and what the quote system answered (`delivered`, `replayed` or `rejected`). |
| `POST /reviews/{documentId}/reopen` | Sends a processed document back to review with `{ reason }` (audited as `review.reopened`). Its decision applies at once. |
| `POST /documents/{documentId}/overrides` | `{ overrides: [{ fieldPath, newValue, rationale }], rationale }` on a processed document, outside a review. 409 while a document review is open. Since the close-out work it is applied by `dbo.ApplyDecision` in one round trip (ADR 0015). |

Upload completion also sends the analysis summary to the quote record (`quote.payload`). That is a claim check: the summary plus the quote-payload URL.

Events go to Event Grid as CloudEvents 1.0, types `lossrun.upload.completed`, `lossrun.review.decided` and `lossrun.format.learned`. The CloudEvent id is the outbox id, and the 07 HMAC webhook is unchanged.

`GET /quotes/{quoteId}/features` answers with `X-Feature-Snapshot: hit|miss`.

## Webhook

When an upload completes, the app POSTs an `upload.completed` `WebhookEnvelope` to `Webhook__Url`.
- **Signature header:** `X-LossRun-Signature: sha256=<hex HMAC-SHA256 of the raw body>`.
- **Secret:** Key Vault `webhook-secret`.
- **Today:** the URL points at the app's own `/webhooks/test` sink, which verifies the signature and stores the payload under `extractions/webhooks/received/`.
- **Later:** the workbench work moves this to Service Bus / Event Grid with an outbox.

## Submission-engine simulator

`src/LossRun.Simulator` posts N concurrent uploads of the fixture mix. It prints time-to-first-claim and time-to-complete (p50/p95) and the metered cost.

Run it from `src/` after setting `LOSSRUN_API_USER` and `LOSSRUN_API_PASSWORD`:

```bash
dotnet run --project LossRun.Simulator -- --concurrency 5 --sse
```

## Limits

- Messages between orchestration steps carry ids and blob paths only, because the Durable Task Scheduler caps payloads at 1 MB.
- An upload request may be up to 100 MB, the Functions host's limit. Above that it gets 413 `upload-too-large`; split the batch. Other routes keep the worker's default body cap (`docs/poc-plan/closeout/README.md`).
- HTTP requests are capped at 230 s by the front end. The event stream closes after about 200 s; clients then reconnect or poll.
