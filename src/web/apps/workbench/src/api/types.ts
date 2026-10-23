// API contract types (docs/api/openapi.yaml; DTOs in src/LossRun.Api.Contracts). Only the fields the UI reads.

export interface Money {
  paid?: number | null;
  reserve?: number | null;
  incurred?: number | null;
}

export interface CodedValue {
  code?: string | null;
  text?: string | null;
  codeSystem?: string | null;
}

export interface Claim {
  claimNumber?: string | null;
  claimantName?: string | null;
  dateOfInjury?: string | null;
  dateReported?: string | null;
  dateClosed?: string | null;
  lastDayWorked?: string | null;
  status?: string | null;
  rawStatus?: string | null;
  claimType?: string | null;
  natureOfInjury?: CodedValue | null;
  causeOfInjury?: CodedValue | null;
  partOfBody?: CodedValue | null;
  indemnity?: Money | null;
  medical?: Money | null;
  expense?: Money | null;
  total?: Money | null;
  litigationFlag?: boolean | null;
  cumulativeTrauma?: boolean | null;
  jurisdictionState?: string | null;
}

export interface Totals {
  claimCount?: number | null;
  openCount?: number | null;
  closedCount?: number | null;
  indemnity?: Money | null;
  medical?: Money | null;
  expense?: Money | null;
  total?: Money | null;
}

export interface PolicyPeriod {
  policyNumber?: string | null;
  effectiveDate?: string | null;
  expirationDate?: string | null;
  detailLevel?: string | null;
  claims: Claim[];
  subtotals?: Totals | null;
}

export interface LineageRecord {
  documentId?: string;
  page?: number | null;
  polygon?: number[] | null;
  sheet?: string | null;
  cell?: string | null;
  sourceText?: string | null;
  extractor?: string | null;
  formatId?: string | null;
  formatVersion?: string | null;
  confidence?: number | null;
}

export interface LossRunDocument {
  documentId?: string;
  carrierName?: string | null;
  insuredName?: string | null;
  valuationDate?: string | null;
  reportRunDate?: string | null;
  expenseTreatment?: string | null;
  policyPeriods: PolicyPeriod[];
  reportTotals?: Totals | null;
  lineage?: Record<string, LineageRecord> | null;
}

export interface RuleOutcome {
  ruleId: string;
  severity: string;
  status: string;
  message: string;
  affectedFields: string[];
  claimId?: string | null;
  periodIndex?: number | null;
}

export interface RoutingDecision {
  tier: string;
  reasons?: string[];
  formatRef?: string | null;
  badge?: string | null;
  modelCalls?: number;
  formatStatus?: string | null;
}

export interface CostLine {
  service: string;
  meter: string;
  quantity: number;
  unit?: string;
  unitPrice?: number;
  costUsd: number;
}

export interface DocumentCost {
  path: string;
  llmCalls: number;
  pages: number;
  costUsd: number;
  breakdown: CostLine[];
}

export interface DocumentResult {
  documentId: string;
  uploadId: string;
  revision: number;
  document: LossRunDocument;
  ruleOutcomes: RuleOutcome[];
  routing?: RoutingDecision | null;
  formatRef?: string | null;
  reviewState?: string | null;
  cost?: DocumentCost | null;
}

export interface PageLayout {
  documentId: string;
  page: number;
  unit: string;
  pageInfo: { number: number; width: number; height: number; angle?: number; sheetName?: string | null };
  /** Spreadsheets: the workbook's sheets (a sheet is a layout page). Null for PDFs. */
  sheets?: { number: number; sheetName?: string | null }[] | null;
  cells?: LayoutCell[];
}

export interface LayoutCell {
  page: number;
  sheet?: string | null;
  a1?: string | null;
  row: number;
  column: number;
  rowSpan?: number;
  columnSpan?: number;
  rawValue?: string | null;
  content?: string | null;
}

export interface ManifestItem {
  documentId: string;
  fileName: string;
  parentDocumentId?: string | null;
  pageRange?: string | null;
  classification: string;
  status: string;
  reason?: string | null;
  routingTier?: string | null;
  badge?: string | null;
  formatRef?: string | null;
  formatStatus?: string | null;
  claimCount?: number | null;
  costUsd?: number | null;
  reviewKind?: string | null;
}

export interface UploadManifest {
  uploadId: string;
  status: string;
  createdAt: string;
  completedAt?: string | null;
  submission: { quoteId?: string | null; carrierHint?: string | null; uploaderRole: string; uploaderId: string };
  files: { fileName: string; sizeBytes: number }[];
  items: ManifestItem[];
  cost?: { totalUsd: number; llmCalls: number; embeddingCalls: number; pages: number; byDocument: Record<string, number> } | null;
  firstClaimMs?: number | null;
  completedMs?: number | null;
}

export interface UploadProgress {
  step: string;
  documentId?: string | null;
  elapsedMs: number;
  costSoFar: number;
  detail?: string | null;
}

export interface UploadStatusView {
  uploadId: string;
  runtimeStatus: string;
  upload?: UploadProgress | null;
  documents: UploadProgress[];
}

export interface UploadAccepted {
  uploadId: string;
  statusUrl: string;
  eventsUrl: string;
  existing: boolean;
}

export interface ReviewItem {
  documentId: string;
  uploadId: string;
  kind: "document-review" | "confirm-format" | string;
  state: string;
  reasons: string[];
  badge?: string | null;
  formatRef?: string | null;
  openedAt: string;
  decidedAt?: string | null;
  /** A processed document sent back to review (brief 12b); its decision applies at once. */
  reopened?: boolean;
}

export interface FieldOverride {
  fieldPath: string;
  newValue: unknown;
  rationale: string;
}

export interface ReviewDecisionRequest {
  action: "accept" | "override" | "reject";
  overrides?: FieldOverride[];
  promoteToFormat?: boolean;
  rationale?: string;
}

export interface FormatSummary {
  formatId: string;
  version: number;
  carrierName: string;
  fileKind: string;
  createdBy: string;
  createdAt: string;
  status: string;
  supersedes?: string | null;
  verificationGate?: string | null;
  documentsProcessed?: number | null;
  modelCallsSaved?: number | null;
}

export interface MeView {
  userId: string;
  role: "Applicant" | "Underwriter" | "UWManager" | "Admin";
  canReview: boolean;
}

export interface QuoteSummary {
  quoteId: string;
  documents: number;
  claims: number;
  insuredName?: string | null;
  valuationDate?: string | null;
  pendingReview: number;
  updatedAt?: string | null;
  /** Display name set by a manager (PATCH /quotes/{id}); the id never changes. */
  displayName?: string | null;
  retiredAt?: string | null;
}

export interface PeriodExposure {
  effectiveDate: string;
  amount: number;
  policyNumber?: string | null;
}

export interface QuoteContext {
  quoteId: string;
  payrollByPeriod?: PeriodExposure[] | null;
  fteByPeriod?: PeriodExposure[] | null;
  lastDayWorked?: string | null;
  updatedAt?: string | null;
  updatedBy?: string | null;
}

export interface AuditTrailEntry {
  id?: number | null;
  at: string;
  user: string;
  role: string;
  action: string;
  uploadId?: string | null;
  documentId?: string | null;
  revision?: number | null;
  fieldPath?: string | null;
  oldValue?: string | null;
  newValue?: string | null;
  rationale?: string | null;
  ledgerTransactionId?: number | null;
  committedAt?: string | null;
  committedBy?: string | null;
}

export interface AuditTrailView {
  entries: AuditTrailEntry[];
  protection: string;
  lastDigestAt?: string | null;
}

export interface CostSummary {
  pocToDateUsd: number;
  documentsProcessed: number;
  avgCostPerDocumentUsd: number;
  zeroModelCallShare: number;
  byPath: { path: string; documents: number; totalUsd: number; meanUsd: number; modelCalls: number }[];
  byCarrier: { carrier: string; learnUsd: number; replayDocs: number; replayMeanUsd: number; replaySavingsUsd: number; breakEvenDoc?: number | null }[];
  documents: { documentId: string; carrier?: string | null; path: string; costUsd: number; pages: number; modelCalls: number; computedAt: string; lines: CostLine[] }[];
  reconciliation?: { meteredUsd: number; billedUsd: number; ratio: number; exportDate: string; from?: string | null; platformBilledUsd?: number | null; scope?: string | null } | null;
}

export interface FollowUp {
  id: string;
  quoteId: string;
  assignee: string;
  action: string;
  note?: string | null;
  claimIds: string[];
  due?: string | null;
  createdBy: string;
  createdAt: string;
}

export interface FlagPushResult {
  quoteId: string;
  claims: number;
  flags: Record<string, number>;
  delivery: string;
  at: string;
}

/** GET /quotes/{id}/claims: the engine input the twin recomputes from. */
export interface ClaimsPayload {
  catalogVersion: string;
  view: string;
  input: unknown;
  perClaimFlags: { claimId: string; flags: string[] }[];
}

/** GET /quotes/{id}/quote-payload (v2) — the documents list is what the Analytics footer needs. */
export interface QuotePayloadV2 {
  quoteId: string;
  catalogVersion: string;
  valuationDate?: string | null;
  documents: { documentId: string; uploadId: string; revision: number; carrierName?: string | null; insuredName?: string | null; valuationDate?: string | null; formatRef?: string | null; routingTier?: string | null; reviewState?: string | null; claimCount: number }[];
  claims: (Claim & { id: string; policyNumber?: string | null; flags: string[] })[];
  lineage: { documents: number; pendingReview: number; overrides: { id: string; documentId: string; fieldPath: string; oldValue?: string | null; newValue?: string | null; rationale?: string | null; userId?: string | null; atUtc?: string | null }[] };
}

export interface ApiError {
  code: string;
  message: string;
}

// ------------------------------------------------------------------ chat (brief 12)

export type ChatScope = "org" | "quote" | "workspace";

export interface ChatTurnRequest {
  scope: ChatScope;
  question: string;
  quoteId?: string | null;
  workspaceId?: string | null;
  conversationId?: string | null;
}

export interface ChatCitation {
  ref: string;
  kind: "page" | "claim" | "metric";
  label: string;
  documentId?: string | null;
  page?: number | null;
  sheet?: string | null;
  fieldPath?: string | null;
  claimId?: string | null;
  metric?: string | null;
  fileName?: string | null;
  quoteId?: string | null;
}

export interface ChatToolCall {
  tool: "search_documents" | "query_claims" | "compute_metric";
  arguments: string;
  results: number;
  ms: number;
  dropped: number;
  note?: string | null;
}

export interface ChatTurnUsage {
  modelCalls: number;
  inputTokens: number;
  cachedInputTokens: number;
  outputTokens: number;
  embeddings: number;
  searchQueries: number;
  costUsd: number;
  firstTokenMs: number;
  totalMs: number;
  lines: CostLine[];
}

export interface ChatTurnResult {
  turnId: string;
  conversationId: string;
  userId: string;
  role: string;
  scope: ChatScope;
  quoteId?: string | null;
  workspaceId?: string | null;
  question: string;
  text: string;
  notFound: boolean;
  citations: ChatCitation[];
  toolTrace: ChatToolCall[];
  usage: ChatTurnUsage;
  at: string;
  invalidCitations?: string[] | null;
  /** Set when a per-turn cap (6 tool calls, 12 document chunks) stopped a tool. */
  capNote?: string | null;
}

export interface ChatWorkspace {
  workspaceId: string;
  ownerUserId: string;
  name?: string | null;
  createdAt: string;
  expiresAt: string;
  deletedAt?: string | null;
}
