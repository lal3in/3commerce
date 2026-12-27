// ESLint flat config (audit E17: Next 16 dropped `next lint` and eslint-config-next 16 ships flat configs only;
// this is the former .eslintrc.json, rule for rule). Run through `pnpm lint` (eslint over the source + spec dirs).
import { defineConfig, globalIgnores } from "eslint/config";
import nextVitals from "eslint-config-next/core-web-vitals";
import nextTs from "eslint-config-next/typescript";

export default defineConfig([
  ...nextVitals,
  ...nextTs,
  {
    // New in eslint-plugin-react-hooks 7 (React Compiler guidance). Every hit here is a deliberate pattern: swap in
    // browser-only state AFTER mount so the server and first client render agree (LocalTime, consent, error
    // reference), or re-sync local state from a changed prop / a mount-time fetch. Revisit with the React Compiler.
    rules: { "react-hooks/set-state-in-effect": "off" },
  },
  globalIgnores([".next/**", ".next-*/**", "out/**", "build/**", "test-results/**", "playwright-report/**", "next-env.d.ts"]),
  {
    files: ["e2e/**/*.ts", "e2e-admin/**/*.ts", "e2e-supplier/**/*.ts", "e2e-support/**/*.ts"],
    rules: {
      "react-hooks/rules-of-hooks": "off",
      "no-restricted-imports": [
        "error",
        {
          paths: [
            {
              name: "@playwright/test",
              importNames: ["test"],
              message: "Import `test` from e2e-support/fixtures (or e2e/fixtures): it keeps external seed-image hosts hermetic.",
            },
          ],
        },
      ],
    },
  },
  {
    files: ["e2e-support/fixtures.ts", "e2e-support/screenshots.ts"],
    rules: { "no-restricted-imports": "off" },
  },
  {
    files: ["app/**/*.tsx", "components/**/*.tsx"],
    rules: {
      "no-restricted-syntax": [
        "error",
        {
          selector:
            "JSXAttribute[name.name='dangerouslySetInnerHTML'] CallExpression[callee.object.name='JSON'][callee.property.name='stringify']",
          message: "Embed JSON in a script via safeJsonLd() (lib/json-ld.ts): JSON.stringify does not escape '<' (stored XSS, audit F-K).",
        },
      ],
    },
  },
]);
