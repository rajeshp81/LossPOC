import { useMemo, useState } from "react";
import { Link, useParams } from "@tanstack/react-router";
import { useForm } from "react-hook-form";
import { zodResolver } from "@hookform/resolvers/zod";
import { z } from "zod";
import { CircleAlert, Lock, Plus, Trash2 } from "lucide-react";
import { AuditTrail, RoutingBadge, StateMessage, TabSet, dateTime } from "@lossrun/ui";
import { useDecide, useDocument, useDocumentAudit, useMe, useReviews } from "../api/queries.ts";
import type { DocumentResult, FieldOverride } from "../api/types.ts";
import { HttpError } from "../api/client.ts";
import { Page } from "../shell/Shell.tsx";
import { useTitle, useWidth } from "../shell/hooks.ts";
import { Workbench } from "../document/Workbench.tsx";
import { labelOf, contextOf, overridesOf, valueText } from "../document/model.ts";
import { plainReason } from "./ReviewQueue.tsx";

const overrideSchema = z.object({
  newValue: z.string().trim().min(1, "Enter the corrected value."),
  rationale: z.string().trim().min(8, "Say why (at least 8 characters); it is stored in the audit trail."),
});

/**
 * Review detail (design-brief §5.3): the workbench with failing cells outlined, an override form on the selected value
 * (new value + required rationale), a preview of the audit entries, and the decision: accept, save overrides, or reject.
 */
export function ReviewDetailScreen() {
  const { documentId } = useParams({ from: "/reviews/$documentId" });
  const doc = useDocument(documentId);
  const audit = useDocumentAudit(documentId);
  const pending = useReviews("pending");
  const decided = useReviews("decided");
  const me = useMe();
  const width = useWidth();
  const decide = useDecide(documentId);
  const [staged, setStaged] = useState<(FieldOverride & { oldValue: string })[]>([]);
  const [tab, setTab] = useState("document");
  const [promote, setPromote] = useState(false);
  const [decisionNote, setDecisionNote] = useState("");
  const [outcome, setOutcome] = useState<string | null>(null);
  useTitle(`Review · ${documentId}`);

  const item = pending.data?.find((r) => r.documentId === documentId) ?? decided.data?.find((r) => r.documentId === documentId);
  const overrides = useMemo(() => overridesOf(audit.data?.entries), [audit.data]);

  if (width === "small") return <Page title="Review"><p className="note">Reviewing needs a larger screen (768px or wider).</p></Page>;
  if (doc.isLoading || pending.isLoading) return <Page title="Review"><StateMessage kind="loading">Loading…</StateMessage></Page>;
  if (!doc.data) return <Page title="Review"><StateMessage kind="error">This document could not be loaded.</StateMessage></Page>;

  const d = doc.data;
  const isPending = item?.state === "pending";
  const carrier = d.document.carrierName ?? "this carrier";

  const submit = async (action: "accept" | "override" | "reject") => {
    setOutcome(null);
    try {
      await decide.mutateAsync({
        action,
        overrides: action === "override" ? staged.map(({ fieldPath, newValue, rationale }) => ({ fieldPath, newValue, rationale })) : undefined,
        promoteToFormat: promote,
        rationale: decisionNote.trim() || undefined,
      });
      setStaged([]);
      setOutcome(action === "override" ? "Overrides saved. The document is re-validated and the changes are in the audit trail." : action === "accept" ? "Accepted. The extracted values are released." : "Rejected. The document stays in the upload, not delivered.");
      setTab("audit");
      setTimeout(() => void audit.refetch(), 1500);
    } catch (e) {
      setOutcome(e instanceof HttpError ? e.message : "The decision could not be saved.");
    }
  };

  return (
    <Page
      wide
      title={<>Review · {carrier} <span className="lr-meta">· {d.document.insuredName}</span></>}
      actions={<Link to="/documents/$documentId" params={{ documentId }}>Open document view</Link>}
    >
      <div className="doc-head">
        <RoutingBadge routing={{ tier: d.routing?.tier, badge: item?.badge ?? d.routing?.badge, formatRef: d.formatRef, formatStatus: d.routing?.formatStatus }} />
        {item ? <span>{item.kind === "confirm-format" ? "Confirm new format" : "Document review"} · opened {dateTime(item.openedAt)}</span> : null}
        <span>Revision {d.revision}</span>
      </div>
      {item ? (
        <ul className="reasons">
          {item.reasons.map((r, i) => <li key={i}><CircleAlert size={14} aria-hidden="true" className="lr-tone-review" /> {plainReason(r)}</li>)}
        </ul>
      ) : null}
      {outcome ? <p className="lr-meta outcome" role="status">{outcome}</p> : null}
      <TabSet
        label="Review"
        value={tab}
        onValueChange={setTab}
        tabs={[
          {
            value: "document",
            label: "Document",
            content: (
              <>
                <Workbench
                  doc={d}
                  overrides={overrides}
                  outlineFailures
                  panelExtras={isPending ? (path) => <OverrideForm key={path} doc={d} path={path} onStage={(o) => setStaged((s) => [...s.filter((x) => x.fieldPath !== o.fieldPath), o])} /> : undefined}
                />
                {isPending ? (
                  <section className="decision lr-panel" aria-labelledby="decision-title">
                    <h2 id="decision-title">Decision</h2>
                    {staged.length > 0 ? (
                      <>
                        <h3>Audit entries that will be recorded</h3>
                        <ul className="decision__preview">
                          {staged.map((o) => (
                            <li key={o.fieldPath}>
                              <Lock size={14} aria-hidden="true" />
                              <span><strong>{labelOf(o.fieldPath)}</strong> · {contextOf(d, o.fieldPath)}: <span className="lr-num">{o.oldValue} → {String(o.newValue)}</span> · {me.data?.userId} ({me.data?.role}) · “{o.rationale}”</span>
                              <button type="button" className="lr-btn lr-btn--sm lr-btn--quiet" onClick={() => setStaged((s) => s.filter((x) => x.fieldPath !== o.fieldPath))} aria-label={`Remove override of ${labelOf(o.fieldPath)}`}>
                                <Trash2 size={14} aria-hidden="true" />
                              </button>
                            </li>
                          ))}
                        </ul>
                      </>
                    ) : (
                      <p className="lr-meta">Select a value in the ledger or on the page to correct it. Failing values are outlined.</p>
                    )}
                    <div className="lr-field">
                      <label className="lr-label" htmlFor="decision-note">Decision note</label>
                      <textarea id="decision-note" className="lr-textarea" value={decisionNote} onChange={(e) => setDecisionNote(e.target.value)} aria-describedby="decision-note-hint" />
                      <p id="decision-note-hint" className="lr-hint">Required to reject; optional otherwise. Stored with the decision.</p>
                    </div>
                    <label className="lr-check-row">
                      <input type="checkbox" className="lr-check" checked={promote} onChange={(e) => setPromote(e.target.checked)} />
                      Apply this mapping to future {carrier} documents
                    </label>
                    <div className="decision__actions">
                      <button type="button" className="lr-btn lr-btn--primary" disabled={staged.length === 0 || decide.isPending} onClick={() => void submit("override")}>
                        Save {staged.length || ""} override{staged.length === 1 ? "" : "s"}
                      </button>
                      <button type="button" className="lr-btn" disabled={staged.length > 0 || decide.isPending} onClick={() => void submit("accept")}>Accept extracted values</button>
                      <button type="button" className="lr-btn lr-btn--danger" disabled={decide.isPending || decisionNote.trim().length < 8} onClick={() => void submit("reject")} aria-describedby="decision-note-hint">Reject document</button>
                    </div>
                  </section>
                ) : (
                  <p className="note">This review is decided{item?.decidedAt ? ` (${dateTime(item.decidedAt)})` : ""}. The audit trail shows what changed.</p>
                )}
              </>
            ),
          },
          {
            value: "audit",
            label: "Audit trail",
            content: audit.data ? <AuditTrail entries={audit.data.entries} protection={audit.data.protection} lastDigestAt={audit.data.lastDigestAt} /> : <StateMessage kind="loading">Loading the audit trail…</StateMessage>,
          },
        ]}
      />
    </Page>
  );
}

function OverrideForm({ doc, path, onStage }: { doc: DocumentResult; path: string; onStage: (o: FieldOverride & { oldValue: string }) => void }) {
  const current = valueText(doc, path);
  const numeric = /\.(paid|reserve|incurred)$|Count$/.test(path);
  const { register, handleSubmit, formState, reset } = useForm<z.infer<typeof overrideSchema>>({
    resolver: zodResolver(numeric ? overrideSchema.extend({ newValue: z.string().trim().regex(/^-?\d{1,3}(,?\d{3})*(\.\d{1,2})?$/, "Enter an amount like 9,200.00.") }) : overrideSchema),
    defaultValues: { newValue: current === "—" ? "" : current.replace(/[−]/, "-"), rationale: "" },
  });
  const err = formState.errors;
  return (
    <form
      className="override"
      noValidate
      onSubmit={handleSubmit((v) => {
        const value = numeric ? Number(v.newValue.replace(/,/g, "")) : v.newValue.trim();
        onStage({ fieldPath: path, newValue: value, rationale: v.rationale.trim(), oldValue: current });
        reset({ newValue: v.newValue, rationale: "" });
      })}
      aria-label={`Override ${labelOf(path)}`}
    >
      <h3 className="lr-lineage__sub">Correct this value</h3>
      <div className="lr-field">
        <label className="lr-label" htmlFor="ov-value">New value</label>
        <input id="ov-value" className={`lr-input${numeric ? " lr-input--num" : ""}`} inputMode={numeric ? "decimal" : undefined} aria-invalid={!!err.newValue} aria-describedby={err.newValue ? "ov-value-err" : undefined} {...register("newValue")} />
        {err.newValue ? <p id="ov-value-err" className="lr-error"><CircleAlert size={14} aria-hidden="true" />{err.newValue.message}</p> : null}
      </div>
      <div className="lr-field">
        <label className="lr-label" htmlFor="ov-why">Rationale</label>
        <textarea id="ov-why" className="lr-textarea" aria-invalid={!!err.rationale} aria-describedby={err.rationale ? "ov-why-err" : "ov-why-hint"} {...register("rationale")} />
        {err.rationale ? <p id="ov-why-err" className="lr-error"><CircleAlert size={14} aria-hidden="true" />{err.rationale.message}</p> : <p id="ov-why-hint" className="lr-hint">Recorded in the audit trail with your name and role.</p>}
      </div>
      <button type="submit" className="lr-btn lr-btn--sm"><Plus size={14} aria-hidden="true" />Add to decision</button>
    </form>
  );
}
