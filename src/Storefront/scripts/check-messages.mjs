// Storefront i18n guard (E14), run by `pnpm lint` (and so by CI):
//  1. every locale carries every key `en` has (no silent English fallback for a shipped key) and no stray keys;
//  2. every namespace a client component asks for (useTranslations("ns…") in a 'use client' file) is in
//     i18n/client-namespaces.json, because the root layout sends the browser only those namespaces.
// Exit 1 with a list of offenders.
import { readFileSync, readdirSync, statSync } from "node:fs";
import { join, dirname } from "node:path";
import { fileURLToPath } from "node:url";

const root = join(dirname(fileURLToPath(import.meta.url)), "..");
const read = (p) => JSON.parse(readFileSync(join(root, p), "utf8"));
const flat = (o, p = "") => Object.entries(o).flatMap(([k, v]) => (typeof v === "object" ? flat(v, `${p}${k}.`) : [`${p}${k}`]));
const problems = [];

const enKeys = new Set(flat(read("messages/en.json")).filter((k) => k !== "_readme"));
for (const file of readdirSync(join(root, "messages")).filter((f) => f.endsWith(".json") && f !== "en.json")) {
  const keys = new Set(flat(read(`messages/${file}`)).filter((k) => k !== "_readme"));
  const missing = [...enKeys].filter((k) => !keys.has(k));
  const extra = [...keys].filter((k) => !enKeys.has(k));
  if (missing.length) problems.push(`${file}: missing ${missing.length} key(s) present in en.json: ${missing.join(", ")}`);
  if (extra.length) problems.push(`${file}: ${extra.length} key(s) not in en.json: ${extra.join(", ")}`);
}

const cfg = read("i18n/client-namespaces.json");
const allowed = new Set([...cfg.light, ...cfg.heavy]);
function* walk(dir) {
  for (const name of readdirSync(dir)) {
    const p = join(dir, name);
    if (statSync(p).isDirectory()) yield* walk(p);
    else if (/\.tsx?$/.test(name)) yield p;
  }
}
for (const dir of ["app", "components"]) {
  for (const file of walk(join(root, dir))) {
    const src = readFileSync(file, "utf8");
    if (!/^\s*["']use client["']/m.test(src)) continue;
    for (const m of src.matchAll(/useTranslations\(\s*["']([A-Za-z0-9_]+)/g)) {
      if (!allowed.has(m[1])) problems.push(`${file.slice(root.length + 1)}: client component uses namespace "${m[1]}" missing from i18n/client-namespaces.json`);
    }
  }
}

if (problems.length) {
  console.error(`check-messages: ${problems.length} problem(s)\n - ${problems.join("\n - ")}`);
  process.exit(1);
}
console.log(`check-messages: ${enKeys.size} keys, all locales complete, client namespaces covered.`);
