#!/usr/bin/env node
// Seeds a running throwaway instance with test users and custom roles through the public API.
//
// Usage: node seed.mjs --api http://localhost:<base+2> [--fixture fixture.json] [--out ids.json]
//
// Every user registers through POST /api/auth/register with the Turnstile test token, the way a
// real visitor would. The seeded Superuser then verifies their email (except users marked
// "unverified"), creates the custom roles and assigns roles. Without --fixture the default below is
// used. Passwords are local throwaway values; never point this script at a real deployment.

import { readFileSync, writeFileSync } from "node:fs";
import { parseArgs } from "node:util";

const { values: opts } = parseArgs({
  options: {
    api: { type: "string" },
    fixture: { type: "string" },
    out: { type: "string" },
    "su-email": { type: "string", default: "superuser@test.com" },
    "su-password": { type: "string", default: "Superuser123!" },
  },
});
if (!opts.api) {
  console.error(
    "usage: node seed.mjs --api http://localhost:<port> [--fixture f.json] [--out ids.json]",
  );
  process.exit(2);
}

// Cloudflare's documented dummy token; the template's test site/secret keys accept it.
const TURNSTILE_TEST_TOKEN = "XXXX.DUMMY.TOKEN.XXXX";

const DEFAULT_FIXTURE = {
  password: "Password123!",
  roles: [
    // Custom roles rank between User (100) and Admin (200) unless stated otherwise.
    {
      name: "Support",
      description: "Customer support",
      rank: 120,
      permissions: ["users.view"],
    },
    {
      name: "RoleManager",
      description: "Manages roles below its rank",
      rank: 150,
      permissions: [
        "roles.view",
        "roles.manage",
        "users.view",
        "users.assign_roles",
      ],
    },
  ],
  users: [
    {
      email: "admin@test.com",
      firstName: "Ada",
      lastName: "Admin",
      roles: ["Admin"],
    },
    {
      email: "admin2@test.com",
      firstName: "Alan",
      lastName: "Admin",
      roles: ["Admin"],
    },
    {
      email: "support@test.com",
      firstName: "Sam",
      lastName: "Support",
      roles: ["Support"],
    },
    {
      email: "manager@test.com",
      firstName: "Mia",
      lastName: "Manager",
      roles: ["RoleManager"],
    },
    { email: "user@test.com", firstName: "Una", lastName: "User", roles: [] },
    { email: "user2@test.com", firstName: "Uwe", lastName: "User", roles: [] },
    {
      email: "unverified@test.com",
      firstName: "Nova",
      lastName: "Pending",
      roles: [],
      unverified: true,
    },
  ],
};

const fixture = opts.fixture
  ? JSON.parse(readFileSync(opts.fixture, "utf8"))
  : DEFAULT_FIXTURE;
const api = opts.api.replace(/\/$/, "");

/** Calls the API, retrying on 429 with the Retry-After delay. */
async function call(method, path, { body, token } = {}) {
  for (let attempt = 0; attempt < 8; attempt++) {
    const res = await fetch(api + path, {
      method,
      headers: {
        "content-type": "application/json",
        ...(token ? { authorization: `Bearer ${token}` } : {}),
      },
      body: body === undefined ? undefined : JSON.stringify(body),
    });
    if (res.status === 429) {
      const wait = Number(res.headers.get("retry-after")) || 10;
      console.log(`  429 on ${method} ${path}, waiting ${wait}s`);
      await new Promise((r) => setTimeout(r, wait * 1000));
      continue;
    }
    const text = await res.text();
    let json;
    try {
      json = text ? JSON.parse(text) : undefined;
    } catch {
      json = text;
    }
    return { status: res.status, json };
  }
  throw new Error(`${method} ${path}: still rate limited`);
}

async function login(email, password) {
  const r = await call("POST", "/api/auth/login", {
    body: { username: email, password },
  });
  if (r.status !== 200 || !r.json?.accessToken) {
    throw new Error(
      `login ${email}: ${r.status} ${JSON.stringify(r.json).slice(0, 200)}`,
    );
  }
  return r.json.accessToken;
}

const ok = (r) => r.status >= 200 && r.status < 300;
// A re-run hits "already exists/assigned/verified" errors; those are skips, not failures.
const isRerun = (r) =>
  r.status >= 400 &&
  r.status < 500 &&
  /already|taken/i.test(JSON.stringify(r.json));
let failures = 0;
function report(label, r) {
  const tag = ok(r) ? "ok  " : isRerun(r) ? "skip" : "FAIL";
  if (tag === "FAIL") failures++;
  const detail = ok(r) ? "" : " " + JSON.stringify(r.json).slice(0, 200);
  console.log(`${tag} ${label} -> ${r.status}${detail}`);
}

const su = await login(opts["su-email"], opts["su-password"]);

/** Maps email -> id for every user the superuser can list. */
async function listUsers() {
  const r = await call("GET", "/api/v1/admin/users?pageSize=100", {
    token: su,
  });
  return Object.fromEntries((r.json?.items ?? []).map((u) => [u.email, u.id]));
}

// Registration answers a duplicate with a generic auth_registration_invalid (no account
// enumeration), so existing users are skipped up front instead of being told apart afterwards.
const existing = await listUsers();
for (const u of fixture.users) {
  if (existing[u.email]) {
    console.log(`skip register ${u.email} (exists)`);
    continue;
  }
  const r = await call("POST", "/api/auth/register", {
    body: {
      email: u.email,
      password: u.password ?? fixture.password,
      firstName: u.firstName,
      lastName: u.lastName,
      captchaToken: TURNSTILE_TEST_TOKEN,
    },
  });
  report(`register ${u.email}`, r);
}

const userIds = await listUsers();
for (const u of fixture.users.filter((x) => !userIds[x.email])) {
  report(`find ${u.email} in the admin user list`, {
    status: 404,
    json: "not listed",
  });
}

for (const u of fixture.users.filter((x) => !x.unverified)) {
  if (!userIds[u.email]) continue;
  report(
    `verify ${u.email}`,
    await call("POST", `/api/v1/admin/users/${userIds[u.email]}/verify-email`, {
      token: su,
    }),
  );
}

for (const role of fixture.roles ?? []) {
  report(
    `create role ${role.name}`,
    await call("POST", "/api/v1/admin/roles", {
      token: su,
      body: { name: role.name, description: role.description, rank: role.rank },
    }),
  );
}
const roles = await call("GET", "/api/v1/admin/roles", { token: su });
const roleIds = Object.fromEntries(
  (roles.json ?? []).map((r) => [r.name, r.id]),
);
for (const role of fixture.roles ?? []) {
  if (!roleIds[role.name] || !role.permissions) continue;
  report(
    `permissions ${role.name}`,
    await call("PUT", `/api/v1/admin/roles/${roleIds[role.name]}/permissions`, {
      token: su,
      body: { permissions: role.permissions },
    }),
  );
}

for (const u of fixture.users) {
  for (const role of u.roles ?? []) {
    if (!userIds[u.email]) continue;
    report(
      `assign ${role} -> ${u.email}`,
      await call("POST", `/api/v1/admin/users/${userIds[u.email]}/roles`, {
        token: su,
        body: { role },
      }),
    );
  }
}

const ids = { users: userIds, roles: roleIds };
if (opts.out) writeFileSync(opts.out, JSON.stringify(ids, null, 2));
console.log(JSON.stringify(ids, null, 2));
if (failures) {
  console.error(`${failures} step(s) failed`);
  process.exitCode = 1;
}
