import { test, expect, type Page } from "@playwright/test";
import AxeBuilder from "@axe-core/playwright";
import { mkdirSync, writeFileSync } from "node:fs";
import { DOC, REVIEW_DOC, open, type Theme } from "./helpers.ts";

// Brief 11 acceptance / design-brief §6: axe-core, zero violations, all seven screens and their key states, both themes.
// WCAG 2.0/2.1 A and AA rule sets. Results are written to test-results/axe-summary.json for the report.

interface Screen {
  name: string;
  path: string;
  role?: string;
  ready: (page: Page) => Promise<void>;
}

const SCREENS: Screen[] = [
  { name: "Upload", path: "/upload", ready: async (p) => void (await p.getByRole("button", { name: "Replay demo" }).waitFor()) },
  {
    name: "Upload (replay finished)",
    path: "/upload",
    ready: async (p) => {
      await p.getByRole("button", { name: "Replay demo" }).click();
      await p.getByText("completed").first().waitFor({ timeout: 30_000 });
    },
  },
  { name: "Upload (applicant)", path: "/upload", role: "Applicant", ready: async (p) => void (await p.getByRole("heading", { name: "Upload your loss runs" }).waitFor()) },
  { name: "Document", path: `/documents/${DOC}`, ready: async (p) => void (await p.locator(".lr-source__page img").waitFor()) },
  {
    name: "Document (lineage panel)",
    path: `/documents/${DOC}`,
    ready: async (p) => {
      await p.locator(".lr-source__page img").waitFor();
      await p.locator(`[data-cell="0/0|medical.paid"]`).click();
      await p.getByRole("complementary", { name: "Value lineage" }).waitFor();
    },
  },
  {
    name: "Document (row trace)",
    path: `/documents/${DOC}`,
    ready: async (p) => {
      await p.locator(".lr-source__page img").waitFor();
      await p.locator(`[data-cell="0/0|claimNumber"]`).click();
      await p.getByRole("complementary", { name: "Row lineage" }).waitFor();
    },
  },
  {
    name: "Document (reopen for review dialog)",
    path: `/documents/${DOC}`,
    ready: async (p) => {
      await p.locator(".lr-source__page img").waitFor();
      await p.getByRole("button", { name: "Reopen for review…" }).click();
      await p.getByRole("button", { name: "Reopen", exact: true }).click(); // empty reason: the error is shown and announced
      await p.getByText(/Say why it goes back to review/).waitFor();
    },
  },
  { name: "Review queue", path: "/reviews", ready: async (p) => void (await p.getByRole("tab", { name: /Documents needing review/ }).waitFor()) },
  { name: "Review detail", path: `/reviews/${REVIEW_DOC}`, ready: async (p) => void (await p.locator(".lr-source__page img").waitFor()) },
  { name: "Analytics", path: "/analytics", ready: async (p) => void (await p.locator(".lr-kpis").waitFor()) },
  {
    name: "Analytics (what-if active)",
    path: "/analytics",
    ready: async (p) => {
      await p.locator(".lr-kpis").waitFor();
      await p.getByLabel("Reserve adjustment, %").fill("20");
      await p.getByText(/Scenario applied/).waitFor();
    },
  },
  {
    name: "Chat",
    path: "/chat",
    ready: async (p) => {
      await p.getByRole("button", { name: "What is the largest open claim?" }).click();
      await p.getByLabel("Sources").waitFor();
    },
  },
  {
    name: "Chat (how this was answered open)",
    path: "/chat",
    ready: async (p) => {
      await p.getByRole("button", { name: "What is the largest open claim?" }).click();
      await p.getByText("How this was answered").click();
      await p.getByText(/model calls/).waitFor();
    },
  },
  {
    name: "Chat (citation open at the source)",
    path: "/chat",
    ready: async (p) => {
      await p.getByRole("button", { name: "What is the largest open claim?" }).click();
      await p.getByRole("button", { name: /C1 · 22-FC-00342/ }).click();
      await p.locator(".dialog .lr-source__page img").waitFor();
    },
  },
  { name: "Costs", path: "/costs", ready: async (p) => void (await p.getByText("Metered cost, POC to date").waitFor()) },
  { name: "Formats", path: "/formats", ready: async (p) => void (await p.getByRole("grid").waitFor()) },
];

const results: { screen: string; theme: Theme; violations: number; passes: number; incomplete: number; details: unknown[] }[] = [];

for (const theme of ["light", "dark"] as Theme[]) {
  for (const s of SCREENS) {
    test(`axe: ${s.name} · ${theme}`, async ({ page }) => {
      await open(page, s.path, { theme, role: s.role, reducedMotion: true });
      await s.ready(page);
      await page.waitForTimeout(300);
      const r = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
      results.push({
        screen: s.name,
        theme,
        violations: r.violations.length,
        passes: r.passes.length,
        incomplete: r.incomplete.length,
        details: r.violations.map((v) => ({ id: v.id, impact: v.impact, help: v.help, nodes: v.nodes.slice(0, 5).map((n) => ({ target: n.target, summary: n.failureSummary })) })),
      });
      expect(r.violations, JSON.stringify(r.violations.map((v) => ({ id: v.id, nodes: v.nodes.slice(0, 3).map((n) => [n.target, n.failureSummary]) })), null, 1)).toEqual([]);
    });
  }
}

test.afterAll(() => {
  mkdirSync("test-results", { recursive: true });
  writeFileSync("test-results/axe-summary.json", JSON.stringify(results, null, 2));
});
