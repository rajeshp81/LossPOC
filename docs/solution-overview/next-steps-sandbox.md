# Next steps in the organisation's Azure sandbox

The POC was built and measured on synthetic data in an independent subscription. This page describes how it moves into the organisation's environment and how accuracy is measured on the organisation's own historical documents. Nothing here is new design: it is the same Terraform, code and scripts, pointed at a different tenant.

## 1. Stand up the environment

- **Subscription and quota.** A sandbox subscription with a resource group and a storage account for Terraform state. Quota requests that gated the POC and should be filed first: Azure OpenAI Data Zone capacity for `gpt-5.2` (learn model), `gpt-5.4-mini` (delta, classification, chat) and `text-embedding-3-large`; Content Understanding; Azure SQL in the application region; AI Search.
- **Terraform.** Copy `infra/environments/sandbox.tfvars.example` to `sandbox.tfvars`, fill the owner tag and SQL admin, review the plan with the cloud architect, apply. Model deployments wait on quota; `deploy_gpt52 = false` keeps the apply green until it lands and learning falls back to `gpt-5.4-mini`.
- **Identity.** Entra app registration with the four app roles (Applicant, Underwriter, UW Manager, Admin) mapped to groups; HTTP Basic sign-in off.
- **Schema.** `lossrun-db deploy` applies the rerunnable Liquibase-style changesets; `lossrun-db audit-proof` must pass all four checks before anything else runs.
- **Smoke test.** Generate the synthetic corpus (`lossrun eval generate --seed 8`), run it through the deployed API, score it. The numbers must match the POC's within their confidence intervals; that proves the environment, not the product.
- **Pipeline.** Build, tests (.NET, web, end-to-end) and `terraform plan` on every pull request.

## 2. Real documents: the tuning set

- **Truth export.** The data team exports one CSV from the claims system with `carrier, policy_number, claim_number, date_of_injury, valuation_date, indemnity_paid, indemnity_reserve, medical_paid, medical_reserve, expense_paid, total_incurred`. This is the ground truth; no labelling is needed.
- **Document pool.** 1,000–2,000 loss runs from the archive across all carriers and input types (native PDF, scan, fax, spreadsheet, bundles), copied into a folder. `lossrun eval import` builds the manifest with a hash and input type per file.
- **Seal.** An evaluator who is not the author runs `lossrun eval seal` with a published seed: about 100 documents released as the tuning set, 300–500 sealed as the blind set, file hashes published so the set cannot change.
- **Tune.** The tuning set runs through the pipeline: carrier formats are learned once, rule thresholds and glossary gaps are adjusted. Results on this set are never reported as accuracy.

## 3. The blind run: the number that counts

The procedure and the scoring rules every entrant is measured by are written down in the repository and travel with the code.

- The learned-format registry is reset the day before, so the build starts from the same position as any vendor.
- `lossrun eval run --mode api` submits the sealed set to the deployed pipeline (about an hour and under $20 for 500 documents).
- `lossrun eval align` matches each extracted claim to the keyed record; amounts count as truth only when valuation dates agree, everything else goes to adjudication, blind to the entrant.
- `lossrun eval score` produces per-field, per-carrier and per-input-type accuracy with confidence intervals, review rate, model calls and cost per document, stamped with the code version and model versions.
- The same `score` command runs on each vendor's output in the canonical JSON schema, so all entrants are compared on identical documents under identical rules.

Every synthetic number in the acceptance table is replaced by this run, not added to.

## 4. After the blind run

- A shadow period alongside the manual process, tracking re-keying minutes, quote cycle time and accuracy on live submissions, before any cut-over.
- Backfill of the historical archive if chat and analytics over history are wanted: the same pipeline as a batch job, mostly zero-cost replays by then.

## Decisions that belong to the organisation

- Thresholds for the acceptance criteria (the requirement leaves them as "XX"); proposed values accompany the scoring protocol.
- Retention period for the locked immutability policies (7 years proposed).
- Whether the chat service gets a dedicated model deployment with Prompt Shields before or after the shadow period.
- Length of the shadow period and the metrics it is judged on.
