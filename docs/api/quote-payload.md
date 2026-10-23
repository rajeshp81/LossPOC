# Quote payload

## v2 — `GET /api/v1/quotes/{quoteId}/quote-payload` (ADR 0011; current)

One payload per quote, across all of its loss-run documents. It supersedes v1 below, which stays for compatibility.

| Field | Contents |
|---|---|
| `payloadVersion` | `"2"` |
| `quoteId`, `catalogVersion`, `valuationDate`, `generatedUtc` | Account header. `valuationDate` is the latest of the documents'. |
| `documents[]` | Per document: id, upload, revision, carrier, insured, valuation date, format ref, routing tier, review state, claim count. |
| `features.adjusted` / `features.reported` | Feature snapshots (`FeatureSnapshot` in openapi.yaml): every catalog metric with breakdowns, contributors and override lineage. Reported = values before each field's first override. |
| `periods[]` | Per policy period: claim and open counts, and paid / reserve / incurred by component, from `features.adjusted.perPeriod`. |
| `claims[]` | Canonical claims with `id` (`{documentId}/{period}/{claim}`), `policyNumber` and `flags` (ct, large, litigated, nonCA, open, …). |
| `lineage` | Documents, pending review, review rate, valuation dates, format versions, value-source counts by extractor, and every override with rationale, user and time. |

Metric definitions are in `docs/analytics/catalog.yaml`, also served at `GET /api/v1/catalog`.

## v1 — `GET /api/v1/documents/{id}/quote-payload` (ADR 0008; superseded)

**Status:** first cut (ADR 0008). This payload is the normalized input for the pricing engine and the quote system. The analytics catalog (`docs/analytics/catalog.yaml`, ADR 0011) defines the rating features (frequency, severity, loss ratio, development, large-loss flags, and so on). This payload carries only the raw material for them.

```json
{
  "documentId": "doc-…",
  "carrierName": "Synthetic Mutual Insurance Co.",
  "insuredName": "Acme Widgets (synthetic)",
  "valuationDate": "2024-09-30",
  "periods": [
    {
      "policyNumber": "SYN-WC-1001", "effectiveDate": "2022-07-01", "expirationDate": "2023-07-01",
      "claimCount": 2, "openCount": 1,
      "indemnity": { "paid": 12000, "reserve": 0, "incurred": 12000 },
      "medical":   { "paid": 9200,  "reserve": 800, "incurred": 10000 },
      "expense":   { "paid": 1500,  "reserve": 0, "incurred": 1500 },
      "total":     { "paid": 22700, "reserve": 800, "incurred": 23500 }
    }
  ],
  "claims": [ { "claimNumber": "WC-22-0001", "dateOfInjury": "2022-09-15", "status": "closed", "indemnity": { … }, … } ]
}
```

## How each field is computed

- **Period sums** are summed over the claim rows. The printed subtotals are not used: they have already been reconciled against the rows by rule R-10.
- **A missing paid or reserve value counts as 0.** A missing incurred value is computed as paid + reserve.
- **`openCount`** counts claims whose status is `open` or `reopened`.
- **`claims`** are canonical `Claim` objects, as defined in `docs/evaluation/canonical-schema.json`. The quote system reads lineage from `GET /documents/{id}` when it needs to cite a value.
- **The values reflect the current revision.** After a reviewer override, the payload shows the overridden values.
