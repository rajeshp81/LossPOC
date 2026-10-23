/** Rule id → name, generated at build time from docs/evaluation/rule-catalog.json (vite.config.ts). */
declare module "virtual:rule-names" {
  const names: Record<string, string>;
  export default names;
}
