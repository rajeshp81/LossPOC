# ADR 0004 — Learn-path model is gpt-5.4-mini until gpt-5.2 deployment is unblocked

**Status:** accepted 2026-10-21

**Context.** Data Zone quota for gpt-5.2 exists (1.1M TPM) but deployment is blocked by an Azure account risk check, which only a support request from the subscription owner can clear (the provisioning apply log; ADR 0003 records the same subscription's SQL restriction). The brief's fallback rule covers this case.

**Decision.** `learn_model = gpt-5.4-mini` (Data Zone Standard, 100K TPM); Content Understanding default completion aliases point to `gpt-5.4-mini`. gpt-5.2 stays in the Terraform behind `deploy_gpt52 = false`. The learn path's accuracy guard is the verify-against-printed-totals loop and the validation rule catalog, not model size; replay has no model dependency.

**Consequences.** Re-check before week 4 of the plan: if the block is cleared, set `deploy_gpt52 = true`, re-point the CU alias and `learn_model`, re-run the golden set. Expect the mini model to need more learn-loop iterations on dense scanned formats; measure iterations-per-format and tokens-per-learn so the gpt-5.2 request carries real numbers. Model names remain configuration (CLAUDE.md).
