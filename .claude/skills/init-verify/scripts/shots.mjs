#!/usr/bin/env node
// Screenshot + layout audit of a running throwaway instance.
//
// Usage:
//   node shots.mjs --fe http://localhost:<base> --api http://localhost:<base+2> \
//     --plan plan.json --out <dir outside the repo> [--playwright <dir with node_modules/playwright>]
//
// plan.json is an array of shots:
//   { "name": "roles-desktop-dark", "path": "/admin/roles", "who": "admin@test.com",
//     "w": 1440, "h": 2200, "theme": "dark", "locale": "cs", "click": "role=combobox" }
// "who" is an email from seed.mjs (password from --password) or "superuser".
// "click" is an optional Playwright selector clicked before the capture (dropdowns, dialogs).
// "touch" (default: w < 1024) emulates a touch device; "scale" sets deviceScaleFactor (default 1).
//
// Why it works this way:
// - Auth cookies are __Secure- prefixed, so a scripted client on http://localhost never gets them
//   from the login form round trip. The script logs in through the API with useCookies=true and
//   injects the cookies into the browser context (secure: true; Chromium treats localhost as secure).
// - Locale comes from the PARAGLIDE_LOCALE cookie, theme from the `theme` localStorage key.
// - The app shell scrolls inside a container, so fullPage screenshots miss content. Use a tall
//   viewport (h) instead; the capture is the viewport.
// - The audit reports, per shot: horizontal overflow of the document and of every scroll
//   container, interactive elements in <main> smaller than 44px, and console errors.

import { createRequire } from "node:module";
import { mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { join, resolve } from "node:path";
import { parseArgs } from "node:util";

const { values: opts } = parseArgs({
  options: {
    fe: { type: "string" },
    api: { type: "string" },
    plan: { type: "string" },
    out: { type: "string" },
    playwright: { type: "string" },
    password: { type: "string", default: "Password123!" },
    "su-email": { type: "string", default: "superuser@test.com" },
    "su-password": { type: "string", default: "Superuser123!" },
  },
});
if (!opts.fe || !opts.api || !opts.plan || !opts.out) {
  console.error(
    "usage: node shots.mjs --fe URL --api URL --plan plan.json --out DIR [--playwright DIR]",
  );
  process.exit(2);
}

// Playwright is not a project dependency. Install it once outside the repo:
//   npm i --prefix <scratch>/pw playwright && npx --prefix <scratch>/pw playwright install chromium
const require = createRequire(
  join(resolve(opts.playwright ?? process.cwd()), "noop.js"),
);
const { chromium } = require("playwright");

const fe = opts.fe.replace(/\/$/, "");
const api = opts.api.replace(/\/$/, "");
const host = new URL(fe).hostname;
const plan = JSON.parse(readFileSync(opts.plan, "utf8"));
mkdirSync(opts.out, { recursive: true });

const cookieCache = new Map();
async function cookiesFor(who) {
  if (cookieCache.has(who)) return cookieCache.get(who);
  const [username, password] =
    who === "superuser"
      ? [opts["su-email"], opts["su-password"]]
      : [who, opts.password];
  const res = await fetch(`${api}/api/auth/login?useCookies=true`, {
    method: "POST",
    headers: { "content-type": "application/json" },
    body: JSON.stringify({ username, password }),
  });
  if (!res.ok) throw new Error(`login ${who}: ${res.status}`);
  const cookies = res.headers.getSetCookie().map((c) => {
    const [pair] = c.split(";");
    const i = pair.indexOf("=");
    return {
      name: pair.slice(0, i),
      value: pair.slice(i + 1),
      domain: host,
      path: "/",
      secure: true,
      httpOnly: true,
      sameSite: "Lax",
    };
  });
  cookieCache.set(who, cookies);
  return cookies;
}

const browser = await chromium.launch();
const report = [];
try {
  for (const s of plan) report.push(await shoot(s));
} finally {
  await browser.close();
}
writeFileSync(join(opts.out, "report.json"), JSON.stringify(report, null, 2));
console.log(JSON.stringify(report, null, 2));
if (report.some((r) => r.failed)) process.exitCode = 1;

/** Captures one plan entry; a failure is recorded in the report instead of aborting the run. */
async function shoot(s) {
  const width = s.w ?? 1440;
  // Narrow viewports emulate a touch device so pointer-coarse styles (bigger targets) apply.
  const touch = s.touch ?? width < 1024;
  const ctx = await browser.newContext({
    viewport: { width, height: s.h ?? 1600 },
    colorScheme: s.theme === "dark" ? "dark" : "light",
    deviceScaleFactor: s.scale ?? 1,
    hasTouch: touch,
    isMobile: touch,
  });
  const errors = [];
  try {
    const cookies = s.who ? await cookiesFor(s.who) : [];
    await ctx.addCookies([
      ...cookies,
      ...(s.locale
        ? [
            {
              name: "PARAGLIDE_LOCALE",
              value: s.locale,
              domain: host,
              path: "/",
            },
          ]
        : []),
    ]);
    await ctx.addInitScript(
      (t) => localStorage.setItem("theme", t),
      s.theme ?? "light",
    );
    const page = await ctx.newPage();
    page.on("console", (m) => m.type() === "error" && errors.push(m.text()));
    page.on("pageerror", (e) => errors.push(String(e)));

    const resp = await page.goto(fe + s.path, { waitUntil: "networkidle" });
    if (s.click) {
      try {
        await page.locator(s.click).first().click();
        await page.waitForTimeout(400);
      } catch (e) {
        errors.push(`click ${s.click}: ${e.message.split("\n")[0]}`);
      }
    }
    const audit = await page.evaluate(audit_);
    await page.screenshot({ path: join(opts.out, `${s.name}.png`) });
    return {
      name: s.name,
      status: resp?.status(),
      // A guard redirect (e.g. /admin/roles -> /dashboard) shows up here, not as an error.
      redirected: audit.url !== new URL(fe + s.path).pathname,
      ...audit,
      errors: errors.slice(0, 5),
    };
  } catch (e) {
    return {
      name: s.name,
      failed: e.message.split("\n")[0],
      errors: errors.slice(0, 5),
    };
  } finally {
    await ctx.close();
  }
}

/** Runs in the page: what the capture actually shows and what is wrong with its layout. */
function audit_() {
  const de = document.documentElement;
  const label = (e) =>
    `${e.tagName.toLowerCase()}.${String(e.className).slice(0, 40)}`;
  const scrollers = [...document.querySelectorAll("body *")].filter((e) => {
    const cs = getComputedStyle(e);
    return (
      ["auto", "scroll"].includes(cs.overflowX) ||
      ["auto", "scroll"].includes(cs.overflowY)
    );
  });
  const hOverflow = scrollers
    .filter(
      (e) =>
        e.scrollWidth > e.clientWidth + 1 &&
        getComputedStyle(e).overflowX !== "hidden",
    )
    .map((e) => `${label(e)} ${e.scrollWidth}/${e.clientWidth}`);
  const small = [
    ...document.querySelectorAll(
      "main a, main button, main input, main select, main textarea, main [role=button], main [role=combobox], main [role=option], main [role=tab], main [role=checkbox], main [role=switch]",
    ),
  ]
    .filter((e) => {
      const r = e.getBoundingClientRect();
      return r.width > 0 && r.height > 0 && (r.height < 44 || r.width < 44);
    })
    .map((e) => {
      const r = e.getBoundingClientRect();
      const name = (e.getAttribute("aria-label") || e.textContent || "")
        .trim()
        .slice(0, 30);
      return `${e.tagName.toLowerCase()} "${name}" ${Math.round(r.width)}x${Math.round(r.height)}`;
    });
  return {
    url: location.pathname,
    lang: de.lang,
    coarse: matchMedia('(pointer: coarse)').matches,
    dark: de.classList.contains("dark"),
    documentOverflowX: de.scrollWidth > de.clientWidth,
    hOverflow,
    small: small.slice(0, 20),
    smallCount: small.length,
  };
}
